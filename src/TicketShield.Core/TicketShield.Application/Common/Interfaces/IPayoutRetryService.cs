namespace TicketShield.Application.Common.Interfaces;

/// <summary>
/// BR-E06: a failed payout never stops. The seller's money stays held (escrow Locked, payout Failed) and
/// the payout is asked for again: about once an hour, and at once when the seller adds or changes a bank account.
/// Each new attempt uses a new idempotency key (RetryCount + 1) and starts only through the Locked → Releasing
/// compare-and-set, so two triggers at the same moment still send one payout.
/// </summary>
public interface IPayoutRetryService
{
    /// <summary>Retries the failed payouts that are due (<paramref name="dueOnly"/>), or all of them for one seller.</summary>
    Task<int> RetryFailedPayoutsAsync(Guid? sellerId, bool dueOnly, CancellationToken cancellationToken = default);

    /// <summary>Asks for the payout of one order again, if its last payout failed. False when nothing was sent.</summary>
    Task<bool> RetryAsync(Guid escrowId, CancellationToken cancellationToken = default);
}
