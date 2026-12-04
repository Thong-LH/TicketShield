using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Contracts.Events;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Messaging.Consumers;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.UnitTests.Features.Messaging;

/// <summary>D8: locking a seller takes their unpaid listings off the market and leaves paid orders alone.</summary>
public class SellerSuspensionTests
{
    private static ResaleListing Listing(Guid sellerId, ListingStatus status, string code) => new()
    {
        Id = Guid.NewGuid(), EventId = Guid.NewGuid(), TierId = Guid.NewGuid(), SellerId = sellerId,
        OriginalTicketCode = code, OriginalPrice = 100_000m, ResalePrice = 100_000m, ListingStatus = status
    };

    private static EscrowTransaction Order(ResaleListing listing, EscrowStatus status) => new()
    {
        Id = Guid.NewGuid(), ListingId = listing.Id, SellerId = listing.SellerId, BuyerId = Guid.NewGuid(),
        Status = status, TotalBuyerPaid = 105_000m, NetSellerPayout = 95_000m, UnlockAt = DateTimeOffset.UtcNow.AddMinutes(5)
    };

    private static Task Send(TicketShieldDbContext db, ShadowUser seller, bool active, ITicketVerificationService? verification = null)
    {
        var context = new Mock<ConsumeContext<IUserProfileUpdatedEvent>>();
        context.Setup(c => c.Message).Returns(new UserProfileUpdatedEvent(seller.Id, seller.FullName, null, "User", active, DateTimeOffset.UtcNow));
        context.Setup(c => c.CancellationToken).Returns(CancellationToken.None);
        return new UserProfileUpdatedConsumer(db, NullLogger<UserProfileUpdatedConsumer>.Instance, verification).Consume(context.Object);
    }

    [Fact]
    public async Task Locking_a_seller_unlists_unpaid_listings_cancels_open_holds_and_keeps_paid_orders()
    {
        await using var db = new TicketShieldDbContext(new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "seller@test.vn", FullName = "Seller", IsActive = true };
        var onSale = Listing(seller.Id, ListingStatus.Verified, "T-ON-SALE");
        var held = Listing(seller.Id, ListingStatus.Transacting, "T-HELD");
        var sold = Listing(seller.Id, ListingStatus.Sold, "T-SOLD");
        var paying = Listing(seller.Id, ListingStatus.Transacting, "T-PAID-STILL-TRANSACTING");
        var hold = Order(held, EscrowStatus.Pending);
        var soldOrder = Order(sold, EscrowStatus.Locked);
        var paidOrder = Order(paying, EscrowStatus.TransferNeedsReview);
        db.ShadowUsers.Add(seller);
        db.ResaleListings.AddRange(onSale, held, sold, paying);
        db.EscrowTransactions.AddRange(hold, soldOrder, paidOrder);
        await db.SaveChangesAsync();
        var organizer = new Mock<ITicketVerificationService>();

        await Send(db, seller, active: false, organizer.Object);

        Assert.Equal(ListingStatus.Cancelled, (await db.ResaleListings.FindAsync(onSale.Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Cancelled, (await db.ResaleListings.FindAsync(held.Id))!.ListingStatus);
        Assert.Equal(EscrowStatus.Cancelled, (await db.EscrowTransactions.FindAsync(hold.Id))!.Status);
        Assert.Equal(ListingStatus.Sold, (await db.ResaleListings.FindAsync(sold.Id))!.ListingStatus);
        Assert.Equal(EscrowStatus.Locked, (await db.EscrowTransactions.FindAsync(soldOrder.Id))!.Status);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(paying.Id))!.ListingStatus);
        Assert.Equal(EscrowStatus.TransferNeedsReview, (await db.EscrowTransactions.FindAsync(paidOrder.Id))!.Status);
        organizer.Verify(o => o.CancelByListingId(seller.Id.ToString("D"), onSale.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        organizer.Verify(o => o.CancelByListingId(seller.Id.ToString("D"), held.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        // Unlocking the account does not put anything back on sale.
        await Send(db, seller, active: true);
        Assert.Equal(ListingStatus.Cancelled, (await db.ResaleListings.FindAsync(onSale.Id))!.ListingStatus);
        Assert.True((await db.ShadowUsers.FindAsync(seller.Id))!.IsActive);
    }

    [Fact]
    public async Task A_profile_update_that_does_not_lock_the_seller_leaves_listings_alone()
    {
        await using var db = new TicketShieldDbContext(new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "seller2@test.vn", FullName = "Seller", IsActive = true };
        var onSale = Listing(seller.Id, ListingStatus.Verified, "T-KEEP");
        db.ShadowUsers.Add(seller);
        db.ResaleListings.Add(onSale);
        await db.SaveChangesAsync();

        await Send(db, seller, active: true);

        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(onSale.Id))!.ListingStatus);
    }
}
