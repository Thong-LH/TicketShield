using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.ResaleListings.Common;

/// <summary>
/// D8 / BR-U01: an admin locked or banned a seller. Their listings that nobody has paid for leave the market
/// (Cancelled, so unlocking the account later never puts them back by itself) and the organizer is asked to
/// give the tickets back. Orders already paid are not touched: they are paid out on their normal schedule.
/// A hold that is still waiting for payment is cancelled; money arriving for it later is refunded (BR-E07).
/// </summary>
public static class SellerSuspension
{
    public sealed record Result(int Unlisted, int CancelledHolds, IReadOnlyList<string> OrganizerFailures);

    public static async Task<Result> UnlistAsync(
        ITicketShieldDbContext db,
        ITicketVerificationService? verification,
        Guid sellerId,
        ILogger? logger,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var listings = await db.ResaleListings
            .Where(l => l.SellerId == sellerId &&
                        (l.ListingStatus == ListingStatus.Verified || l.ListingStatus == ListingStatus.Transacting))
            .ToListAsync(cancellationToken);
        var listingIds = listings.Select(l => l.Id).ToList();

        // A listing whose order is paid or being reconciled is sold, whatever its own status says: leave it.
        var paidListingIds = await db.EscrowTransactionListings
            .Where(link => listingIds.Contains(link.ListingId) &&
                           (link.Escrow.Status == EscrowStatus.Locked || link.Escrow.Status == EscrowStatus.TransferNeedsReview))
            .Select(link => link.ListingId)
            .ToListAsync(cancellationToken);
        paidListingIds.AddRange(await db.EscrowTransactions
            .Where(e => listingIds.Contains(e.ListingId) &&
                        (e.Status == EscrowStatus.Locked || e.Status == EscrowStatus.TransferNeedsReview))
            .Select(e => e.ListingId)
            .ToListAsync(cancellationToken));
        var toUnlist = listings.Where(l => !paidListingIds.Contains(l.Id)).ToList();
        var unlistIds = toUnlist.Select(l => l.Id).ToList();

        var pendingHolds = await db.EscrowTransactions
            .Where(e => e.SellerId == sellerId && e.Status == EscrowStatus.Pending &&
                        (unlistIds.Contains(e.ListingId) || e.EscrowListings.Any(link => unlistIds.Contains(link.ListingId))))
            .ToListAsync(cancellationToken);
        foreach (var hold in pendingHolds)
        {
            hold.Status = EscrowStatus.Cancelled;
            hold.UpdatedAt = now;
        }

        var failures = new List<string>();
        foreach (var listing in toUnlist)
        {
            listing.ListingStatus = ListingStatus.Cancelled;
            listing.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);

        if (verification != null)
        {
            // ADM-15: an earlier suspension may have taken listings down without getting the tickets back from the
            // organizer. Retry those too: listings of this seller that are Cancelled, were never handed to a buyer, and
            // whose show is still ahead. A listing whose workflow is already closed returns at once, so this is safe to
            // repeat. Refunded counts as never handed over: a payment that came after the hold ended is sent back and
            // the listing stays on sale (TC-PAY-12), and a ticket that did go to a buyer has its listing Sold, not Cancelled.
            var neverPaid = new[] { EscrowStatus.Pending, EscrowStatus.Cancelled, EscrowStatus.Expired, EscrowStatus.Refunded };
            var leftovers = await db.ResaleListings
                .Where(l => l.SellerId == sellerId &&
                            l.ListingStatus == ListingStatus.Cancelled &&
                            l.Event.EventStartAt > now &&
                            !unlistIds.Contains(l.Id) &&
                            !db.EscrowTransactions.Any(e => e.ListingId == l.Id && !neverPaid.Contains(e.Status)) &&
                            !db.EscrowTransactionListings.Any(link => link.ListingId == l.Id && !neverPaid.Contains(link.Escrow.Status)))
                .ToListAsync(cancellationToken);

            foreach (var listing in toUnlist.Concat(leftovers))
            {
                try
                {
                    await verification.CancelByListingId(sellerId.ToString("D"), listing.Id, listing.Id.ToString("D"), cancellationToken);
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Organizer did not unlock ticket {Code} of suspended seller {SellerId}.", listing.OriginalTicketCode, sellerId);
                    failures.Add(listing.OriginalTicketCode);
                }
            }
        }

        return new Result(toUnlist.Count, pendingHolds.Count, failures);
    }
}
