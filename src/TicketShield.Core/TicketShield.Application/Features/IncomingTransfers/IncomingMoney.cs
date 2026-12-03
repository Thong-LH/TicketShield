using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.IncomingTransfers;

/// <summary>
/// BR-E07 "Unmatched money": money the platform received that does not belong to an order. It is apart from
/// the per-order split (OrderMoney), whose Inflow only counts order amounts.
/// = transfers waiting for a match or for SePay's confirmation + amounts queued to go back to senders.
/// Not filtered by date: it is what is on hand right now.
/// </summary>
public static class IncomingMoney
{
    public static async Task<IncomingMoneyTotals> TotalsAsync(ITicketShieldDbContext db, CancellationToken cancellationToken = default)
    {
        var waiting = await db.IncomingTransfers.AsNoTracking()
            .Where(t => (t.MatchStatus == IncomingTransferStatus.Unmatched || t.MatchStatus == IncomingTransferStatus.PendingVerification) &&
                        t.RefundStatus == IncomingRefundStatus.None)
            .SumAsync(t => (decimal?)t.Amount, cancellationToken) ?? 0m;
        var returning = await db.IncomingTransfers.AsNoTracking()
            .Where(t => t.RefundStatus == IncomingRefundStatus.Queued)
            .SumAsync(t => (decimal?)t.RefundAmount, cancellationToken) ?? 0m;
        return new IncomingMoneyTotals(waiting, returning);
    }
}

public sealed record IncomingMoneyTotals(decimal WaitingForMatch, decimal ReturnPending)
{
    public decimal Unmatched => WaitingForMatch + ReturnPending;
}
