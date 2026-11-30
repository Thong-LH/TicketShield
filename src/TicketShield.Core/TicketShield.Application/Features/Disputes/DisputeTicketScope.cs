using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Disputes;

public static class DisputeTicketScope
{
    public static string[] IssuedCodes(EscrowTransaction escrow) =>
        (escrow.NewTicketCode ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static async Task<List<ResaleListing>> LoadListingsAsync(
        ITicketShieldDbContext db, EscrowTransaction escrow, CancellationToken cancellationToken)
    {
        var listings = db.ResaleListings.AsNoTracking().Include(listing => listing.Event);
        var selected = db.EscrowTransactionListings
            .Where(link => link.EscrowId == escrow.Id)
            .Select(link => link.ListingId);
        var linked = await listings.Where(listing => selected.Contains(listing.Id)).ToListAsync(cancellationToken);
        if (linked.Count > 0) return linked;

        return await listings.Where(listing => listing.Id == escrow.ListingId ||
                (escrow.BundleId.HasValue && listing.BundleId == escrow.BundleId &&
                 listing.ListingStatus == ListingStatus.Sold))
            .ToListAsync(cancellationToken);
    }

    public static async Task<Dictionary<string, Guid>> LoadPredecessorsAsync(
        ITicketShieldDbContext db, EscrowTransaction escrow, string[] issued, CancellationToken cancellationToken)
    {
        if (issued.Length == 0) return new(StringComparer.Ordinal);

        var tickets = await db.Tickets.AsNoTracking()
            .Where(ticket => ticket.CurrentOwnerId == escrow.BuyerId &&
                ticket.EventId == escrow.Listing.EventId &&
                ticket.PreviousTicketId.HasValue && issued.Contains(ticket.TicketCode))
            .Select(ticket => new { ticket.TicketCode, PreviousId = ticket.PreviousTicketId!.Value })
            .ToListAsync(cancellationToken);

        return tickets.GroupBy(ticket => ticket.TicketCode, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().PreviousId, StringComparer.Ordinal);
    }

    public static ResaleListing? FindListing(
        string issuedCode, string[] issued, IReadOnlyList<ResaleListing> listings,
        IReadOnlyDictionary<string, Guid> predecessors)
    {
        if (predecessors.TryGetValue(issuedCode, out var previousId))
            return listings.SingleOrDefault(listing => listing.TicketId == previousId);

        // Historical purchases without a predecessor used CreatedAt then Id when issuing codes.
        // The fallback is safe only when every listing and issued code is accounted for.
        if (listings.Count != issued.Length || issued.Distinct(StringComparer.Ordinal).Count() != issued.Length)
            return null;

        var position = Array.FindIndex(issued, code =>
            string.Equals(code, issuedCode, StringComparison.OrdinalIgnoreCase));
        if (position < 0) return null;
        var byPosition = listings.OrderBy(listing => listing.CreatedAt).ThenBy(listing => listing.Id).ElementAt(position);
        return predecessors.Any(pair => pair.Value == byPosition.TicketId) ? null : byPosition;
    }

    public static string? ResolveIssuedCode(
        string? requestedCode, Guid? requestedListingId, string[] issued,
        IReadOnlyList<ResaleListing> listings, IReadOnlyDictionary<string, Guid> predecessors)
    {
        var direct = issued.SingleOrDefault(code =>
            string.Equals(code, requestedCode, StringComparison.OrdinalIgnoreCase));
        if (direct != null && requestedListingId == null) return direct;

        var legacyListing = requestedCode == null || direct != null
            ? null
            : listings.SingleOrDefault(listing => string.Equals(
                listing.OriginalTicketCode, requestedCode, StringComparison.OrdinalIgnoreCase));
        if (requestedCode != null && direct == null && legacyListing == null) return null;
        if (requestedListingId.HasValue && legacyListing != null && legacyListing.Id != requestedListingId.Value)
            return null;

        var listingId = requestedListingId ?? legacyListing?.Id;
        return issued.SingleOrDefault(code =>
            (direct == null || string.Equals(code, direct, StringComparison.OrdinalIgnoreCase)) &&
            FindListing(code, issued, listings, predecessors)?.Id == listingId);
    }
}
