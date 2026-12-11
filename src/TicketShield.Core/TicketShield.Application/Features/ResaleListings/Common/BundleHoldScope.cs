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

    public static async Task<HashSet<Guid>> GetProtectedListingIdsAsync(
        ITicketShieldDbContext db,
        IReadOnlyCollection<Guid> listingIds,
        Guid? excludeEscrowId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (listingIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var viaLinks = await db.EscrowTransactionListings
            .Where(etl => listingIds.Contains(etl.ListingId) &&
                          (!excludeEscrowId.HasValue || etl.EscrowId != excludeEscrowId.Value) &&
                          ((etl.Escrow.Status == EscrowStatus.Pending &&
                            etl.Escrow.UnlockAt.HasValue &&
                            etl.Escrow.UnlockAt.Value > now) ||
                           etl.Escrow.Status == EscrowStatus.Locked ||
                           etl.Escrow.Status == EscrowStatus.Releasing ||
                           etl.Escrow.Status == EscrowStatus.Disputed ||
                           etl.Escrow.Status == EscrowStatus.TransferNeedsReview))
            .Select(etl => etl.ListingId)
            .ToListAsync(ct);

        var viaDirect = await db.EscrowTransactions
            .Where(e => listingIds.Contains(e.ListingId) &&
                        (!excludeEscrowId.HasValue || e.Id != excludeEscrowId.Value) &&
                        ((e.Status == EscrowStatus.Pending &&
                          e.UnlockAt.HasValue &&
                          e.UnlockAt.Value > now) ||
                         e.Status == EscrowStatus.Locked ||
                         e.Status == EscrowStatus.Releasing ||
                         e.Status == EscrowStatus.Disputed ||
                         e.Status == EscrowStatus.TransferNeedsReview))
            .Select(e => e.ListingId)
            .ToListAsync(ct);

        var protectedSet = new HashSet<Guid>(viaLinks);
        protectedSet.UnionWith(viaDirect);
        return protectedSet;
    }

    public static async Task<HashSet<Guid>> GetOtherBuyerHeldListingIdsAsync(
        ITicketShieldDbContext db,
        IReadOnlyCollection<Guid> listingIds,
        Guid buyerId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (listingIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        var viaLinks = await db.EscrowTransactionListings
            .Where(etl => listingIds.Contains(etl.ListingId) &&
                          ((etl.Escrow.Status == EscrowStatus.Pending &&
                            etl.Escrow.UnlockAt.HasValue &&
                            etl.Escrow.UnlockAt.Value > now &&
                            etl.Escrow.BuyerId != buyerId) ||
                           etl.Escrow.Status == EscrowStatus.Locked ||
                           etl.Escrow.Status == EscrowStatus.Releasing ||
                           etl.Escrow.Status == EscrowStatus.Disputed ||
                           etl.Escrow.Status == EscrowStatus.TransferNeedsReview))
            .Select(etl => etl.ListingId)
            .ToListAsync(ct);

        var viaDirect = await db.EscrowTransactions
            .Where(e => listingIds.Contains(e.ListingId) &&
                        ((e.Status == EscrowStatus.Pending &&
                          e.UnlockAt.HasValue &&
                          e.UnlockAt.Value > now &&
                          e.BuyerId != buyerId) ||
                         e.Status == EscrowStatus.Locked ||
                         e.Status == EscrowStatus.Releasing ||
                         e.Status == EscrowStatus.Disputed ||
                         e.Status == EscrowStatus.TransferNeedsReview))
            .Select(e => e.ListingId)
            .ToListAsync(ct);

        var heldSet = new HashSet<Guid>(viaLinks);
        heldSet.UnionWith(viaDirect);
        return heldSet;
    }
}
