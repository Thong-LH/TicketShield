using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support;

internal static class SupportVerificationGuard
{
    public static bool IsUnlockableState(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return false;
        var normalized = state.Trim();
        return !normalized.Equals("Closed", StringComparison.OrdinalIgnoreCase)
            && !normalized.Equals("Rejected", StringComparison.OrdinalIgnoreCase)
            && !normalized.Equals("Published", StringComparison.OrdinalIgnoreCase)
            && !normalized.Equals("Transferred", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<string?> GetBlockingReasonForTicketAsync(
        ITicketShieldDbContext db,
        SupportRequest request,
        string? ticketCode,
        CancellationToken cancellationToken)
    {
        var normalizedCode = ticketCode?.Trim();
        var listingsQuery = db.ResaleListings.AsNoTracking().Where(l => l.SellerId == request.UserId);

        List<ResaleListing> matchingListings;
        if (!string.IsNullOrWhiteSpace(normalizedCode))
        {
            matchingListings = await listingsQuery
                .Where(l => l.OriginalTicketCode == normalizedCode)
                .ToListAsync(cancellationToken);
        }
        else if (request.RelatedListingId.HasValue)
        {
            matchingListings = await listingsQuery
                .Where(l => l.Id == request.RelatedListingId.Value)
                .ToListAsync(cancellationToken);
        }
        else
        {
            matchingListings = [];
        }

        var blockingListing = matchingListings.FirstOrDefault(
            l => l.ListingStatus is ListingStatus.Transacting or ListingStatus.Sold);
        if (blockingListing is not null)
        {
            return $"Blocked: ticket {blockingListing.OriginalTicketCode} has a listing in {blockingListing.ListingStatus} status.";
        }

        var listingIds = matchingListings.Select(l => l.Id).ToList();
        if (listingIds.Count > 0)
        {
            var linkedEscrowIdsFromBundle = await db.EscrowTransactionListings.AsNoTracking()
                .Where(el => listingIds.Contains(el.ListingId))
                .Select(el => el.EscrowId)
                .ToListAsync(cancellationToken);

            var blockingEscrow = await db.EscrowTransactions.AsNoTracking()
                .Where(e => (listingIds.Contains(e.ListingId) || linkedEscrowIdsFromBundle.Contains(e.Id))
                         && (e.Status == EscrowStatus.Pending
                             || e.Status == EscrowStatus.Locked
                             || e.Status == EscrowStatus.TransferNeedsReview
                             || e.Status == EscrowStatus.Releasing))
                .FirstOrDefaultAsync(cancellationToken);

            if (blockingEscrow is not null)
            {
                return $"Blocked: active order is in {blockingEscrow.Status} status.";
            }
        }

        if (request.RelatedEscrowId.HasValue)
        {
            var linkedEscrow = await db.EscrowTransactions.AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == request.RelatedEscrowId.Value, cancellationToken);

            if (linkedEscrow is not null
                && linkedEscrow.SellerId == request.UserId
                && linkedEscrow.Status is EscrowStatus.Pending or EscrowStatus.Locked or EscrowStatus.TransferNeedsReview or EscrowStatus.Releasing)
            {
                var linkedListing = await db.ResaleListings.AsNoTracking()
                    .FirstOrDefaultAsync(l => l.Id == linkedEscrow.ListingId, cancellationToken);

                if (string.IsNullOrWhiteSpace(normalizedCode)
                    || string.IsNullOrWhiteSpace(linkedListing?.OriginalTicketCode)
                    || string.Equals(linkedListing.OriginalTicketCode.Trim(), normalizedCode, StringComparison.OrdinalIgnoreCase))
                {
                    return $"Blocked: linked order is in {linkedEscrow.Status} status.";
                }
            }
        }

        return null;
    }
}
