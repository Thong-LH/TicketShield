using System.Text.Json.Serialization;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Admin.Transactions.Models;

/// <summary>
/// DTO chi tiết giao dịch Ký quỹ (Escrow) kết hợp thông tin Sổ cái giải ngân (Payout Ledger)
/// Đáp ứng yêu cầu SCRUM-333 / SCRUM-334 (BE-11.1.1)
/// </summary>
public class AdminTransactionDto
{
    public Guid EscrowId { get; set; }
    public Guid ListingId { get; set; }
    public Guid? BundleId { get; set; }

    // Event & Ticket info
    public Guid EventId { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string OriginalTicketCode { get; set; } = string.Empty;
    public string? NewTicketCode { get; set; }

    // Parties
    public Guid BuyerId { get; set; }
    public string BuyerName { get; set; } = string.Empty;
    public string BuyerEmail { get; set; } = string.Empty;
    public string? BuyerPhone { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientEmail { get; set; }
    public string? RecipientPhone { get; set; }

    public Guid SellerId { get; set; }
    public string SellerName { get; set; } = string.Empty;
    public string SellerEmail { get; set; } = string.Empty;
    public string? SellerPhone { get; set; }

    // Financial breakdown
    public decimal OriginalTicketPrice { get; set; }
    public decimal BuyerFee { get; set; }
    public decimal SellerFee { get; set; }
    public decimal TotalBuyerPaid { get; set; }
    public decimal NetSellerPayout { get; set; }

    // Where the money of this order is now, split by OrderMoney like the summary cards, so
    // MoneyIn = MoneyPaidOut + MoneyRefunded + MoneyHeld + MoneyRevenue and the rows add up to the cards.

    /// <summary>What the buyer paid, once that money reached the platform. 0 for Pending, Expired and Cancelled.</summary>
    public decimal MoneyIn { get; set; }

    /// <summary>Paid to the seller: the payout amount when the payout is Success, otherwise 0.</summary>
    public decimal MoneyPaidOut { get; set; }

    /// <summary>
    /// Given back to the buyer on a Refunded order: the refund of the approved dispute, otherwise the whole payment.
    /// 0 while the refund has not been sent.
    /// </summary>
    public decimal MoneyRefunded { get; set; }

    /// <summary>Still on the platform while the order is open (Locked, Releasing, Disputed, RefundQueued, TransferNeedsReview).</summary>
    public decimal MoneyHeld { get; set; }

    /// <summary>Kept by the platform once the order is closed (Released or Refunded).</summary>
    public decimal MoneyRevenue { get; set; }

    // References
    public string? PaymentReference { get; set; }
    public string? BankTransactionReference { get; set; }
    /// <summary>D11: paid with the dev "simulate payment" button (bank reference SIM_...), not real money.</summary>
    public bool IsSimulated { get; set; }

    // Status & Milestones (enum trả dạng chữ, giống các API cũ)
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EscrowStatus Status { get; set; }
    public bool InSettlementBuffer { get; set; }
    public DateTimeOffset? TransferredAt { get; set; }
    public DateTimeOffset? UnlockAt { get; set; }
    public DateTimeOffset? DisputeDeadline { get; set; }
    public bool DisputeWaived { get; set; }
    public DateTimeOffset? DisputeWaivedAt { get; set; }
    public DateTimeOffset? RefundedAt { get; set; }

    /// <summary>BR-E08: when the order entered TransferNeedsReview (null on rows from before this field).</summary>
    public DateTimeOffset? TransferReviewStartedAt { get; set; }

    /// <summary>
    /// BR-E08: when Core stops asking the organizer and refunds the buyer in full. Null until the review worker
    /// has looked at the order once (within a minute).
    /// </summary>
    public DateTimeOffset? TransferReviewDecideAt { get; set; }

    /// <summary>BR-E08: what the last check with the organizer found.</summary>
    public string? TransferReviewNote { get; set; }

    /// <summary>BR-E08: the buyer was refunded and Core is still asking the organizer to revoke the ticket.</summary>
    public bool OrganizerRevokePending { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    // Payout Ledger info
    public Guid? PayoutId { get; set; }
    public string? PayoutCode { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public PayoutStatus? PayoutStatus { get; set; }
    public decimal? PayoutAmount { get; set; }
    public string? RecipientBankCode { get; set; }
    public string? RecipientAccountNumber { get; set; }
    public string? RecipientAccountName { get; set; }
    public string? BankReferenceCode { get; set; }
    public DateTimeOffset? PayoutProcessedAt { get; set; }
    public string? PayoutErrorMessage { get; set; }
    public int PayoutRetryCount { get; set; }

    // Dispute reference
    public Guid? DisputeId { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public DisputeStatus? DisputeStatus { get; set; }

    /// <summary>
    /// Refund the moderator approved for the buyer (dispute resolved with RefundBuyer), null when no refund was
    /// approved. Tells what a RefundQueued order is waiting to send back.
    /// </summary>
    public decimal? DisputeRefundAmount { get; set; }

    /// <summary>Where the money of this order is (one admin tab per stage).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TicketShield.Application.Common.Helpers.MoneyStage Stage { get; set; }

    /// <summary>BR-D06: when the open dispute is decided automatically (opened + 72 hours). Null when no open dispute.</summary>
    public DateTimeOffset? DisputeAutoDecideAt { get; set; }

    /// <summary>BR-E06: when the failed payout is asked for again. Null when the payout has not failed.</summary>
    public DateTimeOffset? PayoutNextRetryAt { get; set; }
}

