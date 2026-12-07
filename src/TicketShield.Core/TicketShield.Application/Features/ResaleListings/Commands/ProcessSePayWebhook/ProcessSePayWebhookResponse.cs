namespace TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;

public class ProcessSePayWebhookResponse
{
    public Guid EscrowId { get; set; }
    public Guid ListingId { get; set; }
    public string PaymentReference { get; set; } = string.Empty;
    public string EscrowStatus { get; set; } = string.Empty;
    public string ListingStatus { get; set; } = string.Empty;
    public decimal TransferAmount { get; set; }
    public string? BankTransactionReference { get; set; }
    public bool IsIdempotentDuplicate { get; set; }
    /// <summary>BR-E07: the ledger row of this transfer and what it turned out to be (Matched, Overpaid, Duplicate...).</summary>
    public Guid? IncomingTransferId { get; set; }
    public string? MatchStatus { get; set; }
    /// <summary>The part of the transfer being returned to the sender.</summary>
    public decimal RefundAmount { get; set; }
}
