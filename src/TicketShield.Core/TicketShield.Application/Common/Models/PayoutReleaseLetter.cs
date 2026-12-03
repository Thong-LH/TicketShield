using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Common.Models;

public static class PayoutReleaseLetter
{
    public static PayoutRequestedEvent Create(EscrowTransaction escrow, ShadowUser seller, decimal? amount = null)
    {
        return new PayoutRequestedEvent
        {
            EscrowId = escrow.Id,
            SellerId = escrow.SellerId,
            Amount = amount ?? escrow.NetSellerPayout,
            RetryCount = escrow.RetryCount,
            IdempotencyKey = PayoutIdempotency.Key(escrow.Id, escrow.RetryCount),
            BankCode = seller.PayoutBankCode,
            AccountNumber = seller.PayoutAccountNumber.Trim(),
            AccountName = seller.PayoutAccountName
        };
    }

    /// <summary>
    /// A new attempt after a failed payout must not reuse the failed idempotency key: Settlement answers an
    /// old failed key with "Failed" again without calling the bank. Bump the attempt number first.
    /// </summary>
    public static void NextAttemptAfterFailure(EscrowTransaction escrow, PayoutTransaction? payout)
    {
        if (payout?.Status == PayoutStatus.Failed)
        {
            escrow.RetryCount = Math.Max(escrow.RetryCount, payout.RetryCount) + 1;
        }
    }

    public static string Code(Guid escrowId) => $"PO-{escrowId.ToString("N")[..8].ToUpperInvariant()}";

    public static void Apply(PayoutTransaction payout, PayoutRequestedEvent letter, DateTimeOffset now)
    {
        payout.RecipientBankCode = letter.BankCode;
        payout.RecipientAccountNumber = letter.AccountNumber;
        payout.RecipientAccountName = letter.AccountName;
        payout.Amount = letter.Amount;
        payout.Status = PayoutStatus.Processing;
        payout.RetryCount = letter.RetryCount;
        payout.UpdatedAt = now;
    }
}
