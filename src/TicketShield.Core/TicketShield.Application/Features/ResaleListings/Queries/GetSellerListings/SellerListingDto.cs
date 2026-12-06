using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.ResaleListings.Queries.GetSellerListings;

public class SellerListingDto
{
    public Guid ListingId { get; set; }
    public Guid EventId { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string EventVenue { get; set; } = string.Empty;
    public DateTimeOffset EventStartAt { get; set; }

    public Guid TierId { get; set; }
    public string TierName { get; set; } = string.Empty;
    public string? SeatZone { get; set; }

    public string OriginalTicketCode { get; set; } = string.Empty;
    public decimal OriginalPrice { get; set; }
    public decimal ResalePrice { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DiscountPercentage { get; set; }

    public bool IsPrivate { get; set; }
    public string? PrivateAccessToken { get; set; }
    public string? ShareUrl { get; set; }

    public string VerificationStatus { get; set; } = string.Empty;
    public string ListingStatus { get; set; } = string.Empty;

    public string? EscrowStatus { get; set; }
    public decimal? NetSellerPayout { get; set; }
    public decimal? SellerFee { get; set; }
    public decimal? BuyerFee { get; set; }
    public decimal? TotalBuyerPaid { get; set; }
    /// <summary>Money already refunded to the buyer, allocated to this ticket. Excludes queued refunds.</summary>
    public decimal BuyerRefundAmount { get; set; }
    /// <summary>Seller's net proceeds returned in a completed refund, excluding platform fees.</summary>
    public decimal SellerRefundAmount { get; set; }
    public DateTimeOffset? UnlockAt { get; set; }
    public bool InSettlementBuffer { get; set; }
    public string? PayoutStatus { get; set; }
    public DateTimeOffset? PayoutProcessedAt { get; set; }
    /// <summary>What the bank actually sent for this ticket (its share of a combo payout). Null until a payout succeeds.</summary>
    public decimal? PayoutAmount { get; set; }
    /// <summary>The payout failed and is being retried (BR-E06); show the reason instead of a countdown.</summary>
    public bool PayoutRetrying { get; set; }
    /// <summary>Why the last payout attempt failed.</summary>
    public string? PayoutErrorMessage { get; set; }
    public string? PayoutBankInfo { get; set; }
    public string? PayoutCode { get; set; }
    public string? PayoutAccountName { get; set; }
    public string? PayoutBankCode { get; set; }
    public string? PayoutAccountNumber { get; set; }
    public string? BankTransactionReference { get; set; }
    public Guid? DisputeId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public Guid? BundleId { get; set; }
    public bool IsBundleAllOrNothing { get; set; }
    public int? BundleTotalTickets { get; set; }
}
