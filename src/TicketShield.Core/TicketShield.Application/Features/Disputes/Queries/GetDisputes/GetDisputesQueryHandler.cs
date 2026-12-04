using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Disputes.Queries.GetDisputes;

public class GetDisputesQueryHandler : IRequestHandler<GetDisputesQuery, ApiResponse<DisputesOverviewDto>>
{
    private static readonly JsonSerializerOptions SnapshotJson = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ITicketShieldDbContext _db;
    private readonly ICurrentUserService? _currentUser;

    public GetDisputesQueryHandler(ITicketShieldDbContext db, ICurrentUserService? currentUser = null)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<ApiResponse<DisputesOverviewDto>> Handle(GetDisputesQuery request, CancellationToken cancellationToken)
    {
        if (_currentUser is not { IsAuthenticated: true, UserId: { } userId } || userId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be logged in to view disputes list.");
        }

        if (_currentUser.Role is not ("Admin" or "Cskh" or "Moderator"))
        {
            throw new ForbiddenAccessException("You do not have permission to view disputes list.");
        }

        var baseQuery = _db.Disputes
            .AsNoTracking()
            .Include(d => d.Escrow)
                .ThenInclude(e => e.Listing)
                    .ThenInclude(l => l.Event)
            .Include(d => d.Escrow)
                .ThenInclude(e => e.Listing)
                    .ThenInclude(l => l.Ticket)
            .Include(d => d.Escrow)
                .ThenInclude(e => e.EscrowListings)
                    .ThenInclude(link => link.Listing)
            .Include(d => d.Escrow)
                .ThenInclude(e => e.PayoutTransaction)
            .Include(d => d.Escrow)
                .ThenInclude(e => e.Seller)
            .Include(d => d.Buyer)
            .Include(d => d.Evidences)
            .AsQueryable();

        // Apply search keyword first to both count queries and items query
        if (!string.IsNullOrWhiteSpace(request.SearchKeyword))
        {
            var kw = request.SearchKeyword.Trim().ToLower();
            baseQuery = baseQuery.Where(d =>
                d.DisputeCode.ToLower().Contains(kw) ||
                d.Description.ToLower().Contains(kw) ||
                (d.Escrow.Listing != null && d.Escrow.Listing.Event != null && d.Escrow.Listing.Event.Name.ToLower().Contains(kw)) ||
                (d.Escrow.Listing != null && d.Escrow.Listing.OriginalTicketCode.ToLower().Contains(kw)) ||
                (d.Escrow.NewTicketCode != null && d.Escrow.NewTicketCode.ToLower().Contains(kw)) ||
                d.Buyer.FullName.ToLower().Contains(kw) ||
                d.Escrow.Seller.FullName.ToLower().Contains(kw)
            );
        }

        // Compute counts before status filtering
        var totalCount = await baseQuery.CountAsync(cancellationToken);
        var openCount = await baseQuery.CountAsync(d => d.Status == DisputeStatus.Open, cancellationToken);
        var resolvedCount = await baseQuery.CountAsync(d => d.Status == DisputeStatus.Resolved, cancellationToken);
        var rejectedCount = await baseQuery.CountAsync(d => d.Status == DisputeStatus.Rejected, cancellationToken);

        // Apply status filter for paginated list items
        var itemsQuery = baseQuery;
        if (!string.IsNullOrWhiteSpace(request.Status) && request.Status.ToLower() != "all")
        {
            if (Enum.TryParse<DisputeStatus>(request.Status, true, out var statusEnum))
            {
                itemsQuery = itemsQuery.Where(d => d.Status == statusEnum);
            }
        }

        var list = await itemsQuery
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(cancellationToken);

        var fallbackBundleIds = list
            .Where(d => d.Escrow.EscrowListings.Count == 0 && d.Escrow.BundleId.HasValue)
            .Select(d => d.Escrow.BundleId!.Value)
            .Distinct()
            .ToList();
        var fallbackBundleListings = fallbackBundleIds.Count == 0
            ? new Dictionary<Guid, List<ResaleListing>>()
            : (await _db.ResaleListings
                .AsNoTracking()
                .Where(listing => listing.BundleId.HasValue && fallbackBundleIds.Contains(listing.BundleId.Value) &&
                    listing.ListingStatus == ListingStatus.Sold)
                .ToListAsync(cancellationToken))
                .GroupBy(listing => listing.BundleId!.Value)
                .ToDictionary(group => group.Key, group => group.ToList());

        var items = new List<DisputeListItemDto>(list.Count);
        foreach (var d in list)
        {
            var scans = string.IsNullOrWhiteSpace(d.GateLogSnapshot)
                ? new List<GateScan>()
                : JsonSerializer.Deserialize<List<GateScan>>(d.GateLogSnapshot, SnapshotJson) ?? new List<GateScan>();

            var ticketCodes = DisputeTicketScope.IssuedCodes(d.Escrow);
            var linkedListings = d.Escrow.EscrowListings.Select(link => link.Listing).ToList();
            if (linkedListings.Count == 0 && d.Escrow.BundleId.HasValue &&
                fallbackBundleListings.TryGetValue(d.Escrow.BundleId.Value, out var bundleListings))
            {
                linkedListings = bundleListings;
            }
            if (linkedListings.Count == 0 && d.Escrow.Listing != null)
            {
                linkedListings.Add(d.Escrow.Listing);
            }

            var isPartial = ticketCodes.Length > 1 && !string.IsNullOrWhiteSpace(d.DisputedTicketCode);
            ResaleListing? disputedListing = null;
            if (isPartial && d.Status == DisputeStatus.Open)
            {
                var predecessors = await DisputeTicketScope.LoadPredecessorsAsync(_db, d.Escrow, ticketCodes, cancellationToken);
                var code = DisputeTicketScope.ResolveIssuedCode(d.DisputedTicketCode, null, ticketCodes, linkedListings, predecessors);
                if (code != null && linkedListings.Count == ticketCodes.Length)
                {
                    disputedListing = DisputeTicketScope.FindListing(code, ticketCodes, linkedListings, predecessors);
                }
            }

            var settlement = DisputeSettlementCalculator.Calculate(d.Escrow, isPartial, disputedListing, linkedListings);

            items.Add(new DisputeListItemDto
            {
                DisputeId = d.Id,
                DisputeCode = d.DisputeCode,
                ReasonCode = d.ReasonCode,
                Description = d.Description,
                Status = d.Status.ToString(),
                Resolution = d.Resolution?.ToString(),
                RefundAmount = d.RefundAmount,
                BuyerRefundAmount = d.Status == DisputeStatus.Open
                    ? (ticketCodes.Length == 0 ? null : settlement?.BuyerRefundAmount)
                    : d.RefundAmount,
                SellerPayoutAmount = d.Status == DisputeStatus.Open
                    ? (ticketCodes.Length == 0 ? null : settlement?.SellerPayoutAmount)
                    : d.Escrow.PayoutTransaction?.Amount ?? 0m,
                SellerPayoutStatus = d.Escrow.PayoutTransaction?.Status.ToString(),
                IsPartialRefund = isPartial,
                DisputedTicketCode = d.DisputedTicketCode,
                AdminNotes = d.AdminNotes,
                Recommendation = d.Recommendation,
                OrganizerReviewStatus = d.OrganizerReviewStatus,
                OrganizerForwardedAt = d.OrganizerForwardedAt,
                OrganizerForwardNote = d.OrganizerForwardNote,
                OrganizerRespondedAt = d.OrganizerRespondedAt,
                OrganizerResponseNote = d.OrganizerResponseNote,
                CreatedAt = d.CreatedAt,
                ResolvedAt = d.ResolvedAt,
                ResolvedBySystem = d.ResolvedBySystem,
                EscalatedAt = d.EscalatedAt,
                AutoResolveAt = d.Status == DisputeStatus.Open ? d.CreatedAt + DisputeAutoResolution.DecideAfter : null,
                AutoResolveError = d.Status == DisputeStatus.Open ? d.AutoResolveError : null,
                TransferredAt = d.Escrow.TransferredAt,
                HarvestedAt = d.HarvestedAt,
                EscrowId = d.EscrowId,
                TotalBuyerPaid = d.Escrow.TotalBuyerPaid,
                EventTitle = d.Escrow.Listing?.Event?.Name ?? "Sự kiện",
                TicketCode = d.Escrow.NewTicketCode ?? d.Escrow.Listing?.OriginalTicketCode ?? "N/A",
                BuyerId = d.BuyerId,
                BuyerName = d.Buyer.FullName,
                BuyerEmail = d.Buyer.Email,
                SellerId = d.Escrow.SellerId,
                SellerName = d.Escrow.Seller.FullName,
                SellerEmail = d.Escrow.Seller.Email,
                Evidences = d.Evidences.Select(e => new DisputeEvidenceDto
                {
                    EvidenceId = e.Id,
                    // file_url có thể là secure_url Cloudinary mở được mãi; FE lấy ảnh qua API evidence.
                    FileUrl = string.Empty,
                    CreatedAt = e.CreatedAt
                }).ToList(),
                Scans = scans
            });
        }

        return ApiResponse<DisputesOverviewDto>.SuccessResponse(new DisputesOverviewDto
        {
            Items = items,
            TotalCount = totalCount,
            OpenCount = openCount,
            ResolvedCount = resolvedCount,
            RejectedCount = rejectedCount
        });
    }
}
