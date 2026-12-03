using TicketShield.Domain.Common;

namespace TicketShield.Domain.Entities;

public class EscrowTransactionListing : BaseEntity
{
    public Guid EscrowId { get; set; }
    public Guid ListingId { get; set; }
    /// <summary>
    /// A7 / BR-D08: the buyer fee and seller fee of this ticket as computed when the order was made
    /// (each ticket has its own minimum fee). A combo split refunds exactly these. Null on links made
    /// before they were stored and not backfilled.
    /// </summary>
    public decimal? BuyerFee { get; set; }
    public decimal? SellerFee { get; set; }

    public EscrowTransaction Escrow { get; set; } = null!;
    public ResaleListing Listing { get; set; } = null!;
}

