namespace TicketShield.Application.Features.ResaleListings.Queries.GetMyPurchasedTickets;

public class PurchasedTicketDto
{
    public Guid EscrowId { get; set; }
    public Guid ListingId { get; set; }
    public Guid EventId { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string EventVenue { get; set; } = string.Empty;
    public string? EventBannerUrl { get; set; }
    public DateTimeOffset EventStartAt { get; set; }
    public string TierName { get; set; } = string.Empty;
    public string SeatZone { get; set; } = string.Empty;
    public string TicketPassCode { get; set; } = string.Empty;
    public decimal TotalAmountPaid { get; set; }
    public string Status { get; set; } = "VALID";
    public string? PaymentReference { get; set; }
    public DateTimeOffset? HoldExpiresAt { get; set; }
    /// <summary>Tiền của đơn đang ở đâu (Locked, Releasing, Released, Disputed...). Khác <see cref="Status"/> là trạng thái vé.</summary>
    public string EscrowStatus { get; set; } = string.Empty;
    /// <summary>Lúc tiền tự chuyển cho người bán; chỉ có khi tiền còn đang giữ.</summary>
    public DateTimeOffset? EscrowUnlockAt { get; set; }
    public string RecipientName { get; set; } = string.Empty;
    public string RecipientEmail { get; set; } = string.Empty;
    public string? RecipientPhone { get; set; }
    public string QrCodeData { get; set; } = string.Empty;
    public string QrCodeImageUrl { get; set; } = string.Empty;
    public DateTimeOffset PurchasedAt { get; set; }

    // Chỉ có giá trị khi người xem là người trả tiền và giao dịch có khiếu nại.
    public Guid? DisputeId { get; set; }
    public bool DisputeWaived { get; set; }

    public Guid? BundleId { get; set; }
    public int? BundleTotalTickets { get; set; }
    public List<PurchasedTicketItemDto> BundleItems { get; set; } = new();
}
