using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.FeeSettings.Models;
using TicketShield.Application.Features.ResaleListings.Commands.HoldListingForPurchase;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Application.Features.ResaleListings.Commands.ReleaseListingHold;
using TicketShield.Application.Features.ResaleListings.Commands.SimulatePaymentSuccess;
using TicketShield.Application.Features.ResaleListings.Queries.GetPaymentStatus;
using TicketShield.Contracts.Events;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Messaging.Consumers;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;
using CoreEvent = TicketShield.Domain.Entities.Event;

namespace TicketShield.UnitTests.Features.ResaleListings;

public class FlexibleBundleParallelHoldTests
{
    private sealed class MockCurrentUserService(Guid? userId, string email = "buyer@ticketshield.vn") : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Email { get; } = email;
        public string? Role => "User";
        public bool IsAuthenticated => UserId.HasValue;
    }

    private sealed class MockFeeCalculator : IResaleFeeCalculator
    {
        public Task<ResaleFeeCalculationResult> CalculateFeeAsync(decimal resalePrice, bool isPrivate, CancellationToken ct = default)
        {
            var buyerFee = Math.Round(resalePrice * 0.05m, 0);
            var sellerFee = Math.Round(resalePrice * 0.03m, 0);
            return Task.FromResult(new ResaleFeeCalculationResult
            {
                OriginalPrice = resalePrice,
                BuyerFee = buyerFee,
                SellerFee = sellerFee,
                TotalBuyerPaid = resalePrice + buyerFee,
                NetSellerPayout = resalePrice - sellerFee
            });
        }

        public void InvalidateCache() { }
    }

    private static (TicketShieldDbContext db, ServiceProvider sp, CoreEvent ev, TicketTier tier, ShadowUser seller, ShadowUser buyer1, ShadowUser buyer2)
        CreateScenarioContext()
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<TicketShieldDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<ITicketShieldDbContext>(p => p.GetRequiredService<TicketShieldDbContext>());
        var sp = services.BuildServiceProvider();
        var db = sp.GetRequiredService<TicketShieldDbContext>();

        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.vn" };
        var ev = new CoreEvent
        {
            Id = Guid.NewGuid(),
            OrganizerId = org.Id,
            Name = "Parallel Bundle Concert",
            Venue = "Hanoi",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(10),
            EventEndAt = DateTimeOffset.UtcNow.AddDays(10).AddHours(3),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(9),
            Organizer = org
        };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "GA", OriginalPrice = 1_000_000m, Event = ev };
        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "seller@ts.vn", FullName = "Seller" };
        var buyer1 = new ShadowUser { Id = Guid.NewGuid(), Email = "b1@ts.vn", FullName = "Buyer 1" };
        var buyer2 = new ShadowUser { Id = Guid.NewGuid(), Email = "b2@ts.vn", FullName = "Buyer 2" };

        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(seller, buyer1, buyer2);
        db.SaveChanges();

        return (db, sp, ev, tier, seller, buyer1, buyer2);
    }

    private static List<ResaleListing> SeedFlexibleBundle(
        TicketShieldDbContext db, CoreEvent ev, TicketTier tier, Guid sellerId, int count = 3)
    {
        var bundleId = Guid.NewGuid();
        var listings = new List<ResaleListing>();
        for (int i = 1; i <= count; i++)
        {
            var ticket = new Ticket
            {
                Id = Guid.NewGuid(),
                EventId = ev.Id,
                TierId = tier.Id,
                CurrentOwnerId = sellerId,
                TicketCode = $"ORIG-FLEX-{i:00}",
                OriginalPrice = 1_000_000m,
                Status = TicketStatus.LockedForResale
            };
            var listing = new ResaleListing
            {
                Id = Guid.NewGuid(),
                EventId = ev.Id,
                TierId = tier.Id,
                SellerId = sellerId,
                TicketId = ticket.Id,
                Ticket = ticket,
                OriginalTicketCode = ticket.TicketCode,
                OriginalPrice = 1_000_000m,
                ResalePrice = 1_000_000m,
                ListingStatus = ListingStatus.Verified,
                BundleId = bundleId,
                BundleTotalTickets = count,
                IsBundleAllOrNothing = false,
                OrganizerVerificationId = $"ver-{i}",
                OrganizerLockId = $"lock-{i}",
                OrganizerLockGeneration = 1,
                Event = ev,
                Tier = tier,
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            };
            db.Tickets.Add(ticket);
            db.ResaleListings.Add(listing);
            listings.Add(listing);
        }
        db.SaveChanges();
        return listings;
    }

    [Fact]
    public async Task ParallelHold_RoutingTicketOutsideSelection_UsesSelectedTicketThroughoutCheckout()
    {
        var (db, _, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var tickets = SeedFlexibleBundle(db, ev, tier, seller.Id);
        var route = tickets[0].Id;
        var selected = tickets[1].Id;
        var buyer = new MockCurrentUserService(buyer1.Id);
        var scheduler = new Mock<IMessageSchedulerService>();
        var handler = new HoldListingForPurchaseCommandHandler(db, new MockFeeCalculator(), buyer, messageSchedulerService: scheduler.Object);
        var hold = await handler.Handle(new HoldListingForPurchaseCommand(route, selectedListingIds: [selected]), default);

        Assert.Equal(selected, hold.Data.ListingId);
        scheduler.Verify(s => s.ScheduleHoldExpiryAsync(hold.Data.EscrowId, selected, hold.Data.UnlockAt, default), Times.Once);
        Assert.Equal(selected, (await db.EscrowTransactions.SingleAsync()).ListingId);
        Assert.Equal(selected, (await db.EscrowTransactionListings.SingleAsync()).ListingId);
        var status = new GetPaymentStatusQueryHandler(db, buyer);
        await Assert.ThrowsAsync<NotFoundException>(() => status.Handle(new GetPaymentStatusQuery(route), default));

        var otherBuyer = new HoldListingForPurchaseCommandHandler(db, new MockFeeCalculator(), new MockCurrentUserService(buyer2.Id));
        var otherHold = await otherBuyer.Handle(new HoldListingForPurchaseCommand(route), default);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => status.Handle(new GetPaymentStatusQuery(route), default));

        var renewed = await handler.Handle(new HoldListingForPurchaseCommand(route, selectedListingIds: [tickets[2].Id]), default);
        Assert.Equal(hold.Data.EscrowId, renewed.Data.EscrowId);
        Assert.Equal(tickets[2].Id, renewed.Data.ListingId);
        Assert.Equal(ListingStatus.Verified, tickets[1].ListingStatus);
        var release = await new ReleaseListingHoldCommandHandler(db, buyer)
            .Handle(new ReleaseListingHoldCommand(renewed.Data.ListingId), default);
        Assert.Equal(nameof(ListingStatus.Verified), release.Data.ListingStatus);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(otherHold.Data.EscrowId))!.Status);
    }

    [Fact]
    public async Task ParallelHold_OldOrderWithMismatchedAnchor_OnlyMatchesItsLinkedTicket()
    {
        var (db, _, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var tickets = SeedFlexibleBundle(db, ev, tier, seller.Id);
        var unselected = tickets[0];
        var selected = tickets[1];
        selected.ListingStatus = ListingStatus.Transacting;
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = unselected.Id, BundleId = selected.BundleId,
            BuyerId = buyer1.Id, SellerId = seller.Id, PaymentReference = "TSHISTORY",
            Status = EscrowStatus.Pending, UnlockAt = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        db.EscrowTransactions.Add(escrow);
        db.EscrowTransactionListings.Add(new EscrowTransactionListing { EscrowId = escrow.Id, ListingId = selected.Id });
        await db.SaveChangesAsync();
        var buyer = new MockCurrentUserService(buyer1.Id);
        var status = new GetPaymentStatusQueryHandler(db, buyer);
        var result = await status.Handle(new GetPaymentStatusQuery(selected.Id), default);
        Assert.Equal(selected.Id, result.Data.ListingId);
        Assert.Equal(nameof(ListingStatus.Transacting), result.Data.ListingStatus);
        await Assert.ThrowsAsync<NotFoundException>(() => status.Handle(new GetPaymentStatusQuery(unselected.Id), default));
        var mediator = new Mock<MediatR.IMediator>(MockBehavior.Strict);
        var simulator = new SimulatePaymentSuccessCommandHandler(db, mediator.Object, buyer);
        await Assert.ThrowsAsync<BadRequestException>(() => simulator.Handle(new SimulatePaymentSuccessCommand(unselected.Id), default));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => new ReleaseListingHoldCommandHandler(db, buyer)
            .Handle(new ReleaseListingHoldCommand(unselected.Id), default));
        var other = new HoldListingForPurchaseCommandHandler(db, new MockFeeCalculator(), new MockCurrentUserService(buyer2.Id));
        var otherHold = await other.Handle(new HoldListingForPurchaseCommand(unselected.Id), default);
        Assert.NotEqual(escrow.Id, otherHold.Data.EscrowId);
    }

    [Fact]
    public async Task ParallelHold_LegacyWholeBundleWithoutLinks_ProtectsAndReleasesAllTickets()
    {
        var (db, _, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var tickets = SeedFlexibleBundle(db, ev, tier, seller.Id);
        foreach (var ticket in tickets)
            ticket.ListingStatus = ListingStatus.Transacting;
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = tickets[0].Id, BundleId = tickets[0].BundleId,
            BuyerId = buyer1.Id, SellerId = seller.Id, PaymentReference = "TSLEGACY",
            Status = EscrowStatus.Pending, UnlockAt = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        db.EscrowTransactions.Add(escrow);
        await db.SaveChangesAsync();
        var buyer = new MockCurrentUserService(buyer1.Id);
        var result = await new GetPaymentStatusQueryHandler(db, buyer).Handle(new GetPaymentStatusQuery(tickets[1].Id), default);
        Assert.Equal(escrow.Id, result.Data.EscrowId);
        var competing = new HoldListingForPurchaseCommandHandler(db, new MockFeeCalculator(), new MockCurrentUserService(buyer2.Id));
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => competing.Handle(new HoldListingForPurchaseCommand(tickets[1].Id), default));
        await new ReleaseListingHoldCommandHandler(db, buyer).Handle(new ReleaseListingHoldCommand(tickets[1].Id), default);
        Assert.Equal(EscrowStatus.Cancelled, escrow.Status);
        Assert.All(tickets, ticket => Assert.Equal(ListingStatus.Verified, ticket.ListingStatus));
    }

    [Fact]
    public async Task ParallelHold_OrderTransferCompleter_PreservesOtherBuyerActivePendingHold()
    {
        var (db, _, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var listings = SeedFlexibleBundle(db, ev, tier, seller.Id, 3);
        var fee = new MockFeeCalculator();

        var hold1 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer1.Id, buyer1.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[0].Id, selectedListingIds: new List<Guid> { listings[0].Id }), CancellationToken.None);
        var hold2 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer2.Id, buyer2.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[1].Id, selectedListingIds: new List<Guid> { listings[1].Id }), CancellationToken.None);

        var escrow1 = await db.EscrowTransactions.Include(e => e.Listing).ThenInclude(l => l.Event).Include(e => e.Buyer).Include(e => e.Seller)
            .FirstAsync(e => e.Id == hold1.Data.EscrowId);

        var completer = new OrderTransferCompleter(db);
        var issued = new List<IssuedTicket> { new(listings[0].Id, "NEW-CODE-1", "QR-1", null) };
        var released = await completer.PersistAsync(escrow1, new List<ResaleListing> { listings[0] }, issued, "BANK-1", CancellationToken.None);

        Assert.DoesNotContain(listings[1].Id, released);
        Assert.Equal(ListingStatus.Sold, (await db.ResaleListings.FindAsync(listings[0].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(listings[1].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(listings[2].Id))!.ListingStatus);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(hold2.Data.EscrowId))!.Status);
    }

    [Fact]
    public async Task ParallelHold_ReleaseListingHold_OnlyReleasesOwnEscrowListings()
    {
        var (db, _, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var listings = SeedFlexibleBundle(db, ev, tier, seller.Id, 3);
        var fee = new MockFeeCalculator();

        var hold1 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer1.Id, buyer1.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[0].Id, selectedListingIds: new List<Guid> { listings[0].Id }), CancellationToken.None);
        var hold2 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer2.Id, buyer2.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[1].Id, selectedListingIds: new List<Guid> { listings[1].Id }), CancellationToken.None);

        var rel = await new ReleaseListingHoldCommandHandler(db, new MockCurrentUserService(buyer1.Id, buyer1.Email))
            .Handle(new ReleaseListingHoldCommand(listings[0].Id), CancellationToken.None);

        Assert.True(rel.Success);
        Assert.Equal(EscrowStatus.Cancelled, (await db.EscrowTransactions.FindAsync(hold1.Data.EscrowId))!.Status);
        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(listings[0].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(listings[1].Id))!.ListingStatus);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(hold2.Data.EscrowId))!.Status);
    }

    [Fact]
    public async Task ParallelHold_ExpiredHoldReleaseWorker_ReleasesTicket2EvenWhenTicket1EscrowIsLocked()
    {
        var (db, sp, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var listings = SeedFlexibleBundle(db, ev, tier, seller.Id, 3);
        var bundleId = listings[0].BundleId!.Value;

        listings[0].ListingStatus = ListingStatus.Sold;
        listings[1].ListingStatus = ListingStatus.Transacting;

        var lockedEscrow1 = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listings[0].Id,
            BundleId = bundleId,
            BuyerId = buyer1.Id,
            SellerId = seller.Id,
            PaymentReference = "TSLOCKED01",
            Status = EscrowStatus.Locked,
            Listing = listings[0]
        };
        var expiredEscrow2 = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listings[1].Id,
            BundleId = bundleId,
            BuyerId = buyer2.Id,
            SellerId = seller.Id,
            PaymentReference = "TSEXPR002",
            Status = EscrowStatus.Pending,
            UnlockAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            Listing = listings[1]
        };

        db.EscrowTransactions.AddRange(lockedEscrow1, expiredEscrow2);
        db.EscrowTransactionListings.AddRange(
            new EscrowTransactionListing { EscrowId = lockedEscrow1.Id, ListingId = listings[0].Id },
            new EscrowTransactionListing { EscrowId = expiredEscrow2.Id, ListingId = listings[1].Id }
        );
        await db.SaveChangesAsync();

        var worker = new ExpiredHoldReleaseWorker(sp.GetRequiredService<IServiceScopeFactory>(), NullLogger<ExpiredHoldReleaseWorker>.Instance);
        var releasedCount = await worker.ReleaseExpiredHoldsAsync();

        db.ChangeTracker.Clear();
        Assert.Equal(1, releasedCount);
        Assert.Equal(EscrowStatus.Expired, (await db.EscrowTransactions.FindAsync(expiredEscrow2.Id))!.Status);
        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(listings[1].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Sold, (await db.ResaleListings.FindAsync(listings[0].Id))!.ListingStatus);
    }

    [Fact]
    public async Task ParallelHold_HoldExpiredConsumer_DoesNotReleaseOtherBuyerPendingTicket()
    {
        var (db, _, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var listings = SeedFlexibleBundle(db, ev, tier, seller.Id, 3);
        var fee = new MockFeeCalculator();

        var hold1 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer1.Id, buyer1.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[0].Id, selectedListingIds: new List<Guid> { listings[0].Id }), CancellationToken.None);
        var hold2 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer2.Id, buyer2.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[1].Id, selectedListingIds: new List<Guid> { listings[1].Id }), CancellationToken.None);

        var escrow1 = await db.EscrowTransactions.FindAsync(hold1.Data.EscrowId);
        escrow1!.UnlockAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        var msg = new Mock<IHoldExpiredEvent>();
        msg.Setup(m => m.EscrowId).Returns(hold1.Data.EscrowId);
        msg.Setup(m => m.ListingId).Returns(listings[0].Id);
        var ctx = new Mock<ConsumeContext<IHoldExpiredEvent>>();
        ctx.Setup(c => c.Message).Returns(msg.Object);
        ctx.Setup(c => c.CancellationToken).Returns(CancellationToken.None);

        await new HoldExpiredConsumer(db, NullLogger<HoldExpiredConsumer>.Instance).Consume(ctx.Object);

        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(listings[0].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(listings[1].Id))!.ListingStatus);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(hold2.Data.EscrowId))!.Status);
    }

    [Fact]
    public async Task ParallelHold_SameBuyerRenewsWithDifferentTicket_ReleasesPreviouslySelectedTicket()
    {
        var (db, _, ev, tier, seller, buyer1, _) = CreateScenarioContext();
        var listings = SeedFlexibleBundle(db, ev, tier, seller.Id, 3);
        var handler = new HoldListingForPurchaseCommandHandler(db, new MockFeeCalculator(), new MockCurrentUserService(buyer1.Id, buyer1.Email));

        await handler.Handle(new HoldListingForPurchaseCommand(listings[0].Id, selectedListingIds: new List<Guid> { listings[0].Id }), CancellationToken.None);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(listings[0].Id))!.ListingStatus);

        // Same buyer switches selection to ticket 2
        await handler.Handle(new HoldListingForPurchaseCommand(listings[2].Id, selectedListingIds: new List<Guid> { listings[2].Id }), CancellationToken.None);

        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(listings[0].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(listings[1].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(listings[2].Id))!.ListingStatus);
    }

    [Fact]
    public async Task ParallelHold_SagaCompensationOnEscrow1Failure_PreservesBuyer2Hold()
    {
        var (db, _, ev, tier, seller, buyer1, buyer2) = CreateScenarioContext();
        var listings = SeedFlexibleBundle(db, ev, tier, seller.Id, 3);
        var fee = new MockFeeCalculator();

        var hold1 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer1.Id, buyer1.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[0].Id, selectedListingIds: new List<Guid> { listings[0].Id }), CancellationToken.None);
        var hold2 = await new HoldListingForPurchaseCommandHandler(db, fee, new MockCurrentUserService(buyer2.Id, buyer2.Email))
            .Handle(new HoldListingForPurchaseCommand(listings[1].Id, selectedListingIds: new List<Guid> { listings[1].Id }), CancellationToken.None);

        var verifyMock = new Mock<ITicketVerificationService>();
        verifyMock
            .Setup(v => v.TransferOwnershipByListingId(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BusinessRuleViolationException("Organizer rejected transfer cleanly before mutation"));

        var webhookHandler = new ProcessSePayWebhookCommandHandler(db, ticketVerificationService: verifyMock.Object);
        var res = await webhookHandler.Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
        {
            Id = 1001,
            Gateway = "DEV_MOCK_SEPAY",
            TransactionDate = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
            Content = hold1.Data.PaymentReference,
            TransferType = "in",
            TransferAmount = hold1.Data.TotalBuyerPaid,
            ReferenceCode = "BANKFAIL01"
        })
        { IsSimulated = true }, CancellationToken.None);

        Assert.Equal(nameof(EscrowStatus.RefundQueued), res.Data.EscrowStatus);
        Assert.Equal(ListingStatus.Verified, (await db.ResaleListings.FindAsync(listings[0].Id))!.ListingStatus);
        Assert.Equal(ListingStatus.Transacting, (await db.ResaleListings.FindAsync(listings[1].Id))!.ListingStatus);
        Assert.Equal(EscrowStatus.Pending, (await db.EscrowTransactions.FindAsync(hold2.Data.EscrowId))!.Status);
    }

    [Fact]
    public async Task ParallelHold_GetPaymentStatus_ReturnsExactEscrowWhenSameBuyerHasMultipleOrdersInBundle()
    {
        var (db, _, ev, tier, seller, buyer1, _) = CreateScenarioContext();
        var listings = SeedFlexibleBundle(db, ev, tier, seller.Id, 3);
        var bundleId = listings[0].BundleId!.Value;

        var oldEscrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listings[0].Id,
            BundleId = bundleId,
            BuyerId = buyer1.Id,
            SellerId = seller.Id,
            PaymentReference = "TSFIRST001",
            Status = EscrowStatus.Locked,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-20)
        };
        var newerEscrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listings[1].Id,
            BundleId = bundleId,
            BuyerId = buyer1.Id,
            SellerId = seller.Id,
            PaymentReference = "TSSECOND02",
            Status = EscrowStatus.Pending,
            UnlockAt = DateTimeOffset.UtcNow.AddMinutes(8),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };

        db.EscrowTransactions.AddRange(oldEscrow, newerEscrow);
        db.EscrowTransactionListings.AddRange(
            new EscrowTransactionListing { EscrowId = oldEscrow.Id, ListingId = listings[0].Id },
            new EscrowTransactionListing { EscrowId = newerEscrow.Id, ListingId = listings[1].Id }
        );
        await db.SaveChangesAsync();

        var queryHandler = new GetPaymentStatusQueryHandler(db, new MockCurrentUserService(buyer1.Id, buyer1.Email));
        var firstStatus = await queryHandler.Handle(new GetPaymentStatusQuery(listings[0].Id), CancellationToken.None);

        Assert.Equal("TSFIRST001", firstStatus.Data.PaymentReference);
        Assert.Equal(nameof(EscrowStatus.Locked), firstStatus.Data.EscrowStatus);
    }
}
