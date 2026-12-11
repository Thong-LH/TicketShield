using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.ResaleListings.Queries.GetMyPurchasedTickets;

public class GetMyPurchasedTicketsQueryHandler : IRequestHandler<GetMyPurchasedTicketsQuery, ApiResponse<List<PurchasedTicketDto>>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ICurrentUserService? _currentUserService;

    public GetMyPurchasedTicketsQueryHandler(ITicketShieldDbContext dbContext, ICurrentUserService? currentUserService = null)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
    }

    public async Task<ApiResponse<List<PurchasedTicketDto>>> Handle(GetMyPurchasedTicketsQuery request, CancellationToken cancellationToken)
    {
        var buyerId = _currentUserService?.UserId ?? Guid.Empty;
        var buyerEmail = _currentUserService?.Email?.Trim().ToLowerInvariant();

        if (buyerId == Guid.Empty && string.IsNullOrWhiteSpace(buyerEmail))
        {
            throw new UnauthorizedException("You must be signed in to view your purchased tickets.");
        }

        // Query successful purchases for this buyer (match by buyerId or recipientEmail or Buyer.Email)
        var query = _dbContext.EscrowTransactions
            .AsNoTracking()
            .Include(e => e.Listing)
                .ThenInclude(l => l.Event)
            .Include(e => e.Listing)
                .ThenInclude(l => l.Tier)
            .Include(e => e.Buyer)
            .Include(e => e.Dispute)
            .AsQueryable();

        if (buyerId != Guid.Empty && !string.IsNullOrWhiteSpace(buyerEmail))
        {
            query = query.Where(e => e.BuyerId == buyerId || 
                                     (e.RecipientEmail != null && e.RecipientEmail.ToLower() == buyerEmail) || 
                                     (e.Buyer != null && e.Buyer.Email.ToLower() == buyerEmail));
        }
        else if (buyerId != Guid.Empty)
        {
            query = query.Where(e => e.BuyerId == buyerId);
        }
        else
        {
            query = query.Where(e => (e.RecipientEmail != null && e.RecipientEmail.ToLower() == buyerEmail) || 
                                     (e.Buyer != null && e.Buyer.Email.ToLower() == buyerEmail));
        }

        query = query.Where(e =>
            e.Status == EscrowStatus.Locked ||
            e.Status == EscrowStatus.Releasing ||
            e.Status == EscrowStatus.Disputed ||
            // BR-E08: paid, transfer being confirmed with the organizer. Shown as PROCESSING, without codes.
            e.Status == EscrowStatus.TransferNeedsReview ||
            // Hoàn tiền nhờ khiếu nại vẫn hiện để người mua xem được kết quả.
            ((e.Status == EscrowStatus.Refunded || e.Status == EscrowStatus.RefundQueued) &&
                e.Dispute != null && e.Dispute.Resolution == DisputeResolution.RefundBuyer) ||
            (e.Status == EscrowStatus.Released &&
             (!string.IsNullOrEmpty(e.BankTransactionReference) ||
              !string.IsNullOrEmpty(e.NewTicketCode))));

        var purchases = await query
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync(cancellationToken);

        // New combo purchases persist the exact listings selected by the buyer.
        // Do not infer them from BundleId: a sell-separately bundle can contain
        // listings that were deliberately left behind in the marketplace.
        var purchaseIds = purchases.Select(e => e.Id).ToList();
        var selectedListingLinks = purchaseIds.Count == 0
            ? new List<EscrowTransactionListing>()
            : await _dbContext.EscrowTransactionListings
                .AsNoTracking()
                .Where(link => purchaseIds.Contains(link.EscrowId))
                .ToListAsync(cancellationToken);
        var selectedListingIdsByEscrow = selectedListingLinks
            .GroupBy(link => link.EscrowId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(link => link.ListingId).ToList());

        // Escrow state is about payment protection, not gate admission. Read the
        // organizer-synchronised ticket state too, so a scanned pass is shown as USED.
        var purchasedTicketCodes = purchases
            .SelectMany(e => SplitIssuedCodes(e.NewTicketCode))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var usedTicketCodes = purchasedTicketCodes.Count == 0
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : (await _dbContext.Tickets
                .AsNoTracking()
                .Where(t => purchasedTicketCodes.Contains(t.TicketCode) && t.Status == TicketStatus.Used)
                .Select(t => t.TicketCode)
                .ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var dtos = new List<PurchasedTicketDto>();

        foreach (var e in purchases)
        {
            var eventName = e.Listing?.Event?.Name ?? "Concert Pass";
            var eventVenue = e.Listing?.Event?.Venue ?? "Stadium";
            var eventStart = e.Listing?.Event?.EventStartAt ?? e.CreatedAt.AddDays(30);
            var tierName = e.Listing?.Tier?.TierName ?? "Standard Pass";
            var rawSeatZone = !string.IsNullOrWhiteSpace(e.Listing?.SeatZone) ? e.Listing.SeatZone : tierName;
            var refundApproved = e.Status is EscrowStatus.Refunded or EscrowStatus.RefundQueued;
            // BR-E08: no code reaches the buyer until the organizer confirms the transfer; if the order ends in
            // a refund these tickets are revoked.
            var underReview = e.Status == EscrowStatus.TransferNeedsReview;
            var passCode = refundApproved || underReview ? string.Empty : e.NewTicketCode?.Trim() ?? string.Empty;
            var qrPayload = !refundApproved && !underReview && !string.IsNullOrWhiteSpace(e.QrCodeData)
                ? e.QrCodeData.Trim()
                : passCode;

            var status = e.Status switch
            {
                EscrowStatus.Pending => "PENDING_PAYMENT",
                EscrowStatus.Locked => "IN_ESCROW",
                EscrowStatus.Releasing => "RELEASING",
                EscrowStatus.Released => "VALID",
                EscrowStatus.Disputed => "DISPUTED",
                EscrowStatus.Refunded => "REFUNDED",
                EscrowStatus.RefundQueued => "REFUND_QUEUED",
                EscrowStatus.TransferNeedsReview => "PROCESSING",
                _ => e.Status.ToString()
            };

            // Only a bundle-scoped escrow represents a combo purchase. A
            // listing may belong to a sell-separately bundle, but a single
            // purchase of that listing must never expand into its siblings.
            var bundleId = e.BundleId;

            // Chỉ dựng combo từ listing THẬT trong DB. Không bao giờ suy diễn mã vé
            // bằng cách nối hậu tố (ví dụ "-T1") khi thiếu vé thật.
            List<ResaleListing> bundleListings = new();
            if (selectedListingIdsByEscrow.TryGetValue(e.Id, out var selectedListingIds))
            {
                bundleListings = await _dbContext.ResaleListings
                    .AsNoTracking()
                    .Include(l => l.Tier)
                    .Where(l => selectedListingIds.Contains(l.Id))
                    .OrderBy(l => l.CreatedAt)
                    .ThenBy(l => l.Id)
                    .ToListAsync(cancellationToken);
            }
            // Existing paid escrows created before the link table have no rows;
            // retain their old bundle behaviour so their passes remain visible.
            else if (bundleId != null)
            {
                bundleListings = await _dbContext.ResaleListings
                    .AsNoTracking()
                    .Include(l => l.Tier)
                    .Where(l => l.BundleId == bundleId)
                    .OrderBy(l => l.CreatedAt)
                    .ThenBy(l => l.Id)
                    .ToListAsync(cancellationToken);
            }

            // Mã vé được cấp theo đúng thứ tự listing đã sang tên ở SePay webhook.
            var issuedCodes = underReview ? new List<string>() : SplitIssuedCodes(e.NewTicketCode);
            var issuedQrCodes = underReview ? new List<string>() : SplitIssuedCodes(e.QrCodeData);
            var refundedCode = refundApproved && issuedCodes.Count > 1
                ? e.Dispute?.DisputedTicketCode
                : null;
            var partialRefund = refundedCode != null && issuedCodes.Count == bundleListings.Count &&
                issuedCodes.Contains(refundedCode, StringComparer.Ordinal);

            var effectiveBundleTotal = bundleListings.Count >= 2 ? bundleListings.Count : 1;
            var bundleItems = new List<PurchasedTicketItemDto>();

            for (var index = 0; index < bundleListings.Count; index++)
            {
                var bl = bundleListings[index];
                var itemTier = bl.Tier?.TierName ?? tierName;
                var itemSeat = !string.IsNullOrWhiteSpace(bl.SeatZone) ? bl.SeatZone : itemTier;
                var itemCode = index < issuedCodes.Count ? issuedCodes[index] : string.Empty;
                var itemQr = index < issuedQrCodes.Count ? issuedQrCodes[index] : itemCode;
                var hidePass = refundApproved && (!partialRefund || itemCode == refundedCode);
                var itemStatus = hidePass
                    ? (e.Status == EscrowStatus.Refunded ? "REFUNDED" : "CANCELLED")
                    : usedTicketCodes.Contains(itemCode) ? "USED" : partialRefund ? "VALID" : status;

                bundleItems.Add(new PurchasedTicketItemDto
                {
                    ListingId = bl.Id,
                    TicketCode = hidePass ? string.Empty : itemCode,
                    Status = itemStatus,
                    SeatZone = itemSeat,
                    QrCodeData = hidePass ? string.Empty : itemQr,
                    QrCodeImageUrl = hidePass ? string.Empty : BuildQrImageUrl(itemQr)
                });
            }

            // Vé đầu tiên CHƯA quét cổng làm vé chính, để quét một vé không khóa luôn các vé còn lại của gói.
            // Vé đã hoàn tiền không còn mã, nên cũng không thể được chọn làm vé chính.
            var primaryItem = bundleItems.FirstOrDefault(item => item.TicketCode.Length > 0 && item.Status != "USED")
                ?? bundleItems.FirstOrDefault(item => item.TicketCode.Length > 0)
                ?? bundleItems.FirstOrDefault();
            var primaryPassCode = primaryItem is { TicketCode.Length: > 0 } ? primaryItem.TicketCode : passCode;
            var primaryQrPayload = primaryItem is { QrCodeData.Length: > 0 } ? primaryItem.QrCodeData : qrPayload;
            var primaryStatus = primaryItem?.Status
                ?? (!string.IsNullOrWhiteSpace(primaryPassCode) && usedTicketCodes.Contains(primaryPassCode)
                    ? "USED"
                    : status);

            dtos.Add(new PurchasedTicketDto
            {
                EscrowId = e.Id,
                ListingId = e.ListingId,
                EventId = e.Listing?.EventId ?? Guid.Empty,
                EventName = eventName,
                EventVenue = eventVenue,
                EventBannerUrl = e.Listing?.Event?.BannerUrl,
                EventStartAt = eventStart,
                TierName = tierName,
                SeatZone = primaryItem?.SeatZone ?? rawSeatZone,
                TicketPassCode = primaryPassCode,
                TotalAmountPaid = e.TotalBuyerPaid,
                Status = primaryStatus,
                PaymentReference = e.PaymentReference,
                HoldExpiresAt = null,
                EscrowStatus = e.Status.ToString(),
                EscrowUnlockAt = e.Status == EscrowStatus.Locked ? e.UnlockAt : null,
                RecipientName = e.RecipientName ?? e.Buyer?.FullName ?? "Buyer",
                RecipientEmail = e.RecipientEmail ?? e.Buyer?.Email ?? "",
                RecipientPhone = !string.IsNullOrWhiteSpace(e.RecipientPhone) ? e.RecipientPhone : e.Buyer?.PhoneNumber,
                QrCodeData = primaryQrPayload,
                QrCodeImageUrl = BuildQrImageUrl(primaryQrPayload),
                PurchasedAt = e.CreatedAt,
                // Người nhận vé theo email thấy trạng thái nhưng không có mã để mở tiến độ.
                DisputeId = buyerId != Guid.Empty && e.BuyerId == buyerId ? e.Dispute?.Id : null,
                DisputeWaived = e.DisputeWaived,
                BundleId = bundleId,
                BundleTotalTickets = effectiveBundleTotal >= 2 ? effectiveBundleTotal : null,
                BundleItems = bundleItems
            });
        }

        return ApiResponse<List<PurchasedTicketDto>>.SuccessResponse(dtos, "Purchased tickets retrieved successfully.");
    }

    private static List<string> SplitIssuedCodes(string? rawCodes)
    {
        if (string.IsNullOrWhiteSpace(rawCodes))
        {
            return new List<string>();
        }

        return rawCodes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    private static string BuildQrImageUrl(string payload)
    {
        return string.IsNullOrWhiteSpace(payload)
            ? string.Empty
            : $"https://api.qrserver.com/v1/create-qr-code/?size=300x300&data={Uri.EscapeDataString(payload)}";
    }
}
