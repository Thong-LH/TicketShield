using System.Linq.Expressions;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Common.Helpers;

/// <summary>
/// Where the money of one order is, in the words of the admin Transactions tabs. Every order is in exactly one stage.
/// </summary>
public enum MoneyStage
{
    /// <summary>Pending, Expired, Cancelled: the buyer never paid.</summary>
    NotPaid,
    /// <summary>Locked: the platform holds the money until the payout time.</summary>
    Held,
    /// <summary>Releasing, or Locked with a failed payout that is retried: on its way to the seller.</summary>
    PayingOut,
    /// <summary>Released: the seller has the money.</summary>
    PaidOut,
    /// <summary>RefundQueued or Refunded: going back, or gone back, to the buyer.</summary>
    Refund,
    /// <summary>Disputed: waits for a moderator, or the automatic decision after 72 hours.</summary>
    Dispute,
    /// <summary>TransferNeedsReview: the organizer is asked again whether the ticket moved.</summary>
    Review
}

public static class MoneyStages
{
    public static MoneyStage Of(EscrowStatus status, PayoutStatus? payoutStatus) => status switch
    {
        EscrowStatus.Locked when payoutStatus == PayoutStatus.Failed => MoneyStage.PayingOut,
        EscrowStatus.Locked => MoneyStage.Held,
        EscrowStatus.Releasing => MoneyStage.PayingOut,
        EscrowStatus.Released => MoneyStage.PaidOut,
        EscrowStatus.RefundQueued or EscrowStatus.Refunded => MoneyStage.Refund,
        EscrowStatus.Disputed => MoneyStage.Dispute,
        EscrowStatus.TransferNeedsReview => MoneyStage.Review,
        _ => MoneyStage.NotPaid
    };

    /// <summary>The orders of one stage, as a database filter. Same rule as <see cref="Of"/>.</summary>
    public static Expression<Func<EscrowTransaction, bool>> Filter(MoneyStage stage) => stage switch
    {
        MoneyStage.Held => e => e.Status == EscrowStatus.Locked &&
                               (e.PayoutTransaction == null || e.PayoutTransaction.Status != PayoutStatus.Failed),
        MoneyStage.PayingOut => e => e.Status == EscrowStatus.Releasing ||
                                     (e.Status == EscrowStatus.Locked && e.PayoutTransaction != null &&
                                      e.PayoutTransaction.Status == PayoutStatus.Failed),
        MoneyStage.PaidOut => e => e.Status == EscrowStatus.Released,
        MoneyStage.Refund => e => e.Status == EscrowStatus.RefundQueued || e.Status == EscrowStatus.Refunded,
        MoneyStage.Dispute => e => e.Status == EscrowStatus.Disputed,
        MoneyStage.Review => e => e.Status == EscrowStatus.TransferNeedsReview,
        _ => e => e.Status == EscrowStatus.Pending || e.Status == EscrowStatus.Expired || e.Status == EscrowStatus.Cancelled
    };
}
