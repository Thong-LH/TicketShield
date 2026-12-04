namespace TicketShield.Application.Features.Admin.Transactions.Models;

/// <summary>
/// Summary cards of the Admin Transactions page (SCRUM-333 / SCRUM-334, SCRUM-390 / SCRUM-394).
/// Every number is computed over the rows that match the current filters, across all pages.
/// The money of each order is split by <c>OrderMoney</c>, like on the Admin Dashboard, so
/// Inflow = Held in escrow + Paid out + Refunded + Net revenue.
/// </summary>
public class AdminTransactionsSummaryDto
{
    /// <summary>
    /// Inflow: total paid by buyers on the orders whose money reached the platform
    /// (every status except Pending, Expired and Cancelled).
    /// </summary>
    public decimal TotalInflowAmount { get; set; }

    /// <summary>
    /// Net revenue: what the platform kept from the closed orders (Released and Refunded), i.e. what the buyer
    /// paid minus the Success payout minus the refund. Same number as
    /// <c>PlatformRevenueStatsDto.TotalNetRevenue</c> on the Admin Dashboard.
    /// </summary>
    public decimal TotalNetRevenue { get; set; }

    /// <summary>
    /// Held in escrow: what is still on the platform for the open orders (Locked, Releasing, Disputed,
    /// RefundQueued, TransferNeedsReview), i.e. what the buyer paid minus any payout already done.
    /// Name kept from the all-time version so existing clients do not break.
    /// </summary>
    public decimal TotalEscrowLockedAmount { get; set; }

    /// <summary>
    /// Number of open orders counted in <see cref="TotalEscrowLockedAmount"/>.
    /// </summary>
    public int TotalLockedCount { get; set; }

    /// <summary>
    /// Paid out: total amount of the seller payouts whose status is Success.
    /// </summary>
    public decimal TotalPayoutCompletedAmount { get; set; }

    /// <summary>
    /// Refunded: money given back to buyers on Refunded orders. The refund amount of the approved dispute
    /// when there is one (a partial refund for one ticket of a combo), otherwise what the buyer paid.
    /// </summary>
    public decimal TotalRefundedAmount { get; set; }

    /// <summary>
    /// In dispute: number of escrows whose status is Disputed right now. Resolved disputes are not counted.
    /// </summary>
    public int TotalDisputedCount { get; set; }

    /// <summary>Unmatched money (BR-E07), the same figure as the dashboard card. Not filtered by date.</summary>
    public decimal TotalUnmatchedMoney { get; set; }
}
