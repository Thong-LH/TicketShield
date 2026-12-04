namespace TicketShield.Application.Common.Interfaces;

public interface IEscrowSettlementCas
{
    Task<bool> TryBeginReleaseAsync(Guid escrowId, CancellationToken cancellationToken = default);

    Task<bool> TryBeginDisputeAsync(Guid escrowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends again the seller's share of a refunded dispute (escrow stays RefundQueued/Refunded) when that
    /// payout failed. Payout Failed → Processing is the compare-and-set: one caller wins.
    /// </summary>
    Task<bool> TryRetryDisputePayoutAsync(Guid escrowId, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}
