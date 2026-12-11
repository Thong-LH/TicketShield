using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.ResaleListings.Common;

/// <summary>
/// Shared ownership and concurrency-safe lookup helpers for flexible bundle parallel holds.
/// Prevents one order's completion, cancellation, expiry, or compensation from releasing tickets
/// currently reserved or paid in another active order.
/// </summary>
public static class BundleHoldScope
{
    public static async Task<List<Guid>> ResolveEscrowListingIdsAsync(
        ITicketShieldDbContext db,
        EscrowTransaction escrow,
        CancellationToken ct)
    {
        var linkedIds = await db.EscrowTransactionListings
            .Where(etl => etl.EscrowId == escrow.Id)
            .Select(etl => etl.ListingId)
            .ToListAsync(ct);

        if (linkedIds.Count > 0)
        {
            return linkedIds;
        }

        if (escrow.BundleId.HasValue)
        {
            var bundleListingIds = await db.ResaleListings
                .Where(l => l.BundleId == escrow.BundleId.Value)
                .Select(l => l.Id)
                .ToListAsync(ct);

            if (bundleListingIds.Count > 0)
            {
                return bundleListingIds;
            }
        }

        return escrow.ListingId != Guid.Empty
            ? new List<Guid> { escrow.ListingId }
            : new List<Guid>();
    }

    // Link rows record the purchased tickets. Orders predating the link table
    // stored either a whole bundle or a single listing.
    public static IQueryable<EscrowTransaction> OrdersForListings(
        ITicketShieldDbContext db, IReadOnlyCollection<Guid> listingIds)
    {
        var bundleIds = db.ResaleListings
            .Where(l => listingIds.Contains(l.Id) && l.BundleId.HasValue)
            .Select(l => l.BundleId);
        return db.EscrowTransactions.Where(e =>
            e.EscrowListings.Any(link => listingIds.Contains(link.ListingId)) ||
            (!e.EscrowListings.Any() && (listingIds.Contains(e.ListingId) ||
                (e.BundleId.HasValue && bundleIds.Contains(e.BundleId)))));
    }

    public static Task<HashSet<Guid>> GetProtectedListingIdsAsync(
        ITicketShieldDbContext db, IReadOnlyCollection<Guid> listingIds,
        Guid? excludeEscrowId, DateTimeOffset now, CancellationToken ct)
    {
        var orders = ActiveOrders(db, now).Where(e => e.Id != excludeEscrowId);
        return OccupiedListingIdsAsync(db, listingIds, orders, ct);
    }

    public static Task<HashSet<Guid>> GetOtherBuyerHeldListingIdsAsync(
        ITicketShieldDbContext db, IReadOnlyCollection<Guid> listingIds,
        Guid buyerId, DateTimeOffset now, CancellationToken ct)
    {
        var orders = ActiveOrders(db, now).Where(e => e.Status != EscrowStatus.Pending || e.BuyerId != buyerId);
        return OccupiedListingIdsAsync(db, listingIds, orders, ct);
    }

    private static IQueryable<EscrowTransaction> ActiveOrders(ITicketShieldDbContext db, DateTimeOffset now) =>
        db.EscrowTransactions.Where(e => (e.Status == EscrowStatus.Pending && e.UnlockAt > now) ||
            e.Status == EscrowStatus.Locked || e.Status == EscrowStatus.Releasing ||
            e.Status == EscrowStatus.Disputed || e.Status == EscrowStatus.TransferNeedsReview);

    private static async Task<HashSet<Guid>> OccupiedListingIdsAsync(
        ITicketShieldDbContext db, IReadOnlyCollection<Guid> listingIds,
        IQueryable<EscrowTransaction> orders, CancellationToken ct)
    {
        var occupied = await db.ResaleListings
            .Where(l => listingIds.Contains(l.Id) && orders.Any(e =>
                e.EscrowListings.Any(link => link.ListingId == l.Id) ||
                (!e.EscrowListings.Any() && (e.ListingId == l.Id ||
                    (e.BundleId.HasValue && e.BundleId == l.BundleId)))))
            .Select(l => l.Id)
            .ToListAsync(ct);
        return occupied.ToHashSet();
    }
}
