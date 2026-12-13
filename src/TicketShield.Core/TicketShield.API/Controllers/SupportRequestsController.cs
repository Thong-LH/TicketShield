using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Commands.CreateSupportRequest;
using TicketShield.Application.Features.Support.Commands.CustomerSupportAction;
using TicketShield.Application.Features.Support.Commands.ReplySupportRequest;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Application.Features.Support.Queries.GetMySupportRequests;
using TicketShield.Application.Features.Support.Queries.GetSupportRequestDetail;

namespace TicketShield.API.Controllers;

[Authorize]
[Route("api/v1/support-requests")]
public class SupportRequestsController(IStorageService storageService) : ApiControllerBase
{
    private const long MaxAttachmentBytes = 5 * 1024 * 1024;
    private static readonly HashSet<string> AllowedContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/jpeg", "image/png", "image/webp"
    };

    [HttpPost]
    [ProducesResponseType(typeof(ApiResponse<SupportRequestDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Create([FromBody] CreateSupportRequestCommand command, CancellationToken ct)
    {
        var result = await Mediator.Send(command, ct);
        return Ok(result);
    }

    [HttpPost("upload-attachment")]
    [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
    public async Task<IActionResult> UploadAttachment(IFormFile file, CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(ApiResponse<object>.FailureResponse("Attachment file is required."));
        }

        if (file.Length > MaxAttachmentBytes)
        {
            return BadRequest(ApiResponse<object>.FailureResponse("Attachment must be 5 MB or smaller."));
        }

        if (!AllowedContentTypes.Contains(file.ContentType))
        {
            return BadRequest(ApiResponse<object>.FailureResponse("Only JPG, PNG, or WebP images are supported."));
        }

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        var dataUrl = $"data:{file.ContentType};base64,{Convert.ToBase64String(ms.ToArray())}";
        var fileName = $"support-{Guid.NewGuid():N}";
        var url = await storageService.UploadAsync(dataUrl, fileName, "support-receipts", ct);

        return Ok(ApiResponse<object>.SuccessResponse(new { url }, "Attachment uploaded."));
    }

    [HttpGet("mine")]
    [ProducesResponseType(typeof(ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMine(CancellationToken ct)
    {
        var result = await Mediator.Send(new GetMySupportRequestsQuery(), ct);
        return Ok(result);
    }

    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(ApiResponse<SupportRequestDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetDetail(
        [FromRoute] Guid id,
        [FromQuery] DateTimeOffset? after,
        [FromQuery] Guid? afterId,
        CancellationToken ct)
    {
        var result = await Mediator.Send(new GetSupportRequestDetailQuery(id, after, afterId), ct);
        return Ok(result);
    }

    public sealed record CustomerReplyBody(string Content, string? AttachmentUrl = null, bool ConfirmDisputeConvert = false);

    [HttpPost("{id:guid}/messages")]
    [ProducesResponseType(typeof(ApiResponse<SupportRequestMessageDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> Reply([FromRoute] Guid id, [FromBody] CustomerReplyBody body, CancellationToken ct)
    {
        var result = await Mediator.Send(new ReplySupportRequestCommand
        {
            RequestId = id,
            Content = body.Content,
            AttachmentUrl = body.AttachmentUrl,
            ConfirmDisputeConvert = body.ConfirmDisputeConvert,
            AsStaff = false,
            IsInternal = false
        }, ct);
        return Ok(result);
    }

    public sealed record CustomerActionBody(string Action, string? Reason = null);

    [HttpPost("{id:guid}/actions")]
    [ProducesResponseType(typeof(ApiResponse<SupportRequestDetailDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> PerformAction([FromRoute] Guid id, [FromBody] CustomerActionBody body, CancellationToken ct)
    {
        var result = await Mediator.Send(new CustomerSupportActionCommand
        {
            RequestId = id,
            Action = body.Action,
            Reason = body.Reason
        }, ct);
        return Ok(result);
    }
}
