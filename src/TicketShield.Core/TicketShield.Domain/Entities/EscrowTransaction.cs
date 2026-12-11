using TicketShield.Domain.Common;
using TicketShield.Domain.Enums;

namespace TicketShield.Domain.Entities;

public class EscrowTransaction : BaseEntity
{
    public Guid ListingId { get; set; }
    public Guid BuyerId { get; set; }
    public Guid SellerId { get; set; }
    public decimal OriginalTicketPrice { get; set; }
    public decimal BuyerFee { get; set; }
    public decimal SellerFee { get; set; }
    public decimal TotalBuyerPaid { get; set; }
    public decimal NetSellerPayout { get; set; }
    public string? PaymentReference { get; set; }
    public string? BankTransactionReference { get; set; }
    /// <summary>
    /// Trạng thái Escrow (Pending, Locked, Releasing, Released, Refunded, Disputed, RefundQueued, Expired, Cancelled, TransferNeedsReview).
    /// TransferNeedsReview: Dùng khi việc đổi chủ vé bị dở dang (partial saga failure) hoặc timeout mạng không rõ kết quả, cần đối soát thủ công hoặc qua worker.
    /// </summary>
    public EscrowStatus Status { get; set; } = EscrowStatus.Pending;
    public DateTimeOffset? UnlockAt { get; set; }
    /// <summary>D2: how many times the buyer extended this payment hold (limit: Hold_MaxExtensions, default 1).</summary>
    public int HoldExtensionCount { get; set; }
    public DateTimeOffset? TransferredAt { get; set; }
    public DateTimeOffset? DisputeDeadline { get; set; }
    public string? RecipientName { get; set; }
    public string? RecipientEmail { get; set; }
    public string? RecipientIdCard { get; set; }
    public string? RecipientPhone { get; set; }
    public bool InSettlementBuffer { get; set; }
    public bool DisputeWaived { get; set; }
    public DateTimeOffset? DisputeWaivedAt { get; set; }
    /// <summary>
    /// When the refund was completed (RefundQueued → Refunded). UpdatedAt can move later for other reasons,
    /// so admin pages read the refund time from here.
    /// </summary>
    public DateTimeOffset? RefundedAt { get; set; }
    public int RetryCount { get; set; }

    /// <summary>
    /// BR-E08: when this order entered TransferNeedsReview. Core asks the organizer again every minute and
    /// decides on its own 30 minutes after this time. Null on rows from before the column: UpdatedAt is used.
    /// </summary>
    public DateTimeOffset? TransferReviewStartedAt { get; set; }

    /// <summary>
    /// BR-E08: when Core stops waiting for the organizer and refunds the buyer in full. Set by
    /// TransferReviewWorker on its first look at the order (start + TransferReview:DecisionMinutes).
    /// </summary>
    public DateTimeOffset? TransferReviewDecideAt { get; set; }

    /// <summary>BR-E08: what the last check with the organizer found, shown to the admin.</summary>
    public string? TransferReviewNote { get; set; }

    /// <summary>
    /// BR-E08: the buyer was refunded but the organizer may still hold a ticket issued to them. Core asks
    /// the organizer to revoke it every minute until the organizer confirms; the listings stay off the
    /// market until then.
    /// </summary>
    public bool OrganizerRevokePending { get; set; }
    public string? NewTicketCode { get; set; }
    public string? QrCodeData { get; set; }

    // Bundle support (BE-CORE-5.2.3): links this escrow to a bundle of listings
    public Guid? BundleId { get; set; }

    // Navigation
    public ResaleListing Listing { get; set; } = null!;
    public ShadowUser Buyer { get; set; } = null!;
    public ShadowUser Seller { get; set; } = null!;
    public PayoutTransaction? PayoutTransaction { get; set; }
    public Dispute? Dispute { get; set; }
    public ICollection<EscrowTransactionListing> EscrowListings { get; set; } = new List<EscrowTransactionListing>();

    public static DateTimeOffset ComputeSettlementUnlockAt(
        DateTimeOffset utcNow,
        TimeSpan buffer)
    {
        return utcNow.Add(buffer);
    }
}
