namespace TicketShield.Application.Features.Admin.Analytics.Models;

/// <summary>
/// Thống kê tổng doanh thu thực tế và dòng tiền phí dịch vụ của sàn
/// Đáp ứng yêu cầu SCRUM-333 / SCRUM-338 (BE-11.1.5)
/// The money cards come from <c>OrderMoney</c>: each order in range is split into paid out, refunded and
/// the rest, which is held while the order is open and platform revenue once it is closed. So
/// Inflow = Held in escrow + Payout + Refunded + Net revenue, the same numbers as the Admin Transactions page.
/// </summary>
public class PlatformRevenueStatsDto
{
    /// <summary>
    /// Net revenue: what the platform kept from the closed orders (Released and Refunded), i.e. what the buyer
    /// paid minus the Success payout minus the refund. A Released order with its payout done adds its buyer fee
    /// plus seller fee; a fully refunded order adds 0.
    /// </summary>
    public decimal TotalNetRevenue { get; set; }

    /// <summary>
    /// Doanh thu từ phí dịch vụ người mua (Buyer Fee) của các đơn Released.
    /// </summary>
    public decimal TotalBuyerFees { get; set; }

    /// <summary>
    /// Doanh thu từ phí dịch vụ người bán (Seller Fee) của các đơn Released.
    /// </summary>
    public decimal TotalSellerFees { get; set; }

    /// <summary>
    /// Tổng giá trị giao dịch thành công toàn sàn (Gross Merchandise Value - GMV): what buyers paid on the
    /// Released orders, buyer fee included.
    /// </summary>
    public decimal TotalGmv { get; set; }

    /// <summary>
    /// Doanh thu phí tiềm năng đang bị tạm khóa trong Escrow chờ giải ngân (Status == Locked).
    /// </summary>
    public decimal PendingFeesInEscrow { get; set; }

    /// <summary>
    /// Refunded: money given back to buyers on Refunded orders. The refund amount of the approved dispute
    /// when there is one (a partial refund for one ticket of a combo), otherwise what the buyer paid.
    /// </summary>
    public decimal TotalRefundedAmount { get; set; }

    /// <summary>
    /// Inflow (SCRUM-392): total paid by buyers on the orders whose money reached the platform
    /// (every status except Pending, Expired and Cancelled).
    /// </summary>
    public decimal TotalInflow { get; set; }

    /// <summary>
    /// Payout (SCRUM-392): total amount of the seller payouts whose status is Success.
    /// </summary>
    public decimal TotalPayout { get; set; }

    /// <summary>
    /// Held in escrow (SCRUM-393): what is still on the platform for the open orders (Locked, Releasing,
    /// Disputed, RefundQueued, TransferNeedsReview), i.e. what the buyer paid minus any payout already done.
    /// </summary>
    public decimal TotalHeldInEscrow { get; set; }

    /// <summary>
    /// Unmatched money (BR-E07): money received that belongs to no order: transfers waiting for an admin match
    /// or for SePay's confirmation, plus amounts queued to go back to senders. Kept apart from the order cards
    /// above (Inflow counts order amounts only) and not filtered by date: it is what is on hand now.
    /// </summary>
    public decimal TotalUnmatchedMoney { get; set; }

    /// <summary>
    /// Money of the development "simulate payment" button (bank reference SIM_...): included in the cards
    /// above, shown here so it can be told apart. Always 0 on the VPS, where the button is off.
    /// </summary>
    public decimal TotalSimulatedInflow { get; set; }
}
