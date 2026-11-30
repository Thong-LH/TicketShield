using TicketShield.Domain.Entities;

namespace TicketShield.Application.Features.Disputes;

public static class DisputeSettlementCalculator
{
    public static (decimal BuyerRefundAmount, decimal SellerPayoutAmount)? Calculate(
        EscrowTransaction escrow, bool isPartial, ResaleListing? disputedListing,
        IReadOnlyList<ResaleListing> listings)
    {
        if (!isPartial) return (escrow.TotalBuyerPaid, 0m);

        var totalPrice = listings.Sum(listing => listing.ResalePrice);
        if (disputedListing == null || totalPrice <= 0) return null;

        var ratio = disputedListing.ResalePrice / totalPrice;
        var refund = Math.Round(escrow.TotalBuyerPaid * ratio, 0, MidpointRounding.AwayFromZero);
        var payout = escrow.NetSellerPayout -
            Math.Round(escrow.NetSellerPayout * ratio, 0, MidpointRounding.AwayFromZero);
        return (refund, payout);
    }
}
