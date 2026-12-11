namespace TicketShield.Application.Features.ResaleListings.Commands.HoldListingForPurchase;

public class HoldListingForPurchaseResponse
{
    public Guid EscrowId { get; set; }
    public Guid ListingId { get; set; }
    public string ListingStatus { get; set; } = string.Empty;
    public string PaymentReference { get; set; } = string.Empty;
    public string QrImageUrl { get; set; } = string.Empty;
    public string QuickLinkUrl { get; set; } = string.Empty;
    public string BankBin { get; set; } = string.Empty;
    public string AccountNumber { get; set; } = string.Empty;
    public string AccountName { get; set; } = string.Empty;
    public decimal ResalePrice { get; set; }
    public decimal BuyerFee { get; set; }
    public decimal SellerFee { get; set; }
    public decimal TotalBuyerPaid { get; set; }
    public decimal NetSellerPayout { get; set; }
    public DateTimeOffset UnlockAt { get; set; }
    public int HoldDurationSeconds { get; set; }
    /// <summary>D2: extensions already used and allowed for this hold.</summary>
    public int HoldExtensionCount { get; set; }
    public int MaxHoldExtensions { get; set; }
    /// <summary>TC-PAY-15: true when the buyer came back to their own open hold (same amount and code).</summary>
    public bool IsRenewal { get; set; }
    /// <summary>TC-PAY-15: true when this call moved the hold's end time (an extension was used).</summary>
    public bool HoldExtended { get; set; }
    /// <summary>Server clock captured with the hold response for client countdown synchronization.</summary>
    public DateTimeOffset ServerNow { get; set; }

    // Bundle-specific fields (null when holding a single listing) — BE-CORE-5.2.3
    public Guid? BundleId { get; set; }
    public int? BundleTotalTickets { get; set; }
    public List<BundleHeldItemDto>? BundleItems { get; set; }
}
