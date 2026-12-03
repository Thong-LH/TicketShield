using System.Linq.Expressions;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Common.Helpers;

/// <summary>
/// The columns of one order that decide where its money is. Loaded with <see cref="OrderMoney.Columns"/>,
/// so the Admin Dashboard and the Admin Transactions page read exactly the same values.
/// </summary>
public sealed class OrderMoneyRow
{
    public EscrowStatus Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public decimal TotalBuyerPaid { get; init; }
    public PayoutStatus? PayoutStatus { get; init; }
    public decimal? PayoutAmount { get; init; }
    public DisputeResolution? DisputeResolution { get; init; }
    public decimal? DisputeRefundAmount { get; init; }
}

/// <summary>
/// Where the money of one order is. <c>In = PaidOut + Refunded + Held + Revenue</c>, and an order is never
/// both held and closed: an open order has only <see cref="Held"/>, a closed one only <see cref="Revenue"/>.
/// </summary>
public readonly record struct OrderMoneySplit(decimal In, decimal PaidOut, decimal Refunded, decimal Held, decimal Revenue)
{
    /// <summary>In − paid out − refunded: still held while the order is open, platform revenue once it is closed.</summary>
    public decimal Rest => Held + Revenue;
}

/// <summary>Sums of <see cref="OrderMoneySplit"/> over a set of orders.</summary>
public sealed record OrderMoneyTotals(
    decimal Inflow,
    decimal PaidOut,
    decimal Refunded,
    decimal Held,
    decimal NetRevenue,
    decimal Gmv,
    int OpenCount);

/// <summary>
/// The one place the admin pages compute money, order by order, from the money that actually moved
/// (cash-flow review 2/12, section 4.2):
/// <list type="bullet">
/// <item>in = what the buyer paid, for every order whose money arrived (open or closed below);</item>
/// <item>paid out = the payout amount when that payout is Success, otherwise 0;</item>
/// <item>refunded = for a Refunded order, the refund amount of the approved dispute, or what the buyer paid
/// when no dispute was approved; 0 for every other status;</item>
/// <item>rest = in − paid out − refunded: held while the order is open, platform revenue once it is closed.</item>
/// </list>
/// The figures are sums of these numbers over the same orders, so
/// Inflow = Held + Paid out + Refunded + Net revenue always holds, whatever the filters.
/// Pending, Expired and Cancelled orders never received money and count nowhere.
/// </summary>
public static class OrderMoney
{
    /// <summary>
    /// Projection of the columns <see cref="Split(OrderMoneyRow)"/> needs. Navigations are checked for null
    /// so the same expression also runs in memory on a loaded order.
    /// </summary>
    public static readonly Expression<Func<EscrowTransaction, OrderMoneyRow>> Columns = e => new OrderMoneyRow
    {
        Status = e.Status,
        CreatedAt = e.CreatedAt,
        TotalBuyerPaid = e.TotalBuyerPaid,
        PayoutStatus = e.PayoutTransaction != null ? (PayoutStatus?)e.PayoutTransaction.Status : null,
        PayoutAmount = e.PayoutTransaction != null ? (decimal?)e.PayoutTransaction.Amount : null,
        DisputeResolution = e.Dispute != null ? e.Dispute.Resolution : null,
        DisputeRefundAmount = e.Dispute != null ? (decimal?)e.Dispute.RefundAmount : null
    };

    private static readonly Func<EscrowTransaction, OrderMoneyRow> ColumnsOf = Columns.Compile();

    /// <summary>The buyer's money is on the platform and the order is not settled yet.</summary>
    public static bool IsOpen(EscrowStatus status) =>
        status is EscrowStatus.Locked or EscrowStatus.Releasing or EscrowStatus.Disputed
            or EscrowStatus.RefundQueued or EscrowStatus.TransferNeedsReview;

    /// <summary>The order is settled: the seller was paid (Released) or the buyer refunded (Refunded).</summary>
    public static bool IsClosed(EscrowStatus status) =>
        status is EscrowStatus.Released or EscrowStatus.Refunded;

    public static OrderMoneySplit Split(OrderMoneyRow row)
    {
        var open = IsOpen(row.Status);
        if (!open && !IsClosed(row.Status))
        {
            return default;
        }

        var paidOut = row.PayoutStatus == PayoutStatus.Success ? row.PayoutAmount ?? 0m : 0m;
        var refunded = row.Status != EscrowStatus.Refunded
            ? 0m
            : row.DisputeResolution == DisputeResolution.RefundBuyer && row.DisputeRefundAmount.HasValue
                ? row.DisputeRefundAmount.Value
                : row.TotalBuyerPaid;
        var rest = row.TotalBuyerPaid - paidOut - refunded;

        return open
            ? new OrderMoneySplit(row.TotalBuyerPaid, paidOut, refunded, Held: rest, Revenue: 0m)
            : new OrderMoneySplit(row.TotalBuyerPaid, paidOut, refunded, Held: 0m, Revenue: rest);
    }

    /// <summary>Split of an order loaded with its payout and dispute.</summary>
    public static OrderMoneySplit Split(EscrowTransaction escrow) => Split(ColumnsOf(escrow));

    public static OrderMoneyTotals Sum(IEnumerable<OrderMoneyRow> rows)
    {
        decimal inflow = 0m, paidOut = 0m, refunded = 0m, held = 0m, netRevenue = 0m, gmv = 0m;
        var openCount = 0;
        foreach (var row in rows)
        {
            var money = Split(row);
            inflow += money.In;
            paidOut += money.PaidOut;
            refunded += money.Refunded;
            held += money.Held;
            netRevenue += money.Revenue;
            if (row.Status == EscrowStatus.Released)
            {
                gmv += money.In;
            }
            if (IsOpen(row.Status))
            {
                openCount++;
            }
        }

        return new OrderMoneyTotals(inflow, paidOut, refunded, held, netRevenue, gmv, openCount);
    }
}
