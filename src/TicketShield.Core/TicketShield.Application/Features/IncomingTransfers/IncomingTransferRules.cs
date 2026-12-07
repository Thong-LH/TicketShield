using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.IncomingTransfers;

/// <summary>BR-E07 timing.</summary>
public static class IncomingTransferRules
{
    /// <summary>An unmatched transfer waits this long for an admin to match it, then goes back to the sender.</summary>
    public static readonly TimeSpan UnmatchedReturnAfter = TimeSpan.FromHours(72);

    /// <summary>An admin can match a transfer that is still unmatched, not on its way back, and within 72 hours.</summary>
    public static bool CanMatch(IncomingTransfer transfer, DateTimeOffset now) =>
        transfer.MatchStatus == IncomingTransferStatus.Unmatched &&
        transfer.RefundStatus == IncomingRefundStatus.None &&
        transfer.CreatedAt + UnmatchedReturnAfter > now;
}
