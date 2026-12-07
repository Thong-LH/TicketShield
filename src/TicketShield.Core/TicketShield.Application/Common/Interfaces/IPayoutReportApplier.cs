namespace TicketShield.Application.Common.Interfaces;

public interface IPayoutReportApplier
{
    Task<bool> ApplyAsync(Guid escrowId, bool succeeded, string? bankReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// The bank's answer for one payout attempt. A report for an older attempt (another idempotency key)
    /// is ignored; a failure keeps its real reason.
    /// </summary>
    Task<bool> ApplyAsync(PayoutReport report, CancellationToken cancellationToken = default)
        => ApplyAsync(report.EscrowId, report.Succeeded, report.BankReference, cancellationToken);
}

/// <param name="IdempotencyKey">Key of the attempt the bank answered; null when unknown (old callers).</param>
/// <param name="FailureReason">Why the bank refused or gave up; null on success.</param>
public sealed record PayoutReport(
    Guid EscrowId,
    bool Succeeded,
    string? BankReference,
    string? IdempotencyKey = null,
    string? FailureReason = null);
