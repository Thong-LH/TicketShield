using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Common.Helpers;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.ResaleListings.Queries.GetSellerListings;

public class GetSellerListingsQueryHandler : IRequestHandler<GetSellerListingsQuery, ApiResponse<List<SellerListingDto>>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ICurrentUserService? _currentUserService;

    public GetSellerListingsQueryHandler(ITicketShieldDbContext dbContext, ICurrentUserService? currentUserService = null)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
    }

    public async Task<ApiResponse<List<SellerListingDto>>> Handle(GetSellerListingsQuery request, CancellationToken cancellationToken)
    {
        // 1. Resolve SellerId from current authenticated user — no anonymous fallback
        var sellerId = _currentUserService?.UserId ?? Guid.Empty;
        if (sellerId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to view your ticket listings.");
        }

        // 2. Query seller's resale listings with Event and Tier navigation
        var query = _dbContext.ResaleListings
            .AsNoTracking()
            .Include(l => l.Event)
            .Include(l => l.Tier)
            .Include(l => l.Seller)
            .Include(l => l.EscrowTransactions)
                .ThenInclude(e => e.PayoutTransaction)
            .Include(l => l.EscrowTransactions)
                .ThenInclude(e => e.Dispute)
            .Include(l => l.EscrowListings)
                .ThenInclude(el => el.Escrow)
                    .ThenInclude(e => e.PayoutTransaction)
            .Include(l => l.EscrowListings)
                .ThenInclude(el => el.Escrow)
                    .ThenInclude(e => e.Dispute)
            .Where(l => l.SellerId == sellerId);

        if (request.Status.HasValue)
        {
            query = query.Where(l => l.ListingStatus == request.Status.Value);
        }

        var listings = await query
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(cancellationToken);

        // Đảm bảo lấy được Escrow của tất cả các vé trong combo/bundle dù qua EscrowTransactionListings hay BundleId
        var listingIds = listings.Select(l => l.Id).ToList();
        var extraEscrowListings = await _dbContext.EscrowTransactionListings
            .AsNoTracking()
            .Include(etl => etl.Escrow)
                .ThenInclude(e => e.PayoutTransaction)
            .Include(etl => etl.Escrow)
                .ThenInclude(e => e.Dispute)
            .Where(etl => listingIds.Contains(etl.ListingId))
            .ToListAsync(cancellationToken);

        var escrowsByListingId = extraEscrowListings
            .Where(etl => etl.Escrow != null)
            .GroupBy(etl => etl.ListingId)
            .ToDictionary(g => g.Key, g => g.Select(etl => etl.Escrow).ToList());

        // Orders from before the link table have no link rows; for those a sold combo ticket still finds its
        // order through the bundle. Never for a ticket still on sale: it has no money (C4).
        var bundleIds = listings
            .Where(l => l.BundleId.HasValue && l.ListingStatus == ListingStatus.Sold)
            .Select(l => l.BundleId!.Value).Distinct().ToList();
        var legacyBundleEscrows = new Dictionary<Guid, EscrowTransaction>();
        if (bundleIds.Count > 0)
        {
            var linkedEscrowIds = extraEscrowListings.Select(etl => etl.EscrowId).ToHashSet();
            var bundleEscrows = await _dbContext.EscrowTransactions
                .AsNoTracking()
                .Include(e => e.PayoutTransaction)
                .Include(e => e.Dispute)
                .Where(e => e.BundleId.HasValue && bundleIds.Contains(e.BundleId.Value))
                .ToListAsync(cancellationToken);

            legacyBundleEscrows = bundleEscrows
                .Where(e => e.BundleId.HasValue && !linkedEscrowIds.Contains(e.Id) && MoneyArrived(e))
                .GroupBy(e => e.BundleId!.Value)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.CreatedAt).First());
        }

        // 3. Map entities to DTOs
        var dtos = listings.Select(l =>
        {
            // Only orders that really contain this ticket: its own orders and the orders linked to it.
            var orders = l.EscrowTransactions
                .Concat(escrowsByListingId.TryGetValue(l.Id, out var linked) ? linked : [])
                .DistinctBy(e => e.Id)
                .ToList();
            if (orders.Count == 0 && l.ListingStatus == ListingStatus.Sold && l.BundleId.HasValue &&
                legacyBundleEscrows.TryGetValue(l.BundleId.Value, out var legacy))
            {
                orders.Add(legacy);
            }

            // The order the money belongs to is the latest one the buyer paid. Without one, the latest hold
            // only gives the status (e.g. awaiting payment) and no amount.
            var paidEscrow = orders.Where(MoneyArrived).OrderByDescending(e => e.CreatedAt).FirstOrDefault();
            var latestEscrow = paidEscrow ?? orders.OrderByDescending(e => e.CreatedAt).FirstOrDefault();

            // Xử lý chia tỷ lệ tài chính cho từng vé trong trường hợp mua gói Combo nhiều vé
            decimal? netSellerPayout = null;
            decimal? sellerFee = null;
            decimal? buyerFee = null;
            decimal? totalBuyerPaid = null;
            decimal? payoutAmount = null;
            decimal buyerRefundAmount = 0m;
            decimal sellerRefundAmount = 0m;

            if (paidEscrow != null)
            {
                var ratio = paidEscrow.OriginalTicketPrice > 0 && paidEscrow.OriginalTicketPrice != l.ResalePrice
                    ? l.ResalePrice / paidEscrow.OriginalTicketPrice
                    : 1m;
                decimal Share(decimal amount) => ratio == 1m ? amount : Math.Round(amount * ratio, MidpointRounding.AwayFromZero);
                netSellerPayout = Share(paidEscrow.NetSellerPayout);
                sellerFee = Share(paidEscrow.SellerFee);
                buyerFee = Share(paidEscrow.BuyerFee);
                totalBuyerPaid = Share(paidEscrow.TotalBuyerPaid);
                var refunded = OrderMoney.Split(paidEscrow).Refunded;
                buyerRefundAmount = Share(refunded);
                if (refunded > 0)
                {
                    // A partial dispute preserves the remainder in its payout record. Use that exact
                    // allocation when available; otherwise remove fees proportionally from the refund.
                    var netRefund = paidEscrow.Dispute?.Resolution == DisputeResolution.RefundBuyer
                        && paidEscrow.PayoutTransaction != null
                        ? paidEscrow.NetSellerPayout - paidEscrow.PayoutTransaction.Amount
                        : paidEscrow.TotalBuyerPaid > 0
                            ? Math.Round(paidEscrow.NetSellerPayout * Math.Clamp(refunded / paidEscrow.TotalBuyerPaid, 0m, 1m),
                                0, MidpointRounding.AwayFromZero)
                            : 0m;
                    sellerRefundAmount = Share(Math.Clamp(netRefund, 0m, Math.Max(0m, paidEscrow.NetSellerPayout)));
                }
                // What the bank really sent (a dispute can lower it), this ticket's share of it.
                payoutAmount = paidEscrow.PayoutTransaction?.Status == PayoutStatus.Success
                    ? Share(paidEscrow.PayoutTransaction.Amount)
                    : null;
            }
            var payoutFailed = latestEscrow?.PayoutTransaction?.Status == PayoutStatus.Failed;

            return new SellerListingDto
            {
                ListingId = l.Id,
                EventId = l.EventId,
                EventName = l.Event?.Name ?? string.Empty,
                EventVenue = l.Event?.Venue ?? string.Empty,
                EventStartAt = l.Event?.EventStartAt ?? default,
                TierId = l.TierId,
                TierName = l.Tier?.TierName ?? string.Empty,
                SeatZone = l.SeatZone,
                OriginalTicketCode = l.OriginalTicketCode,
                OriginalPrice = l.OriginalPrice,
                ResalePrice = l.ResalePrice,
                DiscountAmount = l.DiscountAmount,
                DiscountPercentage = l.DiscountPercentage,
                IsPrivate = l.IsPrivate,
                PrivateAccessToken = l.PrivateAccessToken,
                ShareUrl = l.IsPrivate && !string.IsNullOrEmpty(l.PrivateAccessToken)
                    ? $"/p/{l.PrivateAccessToken}"
                    : null,
                VerificationStatus = l.VerificationStatus.ToString(),
                ListingStatus = l.ListingStatus.ToString(),
                EscrowStatus = latestEscrow?.Status.ToString(),
                NetSellerPayout = netSellerPayout,
                SellerFee = sellerFee,
                BuyerFee = buyerFee,
                TotalBuyerPaid = totalBuyerPaid,
                BuyerRefundAmount = buyerRefundAmount,
                SellerRefundAmount = sellerRefundAmount,
                UnlockAt = latestEscrow?.UnlockAt,
                // The real flag: a Locked order whose payout failed is not counting down any more (C4).
                InSettlementBuffer = latestEscrow != null && latestEscrow.Status == EscrowStatus.Locked &&
                    latestEscrow.InSettlementBuffer && !payoutFailed,
                PayoutAmount = payoutAmount,
                PayoutRetrying = payoutFailed,
                PayoutErrorMessage = payoutFailed ? latestEscrow!.PayoutTransaction!.LastErrorMessage : null,
                PayoutStatus = latestEscrow?.PayoutTransaction?.Status.ToString(),
                PayoutProcessedAt = latestEscrow?.PayoutTransaction?.ProcessedAt,
                PayoutCode = latestEscrow?.PayoutTransaction?.PayoutCode,
                PayoutAccountName = latestEscrow?.PayoutTransaction?.RecipientAccountName ?? l.Seller?.PayoutAccountName,
                PayoutBankCode = latestEscrow?.PayoutTransaction?.RecipientBankCode ?? l.Seller?.PayoutBankCode,
                PayoutAccountNumber = latestEscrow?.PayoutTransaction?.RecipientAccountNumber ?? l.Seller?.PayoutAccountNumber,
                BankTransactionReference = latestEscrow?.BankTransactionReference,
                DisputeId = latestEscrow?.Dispute?.Id,
                PayoutBankInfo = latestEscrow?.PayoutTransaction != null
                    ? $"{latestEscrow.PayoutTransaction.RecipientBankCode} - {latestEscrow.PayoutTransaction.RecipientAccountNumber}"
                    : (!string.IsNullOrEmpty(l.Seller?.PayoutBankCode) && !string.IsNullOrEmpty(l.Seller?.PayoutAccountNumber)
                        ? $"{l.Seller.PayoutBankCode} - {l.Seller.PayoutAccountNumber}"
                        : null),
                CreatedAt = l.CreatedAt,
                BundleId = l.BundleId,
                IsBundleAllOrNothing = l.IsBundleAllOrNothing,
                BundleTotalTickets = l.BundleTotalTickets >= 2 ? l.BundleTotalTickets : null
            };
        }).ToList();

        return ApiResponse<List<SellerListingDto>>.SuccessResponse(dtos, "Seller ticket listings retrieved successfully.");
    }

    private static bool MoneyArrived(EscrowTransaction escrow) =>
        OrderMoney.IsOpen(escrow.Status) || OrderMoney.IsClosed(escrow.Status);
}
