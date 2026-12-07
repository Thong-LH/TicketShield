using System.Text.RegularExpressions;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Features.Orders.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Orders.Queries.GetBuyerOrderHistory;

/// <summary>
/// The buyer's purchase-history cards, from the same per-order money split the admin pages use
/// (<see cref="OrderMoney"/>), so the buyer's figures and the platform's always agree.
/// </summary>
public static class BuyerOrderSummaryCalculator
{
    /// <param name="orders">All the buyer's orders, loaded with their dispute and payout.</param>
    public static BuyerOrderSummaryDto Compute(IEnumerable<EscrowTransaction> orders)
    {
        var entries = orders.ToList();
        var paid = entries.Where(e => OrderMoney.IsOpen(e.Status) || OrderMoney.IsClosed(e.Status)).ToList();

        return new BuyerOrderSummaryDto
        {
            TotalOrderEntries = entries.Count,
            DisputeOrdersCount = entries.Count(e => e.Dispute != null),
            TotalOrders = paid.Select(OrderKey).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            TotalSpent = paid.Sum(e => OrderMoney.Split(e).In),
            TotalRefunded = paid.Sum(e => OrderMoney.Split(e).Refunded),
            TotalRefundPending = paid.Where(e => e.Status == EscrowStatus.RefundQueued).Sum(RefundAmount),
            InEscrowOrdersCount = paid.Where(e => OrderMoney.IsOpen(e.Status))
                .Select(OrderKey).Distinct(StringComparer.OrdinalIgnoreCase).Count()
        };
    }

    /// <summary>
    /// One key per purchase. A combo ticket reported on its own becomes a child order whose payment reference is
    /// the parent's plus "-n" (ComboOrderSplitter), so both share the part before the dash.
    /// </summary>
    public static string OrderKey(EscrowTransaction escrow)
    {
        var reference = escrow.PaymentReference;
        if (string.IsNullOrWhiteSpace(reference))
        {
            return escrow.Id.ToString("N");
        }

        var child = ChildReference.Match(reference);
        return child.Success ? child.Groups[1].Value : reference;
    }

    private static readonly Regex ChildReference = new(@"^(TS[A-Z0-9]{8})-[0-9]+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static decimal RefundAmount(EscrowTransaction escrow) =>
        escrow.Dispute?.Resolution == DisputeResolution.RefundBuyer
            ? escrow.Dispute.RefundAmount
            : escrow.TotalBuyerPaid;
}
