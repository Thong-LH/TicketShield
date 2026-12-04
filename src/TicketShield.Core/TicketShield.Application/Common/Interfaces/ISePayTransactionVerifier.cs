namespace TicketShield.Application.Common.Interfaces;

/// <summary>
/// D15: before money from a webhook is used, ask SePay's own API whether that transaction exists with that
/// amount. A forged webhook (right secret, made-up transfer) is caught here.
/// </summary>
public interface ISePayTransactionVerifier
{
    /// <summary>SePay:VerifyTransactions, default true when SePay:ApiToken is set.</summary>
    bool Enabled { get; }

    Task<SePayVerification> VerifyAsync(long sePayTransactionId, string bankReference, decimal amount, CancellationToken cancellationToken = default);
}

public enum SePayVerificationResult
{
    /// <summary>SePay has the transaction with the same amount (and bank reference when both are known).</summary>
    Verified,
    /// <summary>SePay does not know the transaction: never use the money.</summary>
    NotFound,
    /// <summary>SePay knows it, but with another amount or reference: never use the money.</summary>
    Mismatch,
    /// <summary>SePay could not be asked (network, 5xx, bad token): keep the money aside and ask again later.</summary>
    Unavailable
}

public sealed record SePayVerification(SePayVerificationResult Result, string? Detail = null);
