using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.Organizers.Queries.GetOrganizerTicketResaleTimeline;

public sealed class GetOrganizerTicketResaleTimelineQueryHandler(ITicketShieldDbContext dbContext)
    : IRequestHandler<GetOrganizerTicketResaleTimelineQuery, ApiResponse<OrganizerTicketResaleTimelineDto>>
{
    public async Task<ApiResponse<OrganizerTicketResaleTimelineDto>> Handle(
        GetOrganizerTicketResaleTimelineQuery request,
        CancellationToken cancellationToken)
    {
        var code = request.TicketCode?.Trim();
        if (string.IsNullOrWhiteSpace(code))
        {
            return ApiResponse<OrganizerTicketResaleTimelineDto>.SuccessResponse(
                new OrganizerTicketResaleTimelineDto(string.Empty, Array.Empty<OrganizerTicketResaleEntryDto>()),
                "Resale timeline retrieved.");
        }

        var candidates = await dbContext.EscrowTransactions
            .AsNoTracking()
            .Include(e => e.Listing)
                .ThenInclude(l => l.Event)
            .Include(e => e.Seller)
            .Include(e => e.Buyer)
            .Include(e => e.PayoutTransaction)
            .Where(e => (e.Listing != null && e.Listing.OriginalTicketCode == code)
                     || (e.NewTicketCode != null && e.NewTicketCode.Contains(code)))
            .ToListAsync(cancellationToken);

        var matched = candidates
            .Where(e => string.Equals(e.Listing?.OriginalTicketCode, code, StringComparison.OrdinalIgnoreCase)
                     || SplitCodes(e.NewTicketCode).Any(c => string.Equals(c, code, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(e => e.CreatedAt)
            .ToList();

        var paymentRefs = matched
            .Select(e => e.PaymentReference)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var escrowIds = matched.Select(e => e.Id).ToList();
        var incomingTransfers = escrowIds.Count == 0 && paymentRefs.Count == 0
            ? new List<TicketShield.Domain.Entities.IncomingTransfer>()
            : await dbContext.IncomingTransfers
                .AsNoTracking()
                .Where(t => (t.EscrowId != null && escrowIds.Contains(t.EscrowId.Value))
                         || (t.PaymentReference != null && paymentRefs.Contains(t.PaymentReference)))
                .ToListAsync(cancellationToken);

        var incomingByEscrow = incomingTransfers
            .Where(t => t.EscrowId.HasValue)
            .GroupBy(t => t.EscrowId!.Value)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.CreatedAt).First());

        var incomingByRef = incomingTransfers
            .Where(t => !string.IsNullOrWhiteSpace(t.PaymentReference))
            .GroupBy(t => t.PaymentReference!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.CreatedAt).First(), StringComparer.OrdinalIgnoreCase);

        var entries = matched.Select(e =>
        {
            DateTimeOffset? buyerPaidAt = null;
            if (incomingByEscrow.TryGetValue(e.Id, out var byEscrow))
            {
                buyerPaidAt = byEscrow.TransactionDate ?? byEscrow.CreatedAt;
            }
            else if (!string.IsNullOrWhiteSpace(e.PaymentReference) && incomingByRef.TryGetValue(e.PaymentReference, out var byRef))
            {
                buyerPaidAt = byRef.TransactionDate ?? byRef.CreatedAt;
            }
            else if (!string.IsNullOrWhiteSpace(e.BankTransactionReference))
            {
                buyerPaidAt = e.TransferredAt ?? e.UpdatedAt;
            }

            return new OrganizerTicketResaleEntryDto(
                EscrowId: e.Id,
                ListingId: e.ListingId,
                EventName: e.Listing?.Event?.Name ?? string.Empty,
                EventStartAt: e.Listing?.Event?.EventStartAt ?? default,
                OriginalTicketCode: e.Listing?.OriginalTicketCode ?? string.Empty,
                NewTicketCode: e.NewTicketCode,
                SellerName: e.Seller?.FullName ?? string.Empty,
                SellerEmail: e.Seller?.Email ?? string.Empty,
                BuyerName: e.RecipientName ?? e.Buyer?.FullName ?? string.Empty,
                BuyerEmail: e.RecipientEmail ?? e.Buyer?.Email ?? string.Empty,
                RecipientPhone: !string.IsNullOrWhiteSpace(e.RecipientPhone) ? e.RecipientPhone : e.Buyer?.PhoneNumber,
                ResalePrice: e.OriginalTicketPrice,
                TotalBuyerPaid: e.TotalBuyerPaid,
                NetSellerPayout: e.NetSellerPayout,
                EscrowStatus: e.Status.ToString(),
                PayoutStatus: e.PayoutTransaction?.Status.ToString(),
                PaymentReference: e.PaymentReference,
                BuyerPaidAt: buyerPaidAt,
                TransferredAt: e.TransferredAt,
                PayoutCompletedAt: e.PayoutTransaction?.ProcessedAt,
                CreatedAt: e.CreatedAt);
        }).ToList();

        return ApiResponse<OrganizerTicketResaleTimelineDto>.SuccessResponse(
            new OrganizerTicketResaleTimelineDto(code, entries),
            "Resale timeline retrieved.");
    }

    private static IEnumerable<string> SplitCodes(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return Array.Empty<string>();
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
}
