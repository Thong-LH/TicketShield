using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketShield.API.Filters;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.FeeSettings.Models;
using TicketShield.Application.Features.Admin.FeeSettings.Queries.GetFeeSettings;
using TicketShield.Application.Features.ResaleListings.Commands.CancelResaleListing;
using TicketShield.Application.Features.ResaleListings.Commands.CreateMultiResaleListing;
using TicketShield.Application.Features.ResaleListings.Commands.HoldListingForPurchase;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Application.Features.ResaleListings.Commands.PublishResaleListing;
using TicketShield.Application.Features.ResaleListings.Commands.ReleaseListingHold;
using TicketShield.Application.Features.ResaleListings.Commands.SimulatePaymentSuccess;
using TicketShield.Application.Features.ResaleListings.Queries.GetMarketplaceListings;
using TicketShield.Application.Features.ResaleListings.Queries.GetMyPurchasedTickets;
using TicketShield.Application.Features.ResaleListings.Queries.GetPaymentStatus;
using TicketShield.Application.Features.ResaleListings.Queries.GetResaleListingByPrivateToken;
using TicketShield.Application.Features.ResaleListings.Queries.GetResaleListingDetail;
using TicketShield.Application.Features.ResaleListings.Queries.GetSellerListings;
using TicketShield.Application.Resale;
using TicketShield.Domain.Enums;

namespace TicketShield.API.Controllers;

[Route("api/v1/resale-listings")]
[ResaleErrors]
public class ResaleListingsController(
    IWebHostEnvironment env,
    ICurrentUserService? currentUserService = null) : ApiControllerBase
{
    private string Seller => currentUserService?.UserId?.ToString("D")
                          ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                          ?? User.FindFirst("sub")?.Value
                          ?? throw new ResaleWorkflowException("MISSING_SUBJECT", 401);

    /// <summary>The signed-in user on an endpoint that guests may also call; null for guests.</summary>
    private Guid? Viewer
    {
        get
        {
            if (User.Identity?.IsAuthenticated != true) return null;
            if (currentUserService?.UserId is Guid id) return id;
            var raw = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst("sub")?.Value;
            return Guid.TryParse(raw, out var parsed) ? parsed : null;
        }
    }

    /// <summary>
    /// Niêm yết vé lên thị trường sau khi đã xác thực và khóa vé thành công qua MediatR (US-2.3)
    /// </summary>
    [Authorize]
    [HttpPost]
    [HttpPost("publish")]
    [HttpPost("/api/resale-listings")]
    [ProducesResponseType(typeof(ApiResponse<VerificationResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<VerificationResult>), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Publish(
        [FromBody] PublishBody body,
        [FromHeader(Name = "Idempotency-Key")] string? key,
        CancellationToken ct)
    {
        var safeKey = !string.IsNullOrWhiteSpace(key) ? key : Guid.NewGuid().ToString("D");
        var command = new PublishResaleListingCommand(Seller, safeKey, body);
        var result = await Mediator.Send(command, ct);
        return StatusCode(result.Data?.Status?.EndsWith("Pending", StringComparison.Ordinal) == true ? 202 : 200, result);
    }

    /// <summary>
    /// BE-CORE-5.2.2: Đăng bán danh sách N vé thành 1 bundle (bán lẻ hoặc bán trọn bộ)
    /// Hỗ trợ 1 Root Idempotency-Key duy nhất cho toàn bộ request.
    /// </summary>
    [Authorize]
    [HttpPost("bulk")]
    [HttpPost("multi")]
    [ProducesResponseType(typeof(ApiResponse<BulkPublishResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> BulkPublish(
        [FromBody] BulkPublishBody body,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        var rootKey = !string.IsNullOrWhiteSpace(idempotencyKey)
            ? idempotencyKey
            : Guid.NewGuid().ToString("D");

        var command = new CreateMultiResaleListingCommand
        {
            Seller = Seller,
            RootIdempotencyKey = rootKey,
            Body = body
        };
        var result = await Mediator.Send(command, ct);
        return Ok(result);
    }

    /// <summary>
    /// Xem danh sách vé đã xác thực đang niêm yết trên thị trường
    /// </summary>
    [AllowAnonymous]
    [HttpGet]
    [HttpGet("/api/resale-listings")]
    [ProducesResponseType(typeof(ApiResponse<PaginatedList<ResaleListingDetailDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Marketplace(
        [FromQuery] int page = 1,
        [FromQuery] int size = 20,
        [FromQuery] string? keyword = null,
        [FromQuery] Guid? eventId = null,
        [FromQuery] Guid? organizerId = null,
        [FromQuery] string? category = null,
        [FromQuery] string? city = null,
        [FromQuery] string? dateRange = null,
        [FromQuery] string? sortBy = null,
        CancellationToken ct = default)
    {
        var query = new GetMarketplaceListingsQuery(page, size, keyword, eventId, organizerId)
        {
            Category = category,
            City = city,
            DateRange = dateRange,
            SortBy = sortBy,
            ViewerId = Viewer
        };
        var result = await Mediator.Send(query, ct);
        return Ok(result);
    }

    /// <summary>
    /// SCRUM-26: Validate private listing access token and get listing detail (US-2.3)
    /// </summary>
    /// <param name="id">Listing ID</param>
    /// <param name="token">Private access token (required if listing is private)</param>
    /// <returns>Public / Private resale listing preview details</returns>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<ResaleListingDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetListingDetail([FromRoute] Guid id, [FromQuery] string? token = null)
    {
        var query = new GetResaleListingDetailQuery(id, token);
        var result = await Mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// SCRUM-30: Get private resale listing detail by private share token
    /// </summary>
    /// <param name="shareToken">Private share token from URL /p/{shareToken}</param>
    /// <returns>Private resale listing preview details</returns>
    [HttpGet("private/{shareToken}")]
    [ProducesResponseType(typeof(ApiResponse<ResaleListingDetailDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPrivateListingDetail([FromRoute] string shareToken)
    {
        var query = new GetResaleListingByPrivateTokenQuery(shareToken);
        var result = await Mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// SCRUM-32: BE-CORE-2.4.1 Get seller listings api (US-2.4)
    /// </summary>
    /// <param name="status">Optional status filter (e.g. Verified, Transacting, Sold, Cancelled)</param>
    /// <returns>List of seller's resale ticket listings</returns>
    [Authorize]
    [HttpGet("my-listings")]
    [ProducesResponseType(typeof(ApiResponse<List<SellerListingDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetMyListings([FromQuery] ListingStatus? status = null)
    {
        var query = new GetSellerListingsQuery(status);
        var result = await Mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// Get buyer's purchased ticket passes with official digital QR authentication
    /// </summary>
    /// <returns>List of purchased digital passes for current buyer</returns>
    [Authorize]
    [HttpGet("my-purchased-tickets")]
    [HttpGet("/api/v1/tickets/my-tickets")]
    [ProducesResponseType(typeof(ApiResponse<List<PurchasedTicketDto>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> GetMyPurchasedTickets()
    {
        var query = new GetMyPurchasedTicketsQuery();
        var result = await Mediator.Send(query);
        return Ok(result);
    }

    /// <summary>
    /// SCRUM-33: BE-CORE-2.4.2 Cancel resale listing api (US-2.4)
    /// </summary>
    /// <param name="id">Listing ID to cancel</param>
    /// <returns>Cancelled listing details</returns>
    [Authorize]
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(ApiResponse<CancelResaleListingResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> CancelListing([FromRoute] Guid id)
    {
        var command = new CancelResaleListingCommand(id);
        var result = await Mediator.Send(command);
        return Ok(result);
    }

    /// <summary>
    /// SCRUM-79 / BE-CORE-3.1.1: Hold listing for purchase (10-minute TRANSACTING lock &amp; unique VietQR payment reference)
    /// </summary>
    /// <param name="id">Listing ID to hold</param>
    /// <param name="request">Optional request payload including private access token and recipient info</param>
    /// <param name="ct">CancellationToken</param>
    /// <returns>Hold listing response including payment reference and escrow details</returns>
    [Authorize]
    [HttpPost("{id:guid}/hold")]
    [ProducesResponseType(typeof(ApiResponse<HoldListingForPurchaseResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> HoldListing(
        [FromRoute] Guid id,
        [FromBody] HoldListingForPurchaseRequest? request,
        CancellationToken ct)
    {
        var command = new HoldListingForPurchaseCommand
        {
            ListingId = id,
            PrivateAccessToken = request?.PrivateAccessToken,
            RecipientName = request?.RecipientName,
            RecipientEmail = request?.RecipientEmail,
            RecipientIdCard = request?.RecipientIdCard,
            RecipientPhone = request?.RecipientPhone,
            BuyAsBundle = request?.BuyAsBundle,
            SelectedListingIds = request?.SelectedListingIds
        };

        var result = await Mediator.Send(command, ct);
        return Ok(result);
    }

    /// <summary>
    /// SCRUM-87 / BE-CORE-3.2.2: Buyer polls escrow payment status after VietQR hold.
    /// </summary>
    [Authorize]
    [HttpGet("{id:guid}/payment-status")]
    [ProducesResponseType(typeof(ApiResponse<GetPaymentStatusDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetPaymentStatus([FromRoute] Guid id, CancellationToken ct)
    {
        var result = await Mediator.Send(new GetPaymentStatusQuery(id), ct);
        return Ok(result);
    }

    /// <summary>
    /// BE-CORE-3.1.5: Release hold early by buyer (Cancel hold &amp; revert listing status to VERIFIED immediately)
    /// </summary>
    /// <param name="id">Listing ID to release hold</param>
    /// <param name="ct">CancellationToken</param>
    /// <returns>Release hold response including updated listing status</returns>
    [Authorize]
    [HttpPost("{id:guid}/release-hold")]
    [ProducesResponseType(typeof(ApiResponse<ReleaseListingHoldResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ReleaseHold([FromRoute] Guid id, CancellationToken ct)
    {
        var command = new ReleaseListingHoldCommand(id);
        var result = await Mediator.Send(command, ct);
        return Ok(result);
    }

    /// <summary>
    /// DEV ONLY: Giả lập thanh toán thành công cho phiên giữ vé đang chờ thanh toán.
    /// Chỉ hoạt động ở môi trường Development. Production tự động trả 404.
    /// </summary>
    [Authorize]
    [HttpPost("{id:guid}/simulate-payment")]
    [ProducesResponseType(typeof(ApiResponse<ProcessSePayWebhookResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> SimulatePaymentSuccess([FromRoute] Guid id, CancellationToken ct)
    {
        // FIX Lỗi 08: Chặn endpoint simulate-payment trên môi trường Production.
        // Endpoint này là Fake Path vi phạm kiến trúc nếu bị lộ ra ngoài.
        if (!env.IsDevelopment())
        {
            return NotFound();
        }

        var result = await Mediator.Send(new SimulatePaymentSuccessCommand(id), ct);
        return Ok(result);
    }

    /// <summary>
    /// BE-CORE-2.6.2: Retrieve current public resale fee policy (buyer &amp; seller percentages, minimum fees)
    /// Hỗ trợ cả 3 route aliases: fee-policy, fee-config và /api/v1/fee-settings/public
    /// </summary>
    [AllowAnonymous]
    [HttpGet("fee-policy")]
    [HttpGet("fee-config")]
    [HttpGet("/api/v1/fee-settings/public")]
    [ProducesResponseType(typeof(ApiResponse<ResaleFeeConfig>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetFeePolicy(CancellationToken ct)
    {
        var result = await Mediator.Send(new GetFeeSettingsQuery(), ct);
        return Ok(result);
    }
}


