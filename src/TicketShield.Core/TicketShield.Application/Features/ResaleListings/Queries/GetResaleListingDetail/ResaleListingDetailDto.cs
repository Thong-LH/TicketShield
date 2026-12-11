namespace TicketShield.Application.Features.ResaleListings.Queries.GetResaleListingDetail;

public class ResaleListingDetailDto
{
    public Guid ListingId { get; set; }
    public Guid EventId { get; set; }
    public Guid? OrganizerId { get; set; }
    public string? OrganizerName { get; set; }
    public string EventName { get; set; } = string.Empty;
    public string EventVenue { get; set; } = string.Empty;
    public string? EventBannerUrl { get; set; }
    public DateTimeOffset EventStartAt { get; set; }
    public Guid TierId { get; set; }
    public string TierName { get; set; } = string.Empty;
    public string? SeatZone { get; set; }
    public decimal OriginalPrice { get; set; }
    public decimal ResalePrice { get; set; }
    public decimal DiscountAmount { get; set; }
    public decimal DiscountPercentage { get; set; }
    public bool IsPrivate { get; set; }
    public string MaskedTicketCode { get; set; } = string.Empty;
    public string VerificationStatus { get; set; } = string.Empty;
    public string ListingStatus { get; set; } = string.Empty;
    public Guid SellerId { get; set; }
    public string SellerFullName { get; set; } = string.Empty;
    public DateTimeOffset? UnlockAt { get; set; }
    /// <summary>TC-PAY-15: the signed-in viewer is the buyer holding this listing, so the web offers to go back to payment.</summary>
    public bool IsHeldByMe { get; set; }
    /// <summary>Server clock captured with this listing response for countdown synchronization.</summary>
    public DateTimeOffset ServerNow { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? BundleId { get; set; }
    public bool IsBundleAllOrNothing { get; set; }
    public int BundleTotalTickets { get; set; }
    public string? PrivateAccessToken { get; set; }
    public List<ResaleListingDetailDto>? BundleItems { get; set; }
}
