using TicketShield.Domain.Common;
using TicketShield.Domain.Enums;

namespace TicketShield.Domain.Entities;

/// <summary>
/// BR-E07: the incoming-money ledger. One row for every bank transfer SePay reports, whatever happens to it,
/// so the money received always adds up to the bank statement: paid orders, extra money being returned,
/// transfers nobody could match yet, and transfers whose check with SePay is still pending.
/// </summary>
public class IncomingTransfer : BaseEntity
{
    /// <summary>The bank's reference for the transfer (SePay referenceCode, or its id). Unique: one row per transfer.</summary>
    public string BankReference { get; set; } = string.Empty;
    /// <summary>SePay's own transaction id, used to look the transfer up in SePay's API.</summary>
    public long SePayTransactionId { get; set; }
    public string? Gateway { get; set; }
    public string? AccountNumber { get; set; }
    public decimal Amount { get; set; }
    public string Content { get; set; } = string.Empty;
    /// <summary>When the bank recorded the transfer (SePay transactionDate, Vietnam time). Null if missing or unreadable.</summary>
    public DateTimeOffset? TransactionDate { get; set; }
    /// <summary>The TSxxxxxxxx code read from the content, or the code an admin matched it to.</summary>
    public string? PaymentReference { get; set; }
    public Guid? EscrowId { get; set; }
    public IncomingTransferStatus MatchStatus { get; set; } = IncomingTransferStatus.Received;
    /// <summary>What happens to this money, in words (shown to the admin).</summary>
    public string? Resolution { get; set; }

    /// <summary>The part of this transfer that goes back to the sender (0 when it all paid an order).</summary>
    public decimal RefundAmount { get; set; }
    public IncomingRefundStatus RefundStatus { get; set; } = IncomingRefundStatus.None;
    public DateTimeOffset? RefundQueuedAt { get; set; }
    public DateTimeOffset? RefundedAt { get; set; }

    /// <summary>SePay confirmed the transfer exists with this amount (BR-E07 / D15). Null when not checked.</summary>
    public DateTimeOffset? VerifiedAt { get; set; }
    public int VerificationAttempts { get; set; }
    public DateTimeOffset? NextVerificationAt { get; set; }
    public string? LastVerificationError { get; set; }

    public Guid? MatchedBy { get; set; }
    public DateTimeOffset? MatchedAt { get; set; }
    /// <summary>Created by the development "simulate payment" button: no real money.</summary>
    public bool IsSimulated { get; set; }
    /// <summary>The SePay payload as received, replayed when the check with SePay is retried or an admin matches it.</summary>
    public string RawPayload { get; set; } = "{}";

    public EscrowTransaction? Escrow { get; set; }
}
