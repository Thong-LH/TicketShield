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

    /// <summary>The short payout code: PO- and the first 8 hex digits of the order id (existing codes keep this form).</summary>
    public static string Code(Guid escrowId) => Code(escrowId, 8);

    /// <summary>PO- and the first <paramref name="length"/> hex digits of the order id (8 to 32).</summary>
    public static string Code(Guid escrowId, int length)
        => $"PO-{escrowId.ToString("N")[..Math.Clamp(length, 8, 32)].ToUpperInvariant()}";

    /// <summary>
    /// B5: a payout code no other order already uses. Two orders whose ids share the first 8 hex digits would
    /// get the same short code and the unique index would reject the second payout forever, so the code grows
    /// (12, 16, then all 32 digits, which is the whole id and cannot collide) until it is free.
    /// </summary>
    public static async Task<string> UniqueCodeAsync(
        TicketShield.Application.Common.Interfaces.ITicketShieldDbContext db,
        Guid escrowId,
        CancellationToken cancellationToken = default)
    {
        foreach (var length in new[] { 8, 12, 16 })
        {
            var candidate = Code(escrowId, length);
            var taken = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(
                db.PayoutTransactions, p => p.PayoutCode == candidate && p.EscrowId != escrowId, cancellationToken);
            if (!taken)
            {
                return candidate;
            }
        }

        return Code(escrowId, 32);
    }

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
