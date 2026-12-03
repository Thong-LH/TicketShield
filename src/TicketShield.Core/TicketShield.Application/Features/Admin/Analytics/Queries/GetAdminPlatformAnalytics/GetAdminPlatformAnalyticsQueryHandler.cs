using System.Globalization;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.Analytics.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Admin.Analytics.Queries.GetAdminPlatformAnalytics;

/// <summary>
/// Handler xử lý thống kê tổng doanh thu thực tế, người dùng (Buyer vs Seller), kho vé và giao dịch theo sự kiện
/// Đáp ứng yêu cầu SCRUM-333 / SCRUM-338 (BE-11.1.5)
/// </summary>
public class GetAdminPlatformAnalyticsQueryHandler : IRequestHandler<GetAdminPlatformAnalyticsQuery, ApiResponse<AdminPlatformAnalyticsResponseDto>>
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

    private readonly ITicketShieldDbContext _dbContext;

    public GetAdminPlatformAnalyticsQueryHandler(ITicketShieldDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<ApiResponse<AdminPlatformAnalyticsResponseDto>> Handle(GetAdminPlatformAnalyticsQuery request, CancellationToken cancellationToken)
    {
        // 1. Thống kê Doanh thu thực tế của sàn (Platform Revenue Stats)
        var escrowQuery = _dbContext.EscrowTransactions.AsNoTracking();
        if (request.FromDate.HasValue)
        {
            escrowQuery = escrowQuery.Where(e => e.CreatedAt >= request.FromDate.Value);
        }
        if (request.ToDate.HasValue)
        {
            escrowQuery = escrowQuery.Where(e => e.CreatedAt <= request.ToDate.Value);
        }

        // Fee breakdown of the Released orders, and the fees still waiting in Locked orders.
        var releasedEscrows = escrowQuery.Where(e => e.Status == EscrowStatus.Released);
        var totalBuyerFees = await releasedEscrows.SumAsync(e => (decimal?)e.BuyerFee, cancellationToken) ?? 0m;
        var totalSellerFees = await releasedEscrows.SumAsync(e => (decimal?)e.SellerFee, cancellationToken) ?? 0m;

        var lockedEscrows = escrowQuery.Where(e => e.Status == EscrowStatus.Locked);
        var pendingFeesInEscrow = (await lockedEscrows.SumAsync(e => (decimal?)(e.BuyerFee + e.SellerFee), cancellationToken)) ?? 0m;

        // Money cards (SCRUM-392 / SCRUM-393): the money of every order in range, split order by order the same
        // way as on the Admin Transactions page, so Inflow = Held in escrow + Payout + Refunded + Net revenue.
        var moneyRows = await escrowQuery.Select(OrderMoney.Columns).ToListAsync(cancellationToken);
        var money = OrderMoney.Sum(moneyRows);

        var revenueStats = new PlatformRevenueStatsDto
        {
            TotalNetRevenue = money.NetRevenue,
            TotalBuyerFees = totalBuyerFees,
            TotalSellerFees = totalSellerFees,
            TotalGmv = money.Gmv,
            PendingFeesInEscrow = pendingFeesInEscrow,
            TotalRefundedAmount = money.Refunded,
            TotalInflow = money.Inflow,
            TotalPayout = money.PaidOut,
            TotalHeldInEscrow = money.Held,
            TotalUnmatchedMoney = (await TicketShield.Application.Features.IncomingTransfers.IncomingMoney.TotalsAsync(_dbContext, cancellationToken)).Unmatched,
            TotalSimulatedInflow = await escrowQuery
                .Where(e => e.BankTransactionReference != null && e.BankTransactionReference.StartsWith("SIM_") &&
                            e.Status != EscrowStatus.Pending && e.Status != EscrowStatus.Expired && e.Status != EscrowStatus.Cancelled)
                .SumAsync(e => (decimal?)e.TotalBuyerPaid, cancellationToken) ?? 0m
        };

        // Revenue per day for the trend chart (SCRUM-391 / SCRUM-393): the same per-order numbers of the closed
        // orders, grouped by their creation day in Vietnam time, so the days add up to Net revenue.
        var dailyRevenue = moneyRows
            .Where(row => OrderMoney.IsClosed(row.Status))
            .GroupBy(row => row.CreatedAt.ToOffset(VietnamOffset).Date)
            .OrderBy(g => g.Key)
            .Select(g => new DailyRevenueDto
            {
                Date = g.Key.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                NetRevenue = g.Sum(row => OrderMoney.Split(row).Revenue),
                Gmv = g.Where(row => row.Status == EscrowStatus.Released).Sum(row => row.TotalBuyerPaid)
            })
            .ToList();

        // 2. Thống kê Người dùng (User Analytics: Buyer vs Seller)
        var totalUsers = await _dbContext.ShadowUsers.CountAsync(cancellationToken);
        var activeUsers = await _dbContext.ShadowUsers.CountAsync(u => u.IsActive, cancellationToken);

        // Buyers = people whose money arrived; an unpaid hold is not a purchase.
        var buyerIds = await escrowQuery
            .Where(EscrowMoneyBuckets.IsInflow)
            .Select(e => e.BuyerId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var listingQuery = _dbContext.ResaleListings.AsNoTracking();
        if (request.FromDate.HasValue)
        {
            listingQuery = listingQuery.Where(l => l.CreatedAt >= request.FromDate.Value);
        }
        if (request.ToDate.HasValue)
        {
            listingQuery = listingQuery.Where(l => l.CreatedAt <= request.ToDate.Value);
        }

        var sellerIds = await listingQuery
            .Select(l => l.SellerId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var buyerSet = new HashSet<Guid>(buyerIds);
        var dualRoleUsers = sellerIds.Count(s => buyerSet.Contains(s));

        var userStats = new UserAnalyticsDto
        {
            TotalUsers = totalUsers,
            TotalBuyers = buyerIds.Count,
            TotalSellers = sellerIds.Count,
            DualRoleUsers = dualRoleUsers,
            ActiveUsers = activeUsers
        };

        // 3. Thống kê Kho vé Admin (Ticket Inventory Analytics)
        var totalTicketsInInventory = await _dbContext.Tickets.CountAsync(cancellationToken);
        var validTickets = await _dbContext.Tickets.CountAsync(t => t.Status == TicketStatus.Valid, cancellationToken);
        var lockedForResaleTickets = await _dbContext.Tickets.CountAsync(t => t.Status == TicketStatus.LockedForResale, cancellationToken);
        var transferredTickets = await _dbContext.Tickets.CountAsync(t => t.Status == TicketStatus.Transferred, cancellationToken);
        var usedTickets = await _dbContext.Tickets.CountAsync(t => t.Status == TicketStatus.Used, cancellationToken);
        var cancelledTickets = await _dbContext.Tickets.CountAsync(t => t.Status == TicketStatus.Cancelled, cancellationToken);

        var inventoryStats = new TicketInventoryAnalyticsDto
        {
            TotalTicketsInInventory = totalTicketsInInventory,
            ValidTickets = validTickets,
            LockedForResaleTickets = lockedForResaleTickets,
            TransferredTickets = transferredTickets,
            UsedTickets = usedTickets,
            CancelledTickets = cancelledTickets
        };

        // 4. Thống kê Số lượng vé giao dịch theo từng sự kiện (Event Transaction Analytics)
        var events = await _dbContext.Events
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var listingsByEvent = (await listingQuery.ToListAsync(cancellationToken))
            .GroupBy(l => l.EventId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // Money and sold tickets per event come from the same orders, with the same order-date filter, as the
        // money cards, so the revenue column adds up to Net revenue and the volume column to GMV.
        var ordersByEvent = (await escrowQuery
                .Where(EscrowMoneyBuckets.IsInflow)
                .Include(e => e.PayoutTransaction)
                .Include(e => e.Dispute)
                .Include(e => e.EscrowListings)
                .Include(e => e.Listing)
                .ToListAsync(cancellationToken))
            .GroupBy(o => o.Listing.EventId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var eventAnalyticsList = new List<EventTransactionAnalyticsDto>();
        foreach (var ev in events)
        {
            listingsByEvent.TryGetValue(ev.Id, out var listings);
            listings ??= new List<ResaleListing>();

            ordersByEvent.TryGetValue(ev.Id, out var orders);
            orders ??= new List<EscrowTransaction>();

            var totalEventListings = listings.Count;
            var totalAvailable = listings.Count(l => l.ListingStatus == ListingStatus.Verified);
            var totalSold = orders.Where(o => SoldStatuses.Contains(o.Status)).Sum(TicketCount);
            var gmv = orders.Where(o => o.Status == EscrowStatus.Released).Sum(o => OrderMoney.Split(o).In);
            var revenue = orders.Sum(o => OrderMoney.Split(o).Revenue);

            eventAnalyticsList.Add(new EventTransactionAnalyticsDto
            {
                EventId = ev.Id,
                EventName = ev.Name,
                Venue = ev.Venue,
                EventStartAt = ev.EventStartAt,
                TotalListings = totalEventListings,
                TotalTicketsSold = totalSold,
                TotalTicketsAvailable = totalAvailable,
                TotalTransactionVolume = gmv,
                TotalPlatformRevenue = revenue
            });
        }

        // Sắp xếp sự kiện theo doanh thu sàn cao nhất lên đầu, tiếp đến là số lượng vé đăng bán
        eventAnalyticsList = eventAnalyticsList
            .OrderByDescending(e => e.TotalPlatformRevenue)
            .ThenByDescending(e => e.TotalListings)
            .ToList();

        var response = new AdminPlatformAnalyticsResponseDto
        {
            Revenue = revenueStats,
            Users = userStats,
            Inventory = inventoryStats,
            EventTransactions = eventAnalyticsList,
            DailyRevenue = dailyRevenue
        };

        return ApiResponse<AdminPlatformAnalyticsResponseDto>.SuccessResponse(response, "Platform revenue and ticket inventory analytics retrieved successfully.");
    }

    /// <summary>Paid orders whose tickets stay with the buyer (a refund, queued or done, takes them back).</summary>
    private static readonly EscrowStatus[] SoldStatuses =
        [EscrowStatus.Locked, EscrowStatus.Releasing, EscrowStatus.Disputed, EscrowStatus.Released];

    /// <summary>
    /// Tickets in one order: its link rows (a combo has one per ticket, and a ticket split into a child order
    /// moves its link there). An older order without links counts its ticket codes, at least one.
    /// </summary>
    private static int TicketCount(EscrowTransaction order) => order.EscrowListings.Count > 0
        ? order.EscrowListings.Count
        : Math.Max(1, Disputes.ComboOrderSplitter.SplitCodes(order.NewTicketCode).Count);
}

