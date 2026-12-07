using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.ResaleListings.Queries.GetSellerListings;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

public class GetSellerListingsQueryHandlerTests
{
    private static (TicketShieldDbContext dbContext, ShadowUser seller1, ShadowUser seller2) CreateInMemoryDbContext()
    {
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        var context = new TicketShieldDbContext(options);

        var organizer = new Organizer
        {
            Id = Guid.NewGuid(),
            Name = "V-Concert Organizer",
            OfficialEmail = "vconcert@test.com"
        };
        var testEvent = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = organizer.Id,
            Name = "V-Concert Hanoi 2026",
            Venue = "Trung tam Hoi nghi Quoc gia",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(15),
            EventEndAt = DateTimeOffset.UtcNow.AddDays(15).AddHours(3),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(14),
            Organizer = organizer
        };
        var tier = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierName = "VIP",
            OriginalPrice = 2_000_000m,
            Event = testEvent
        };
        var seller1 = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = "seller1@ticketshield.vn",
            FullName = "Nguyen Van Seller One"
        };
        var seller2 = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = "seller2@ticketshield.vn",
            FullName = "Le Van Seller Two"
        };

        context.Organizers.Add(organizer);
        context.Events.Add(testEvent);
        context.TicketTiers.Add(tier);
        context.ShadowUsers.AddRange(seller1, seller2);
        context.SaveChanges();

        return (context, seller1, seller2);
    }

    private class MockCurrentUserService : ICurrentUserService
    {
        public Guid? UserId { get; }
        public string? Email => "seller@ticketshield.vn";
        public string? Role => "User";
        public bool IsAuthenticated => UserId.HasValue;

        public MockCurrentUserService(Guid? userId) => UserId = userId;
    }

    [Fact]
    public async Task Handle_WhenSellerHasListings_ShouldReturnAllSellerListings()
    {
        // Arrange
        var (dbContext, seller1, seller2) = CreateInMemoryDbContext();
        var testEvent = await dbContext.Events.FirstAsync();
        var testTier = await dbContext.TicketTiers.FirstAsync();

        var listing1 = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = testTier.Id,
            SellerId = seller1.Id,
            OriginalTicketCode = "TCK-SELLER1-001",
            OriginalPrice = 2_000_000m,
            ResalePrice = 1_800_000m,
            IsPrivate = false,
            ListingStatus = ListingStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2)
        };
        var listing2 = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = testTier.Id,
            SellerId = seller1.Id,
            OriginalTicketCode = "TCK-SELLER1-002",
            OriginalPrice = 2_000_000m,
            ResalePrice = 1_500_000m,
            IsPrivate = true,
            PrivateAccessToken = "secret_token_12345678901234567890",
            ListingStatus = ListingStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var otherSellerListing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = testTier.Id,
            SellerId = seller2.Id,
            OriginalTicketCode = "TCK-SELLER2-999",
            OriginalPrice = 2_000_000m,
            ResalePrice = 1_900_000m,
            IsPrivate = false,
            ListingStatus = ListingStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow
        };

        dbContext.ResaleListings.AddRange(listing1, listing2, otherSellerListing);
        await dbContext.SaveChangesAsync();

        var currentUserService = new MockCurrentUserService(seller1.Id);
        var handler = new GetSellerListingsQueryHandler(dbContext, currentUserService);
        var query = new GetSellerListingsQuery();

        // Act
        var result = await handler.Handle(query, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Equal(2, result.Data.Count);
        Assert.Equal("TCK-SELLER1-002", result.Data[0].OriginalTicketCode); // Ordered by CreatedAt Descending
        Assert.True(result.Data[0].IsPrivate);
        Assert.Equal("secret_token_12345678901234567890", result.Data[0].PrivateAccessToken);
        Assert.NotNull(result.Data[0].ShareUrl);
    }

    [Fact]
    public async Task Handle_WithStatusFilter_ShouldFilterListingsByStatus()
    {
        // Arrange
        var (dbContext, seller1, _) = CreateInMemoryDbContext();
        var testEvent = await dbContext.Events.FirstAsync();
        var testTier = await dbContext.TicketTiers.FirstAsync();

        var activeListing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = testTier.Id,
            SellerId = seller1.Id,
            OriginalTicketCode = "TCK-ACTIVE-001",
            OriginalPrice = 2_000_000m,
            ResalePrice = 1_800_000m,
            ListingStatus = ListingStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var cancelledListing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = testTier.Id,
            SellerId = seller1.Id,
            OriginalTicketCode = "TCK-CANCELLED-002",
            OriginalPrice = 2_000_000m,
            ResalePrice = 1_500_000m,
            ListingStatus = ListingStatus.Cancelled,
            CreatedAt = DateTimeOffset.UtcNow
        };

        dbContext.ResaleListings.AddRange(activeListing, cancelledListing);
        await dbContext.SaveChangesAsync();

        var currentUserService = new MockCurrentUserService(seller1.Id);
        var handler = new GetSellerListingsQueryHandler(dbContext, currentUserService);

        // Act
        var resultActive = await handler.Handle(new GetSellerListingsQuery(ListingStatus.Verified), CancellationToken.None);
        var resultCancelled = await handler.Handle(new GetSellerListingsQuery(ListingStatus.Cancelled), CancellationToken.None);

        // Assert
        Assert.Single(resultActive.Data!);
        Assert.Equal("TCK-ACTIVE-001", resultActive.Data![0].OriginalTicketCode);

        Assert.Single(resultCancelled.Data!);
        Assert.Equal("TCK-CANCELLED-002", resultCancelled.Data![0].OriginalTicketCode);
    }

    [Fact]
    public async Task Handle_WhenSellerHasNoListings_ShouldReturnEmptyList()
    {
        // Arrange
        var (dbContext, seller1, _) = CreateInMemoryDbContext();
        var currentUserService = new MockCurrentUserService(seller1.Id);
        var handler = new GetSellerListingsQueryHandler(dbContext, currentUserService);
        var query = new GetSellerListingsQuery();

        // Act
        var result = await handler.Handle(query, CancellationToken.None);

        // Assert
        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Empty(result.Data);
    }

    [Fact]
    public async Task Handle_WhenNotAuthenticated_ShouldThrowUnauthorizedException()
    {
        // Arrange
        var (dbContext, _, _) = CreateInMemoryDbContext();
        var currentUserService = new MockCurrentUserService(null);
        var handler = new GetSellerListingsQueryHandler(dbContext, currentUserService);
        var query = new GetSellerListingsQuery();

        // Act & Assert
        var ex = await Assert.ThrowsAsync<UnauthorizedException>(() => handler.Handle(query, CancellationToken.None));
        Assert.Contains("signed in", ex.Message);
    }

    [Fact]
    public async Task Handle_WhenTicketIsResoldAfterDispute_ShouldKeepDisputeIdOnOriginalListingOnly()
    {
        // Arrange: seller1 bán cho seller2, seller2 khiếu nại, rồi seller2 đăng bán lại vé đó.
        var (dbContext, seller1, seller2) = CreateInMemoryDbContext();
        var testEvent = await dbContext.Events.FirstAsync();
        var testTier = await dbContext.TicketTiers.FirstAsync();

        var originalListing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = testTier.Id,
            SellerId = seller1.Id,
            OriginalTicketCode = "TCK-ORIGINAL-001",
            ResalePrice = 1_800_000m,
            ListingStatus = ListingStatus.Sold,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-3)
        };
        var expiredHold = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = originalListing.Id,
            BuyerId = Guid.NewGuid(),
            SellerId = seller1.Id,
            Status = EscrowStatus.Expired,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-3)
        };
        var disputedSale = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = originalListing.Id,
            BuyerId = seller2.Id,
            SellerId = seller1.Id,
            Status = EscrowStatus.Releasing,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2)
        };
        var dispute = new Dispute
        {
            Id = Guid.NewGuid(),
            EscrowId = disputedSale.Id,
            BuyerId = seller2.Id,
            DisputeCode = "DP-RESALE",
            Status = DisputeStatus.Rejected,
            Resolution = DisputeResolution.ReleaseSeller
        };
        var resaleListing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = testTier.Id,
            SellerId = seller2.Id,
            OriginalTicketCode = "TCK-REISSUED-002",
            ResalePrice = 1_900_000m,
            ListingStatus = ListingStatus.Verified,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1)
        };
        dbContext.ResaleListings.AddRange(originalListing, resaleListing);
        dbContext.EscrowTransactions.AddRange(expiredHold, disputedSale);
        dbContext.Disputes.Add(dispute);
        await dbContext.SaveChangesAsync();

        // Act
        var seller1Result = await new GetSellerListingsQueryHandler(dbContext, new MockCurrentUserService(seller1.Id))
            .Handle(new GetSellerListingsQuery(), CancellationToken.None);
        var seller2Result = await new GetSellerListingsQueryHandler(dbContext, new MockCurrentUserService(seller2.Id))
            .Handle(new GetSellerListingsQuery(), CancellationToken.None);

        // Assert
        var original = Assert.Single(seller1Result.Data!);
        Assert.Equal(dispute.Id, original.DisputeId);
        Assert.Equal(nameof(EscrowStatus.Releasing), original.EscrowStatus);

        var resale = Assert.Single(seller2Result.Data!);
        Assert.Null(resale.DisputeId);
    }

    /// <summary>
    /// C4 (cash-flow review 2/12): a 3-ticket combo at 600,000 each. Two tickets are sold in one order and linked to it;
    /// the third is still on sale. The order shows money only on the two sold tickets.
    /// </summary>
    private static async Task<(TicketShieldDbContext db, ShadowUser seller, ResaleListing a, ResaleListing b, ResaleListing unsold, EscrowTransaction order)>
        SeedCombo(EscrowStatus status, PayoutTransaction? payout = null, bool buffer = false)
    {
        var (db, seller, _) = CreateInMemoryDbContext();
        var testEvent = await db.Events.FirstAsync();
        var tier = await db.TicketTiers.FirstAsync();
        var bundleId = Guid.NewGuid();
        ResaleListing Listing(string code, ListingStatus listingStatus) => new()
        {
            Id = Guid.NewGuid(), EventId = testEvent.Id, TierId = tier.Id, SellerId = seller.Id, BundleId = bundleId,
            OriginalTicketCode = code, ResalePrice = 600_000m, ListingStatus = listingStatus, CreatedAt = DateTimeOffset.UtcNow
        };
        var a = Listing("TCK-COMBO-A", ListingStatus.Sold);
        var b = Listing("TCK-COMBO-B", ListingStatus.Sold);
        var unsold = Listing("TCK-COMBO-C", ListingStatus.Verified);
        var order = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = a.Id, BundleId = bundleId, BuyerId = Guid.NewGuid(), SellerId = seller.Id,
            Status = status, OriginalTicketPrice = 1_200_000m, NetSellerPayout = 1_140_000m, SellerFee = 60_000m,
            BuyerFee = 60_000m, TotalBuyerPaid = 1_260_000m, InSettlementBuffer = buffer,
            UnlockAt = DateTimeOffset.UtcNow.AddHours(5), CreatedAt = DateTimeOffset.UtcNow
        };
        db.ResaleListings.AddRange(a, b, unsold);
        db.EscrowTransactions.Add(order);
        db.EscrowTransactionListings.AddRange(
            new EscrowTransactionListing { Id = Guid.NewGuid(), EscrowId = order.Id, ListingId = a.Id },
            new EscrowTransactionListing { Id = Guid.NewGuid(), EscrowId = order.Id, ListingId = b.Id });
        if (payout != null)
        {
            payout.EscrowId = order.Id;
            payout.SellerId = seller.Id;
            db.PayoutTransactions.Add(payout);
        }
        await db.SaveChangesAsync();
        return (db, seller, a, b, unsold, order);
    }

    private static async Task<List<SellerListingDto>> Listings(TicketShieldDbContext db, ShadowUser seller) =>
        (await new GetSellerListingsQueryHandler(db, new MockCurrentUserService(seller.Id))
            .Handle(new GetSellerListingsQuery(), CancellationToken.None)).Data!;

    [Theory]
    [InlineData(EscrowStatus.Refunded, false, 0, 1_260_000, 1_140_000)]
    [InlineData(EscrowStatus.Refunded, true, 210_000, 210_000, 190_000)]
    [InlineData(EscrowStatus.RefundQueued, true, 210_000, 0, 0)]
    [InlineData(EscrowStatus.Disputed, false, 0, 0, 0)]
    public async Task Buyer_refunds_use_actual_completed_amount_and_split_combo_shares(
        EscrowStatus status, bool approvedDispute, int refund, int expectedTotal, int expectedSellerTotal)
    {
        var (db, seller, a, b, unsold, order) = await SeedCombo(status);
        if (approvedDispute)
        {
            db.Disputes.Add(new Dispute
            {
                Id = Guid.NewGuid(), EscrowId = order.Id, BuyerId = order.BuyerId,
                DisputeCode = "DP-REFUND", Status = DisputeStatus.Resolved,
                Resolution = DisputeResolution.RefundBuyer, RefundAmount = refund
            });
            await db.SaveChangesAsync();
        }

        var rows = await Listings(db, seller);
        Assert.Equal(expectedTotal / 2m, rows.Single(row => row.ListingId == a.Id).BuyerRefundAmount);
        Assert.Equal(expectedTotal / 2m, rows.Single(row => row.ListingId == b.Id).BuyerRefundAmount);
        Assert.Equal(0m, rows.Single(row => row.ListingId == unsold.Id).BuyerRefundAmount);
        Assert.Equal(expectedTotal, rows.Sum(row => row.BuyerRefundAmount));
        Assert.Equal(expectedSellerTotal / 2m, rows.Single(row => row.ListingId == a.Id).SellerRefundAmount);
        Assert.Equal(expectedSellerTotal / 2m, rows.Single(row => row.ListingId == b.Id).SellerRefundAmount);
        Assert.Equal(0m, rows.Single(row => row.ListingId == unsold.Id).SellerRefundAmount);
        Assert.Equal(expectedSellerTotal, rows.Sum(row => row.SellerRefundAmount));
    }

    [Fact]
    public async Task Seller_refund_uses_recorded_partial_payout_to_preserve_rounding()
    {
        var payout = new PayoutTransaction
        {
            Id = Guid.NewGuid(), PayoutCode = "PO-PARTIAL", Amount = 570_000m, Status = PayoutStatus.Pending
        };
        var (db, seller, _, _, _, order) = await SeedCombo(EscrowStatus.Refunded, payout);
        db.Disputes.Add(new Dispute
        {
            Id = Guid.NewGuid(), EscrowId = order.Id, BuyerId = order.BuyerId,
            DisputeCode = "DP-PARTIAL", Status = DisputeStatus.Resolved,
            Resolution = DisputeResolution.RefundBuyer, RefundAmount = 630_001m
        });
        await db.SaveChangesAsync();

        var rows = await Listings(db, seller);
        Assert.Equal(570_000m, rows.Sum(row => row.SellerRefundAmount));
    }

    [Fact]
    public async Task Unsold_combo_ticket_shows_no_money()
    {
        var (db, seller, a, b, unsold, _) = await SeedCombo(EscrowStatus.Locked, buffer: true);

        var rows = await Listings(db, seller);

        var open = rows.Single(r => r.ListingId == unsold.Id);
        Assert.Null(open.EscrowStatus);
        Assert.Null(open.NetSellerPayout);
        Assert.Null(open.TotalBuyerPaid);
        Assert.False(open.InSettlementBuffer);

        var sold = rows.Single(r => r.ListingId == b.Id);
        Assert.Equal(570_000m, sold.NetSellerPayout);
        Assert.True(sold.InSettlementBuffer);
        Assert.False(sold.PayoutRetrying);
    }

    [Fact]
    public async Task Unpaid_hold_gives_a_status_but_no_money()
    {
        var (db, seller, a, _, _, _) = await SeedCombo(EscrowStatus.Pending);

        var row = (await Listings(db, seller)).Single(r => r.ListingId == a.Id);

        Assert.Equal(nameof(EscrowStatus.Pending), row.EscrowStatus);
        Assert.Null(row.NetSellerPayout);
        Assert.False(row.InSettlementBuffer);
    }

    [Fact]
    public async Task Failed_payout_shows_retrying_with_the_reason_instead_of_a_countdown()
    {
        var payout = new PayoutTransaction
        {
            Id = Guid.NewGuid(), PayoutCode = "PO-TEST0001", Amount = 1_140_000m, Status = PayoutStatus.Failed,
            LastErrorMessage = "Account number not found"
        };
        var (db, seller, a, _, _, _) = await SeedCombo(EscrowStatus.Locked, payout, buffer: true);

        var row = (await Listings(db, seller)).Single(r => r.ListingId == a.Id);

        Assert.True(row.PayoutRetrying);
        Assert.Equal("Account number not found", row.PayoutErrorMessage);
        Assert.False(row.InSettlementBuffer);
        Assert.Null(row.PayoutAmount);
    }

    [Fact]
    public async Task Paid_out_amount_is_what_the_bank_sent_not_the_sale_price()
    {
        // A dispute lowered the payout: the bank sent 1,000,000 for both tickets, so 500,000 each.
        var payout = new PayoutTransaction
        {
            Id = Guid.NewGuid(), PayoutCode = "PO-TEST0002", Amount = 1_000_000m, Status = PayoutStatus.Success,
            ProcessedAt = DateTimeOffset.UtcNow
        };
        var (db, seller, a, _, _, _) = await SeedCombo(EscrowStatus.Released, payout);

        var row = (await Listings(db, seller)).Single(r => r.ListingId == a.Id);

        Assert.Equal(500_000m, row.PayoutAmount);
        Assert.False(row.PayoutRetrying);
    }
}
