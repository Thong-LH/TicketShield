using Microsoft.EntityFrameworkCore;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Events.Commands.CancelEvent;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Entities;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Persistence.Resale;
using TicketShield.Infrastructure.Services;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using Microsoft.Extensions.Hosting;
using System.Text.Json;
using TicketShield.Application.Resale;
using Xunit;

namespace TicketShield.Resale.Tests;

// Regression expectations: these tests must pass once cancellation is safe to race and retry.
public class CancelEventReproductionTests(CancellationDatabaseFixture fixture) : IClassFixture<CancellationDatabaseFixture>
{
    [Fact]
    public async Task Cancellation_while_organizer_transfer_is_in_flight_must_not_leave_a_payable_order()
    {
        var options = fixture.Options;
        var (paymentDb, listing, escrow) = CreateTestFixture(options);
        await using var paymentContext = paymentDb;
        var enteredTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var verification = new Mock<ITicketVerificationService>();
        verification.Setup(v => v.TransferOwnershipByListingId(
                listing.Id, escrow.BuyerId, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                enteredTransfer.SetResult();
                await finishTransfer.Task.WaitAsync(TimeSpan.FromSeconds(15));
                return new TransferOwnershipResponse
                {
                    Outcome = TransferOutcome.Transferred,
                    NewTicket = new TicketSnapshot { Ticket = new TicketReference { TicketCode = "BUYER-NEW-CODE" } }
                };
            });

        var payment = new ProcessSePayWebhookCommandHandler(paymentDb, ticketVerificationService: verification.Object)
            .Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
            {
                Content = escrow.PaymentReference!, TransferType = "in",
                TransferAmount = escrow.TotalBuyerPaid, ReferenceCode = "FT-CANCEL-RACE"
            }), CancellationToken.None);

        await enteredTransfer.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await using var cancelDb = new TicketShieldDbContext(options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellation = new CancelEventCommandHandler(cancelDb).Handle(
            new CancelEventCommand { EventId = listing.EventId }, timeout.Token);
        try
        {
            // Cancellation persists the event flag, then waits for the payment's advisory lock.
            await using var observer = new TicketShieldDbContext(options);
            while ((await observer.Events.AsNoTracking().SingleAsync(e => e.Id == listing.EventId)).Status != "CANCELLED")
            {
                await Task.Delay(10, timeout.Token);
            }
            Assert.False(cancellation.IsCompleted);
        }
        finally
        {
            finishTransfer.TrySetResult();
            await payment;
            await cancellation;
        }
        var cancelled = await cancellation;
        Assert.True(cancelled.Success);
        Assert.Single(cancelled.Data!.RefundedOrders);

        await using var readDb = new TicketShieldDbContext(options);
        var order = await readDb.EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == escrow.Id);
        Assert.Equal("CANCELLED", (await readDb.Events.AsNoTracking().SingleAsync(e => e.Id == listing.EventId)).Status);
        Assert.Equal(EscrowStatus.RefundQueued, order.Status);
        Assert.False(order.InSettlementBuffer);
    }

    [Fact]
    public async Task Repeating_event_cancellation_must_retry_an_organizer_unlock_that_failed()
    {
        var options = fixture.Options;
        var (db, listing, _) = CreateTestFixture(options, listingStatus: ListingStatus.Verified);
        await using var seedDb = db;
        var verification = new Mock<ITicketVerificationService>();
        verification.SetupSequence(v => v.CancelByListingId(
                It.IsAny<string>(), listing.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Organizer unavailable before unlock was recorded"))
            .Returns(Task.CompletedTask);

        await using (var firstDb = new TicketShieldDbContext(options))
        {
            var first = await new CancelEventCommandHandler(firstDb, verification.Object).Handle(
                new CancelEventCommand { EventId = listing.EventId }, CancellationToken.None);
            Assert.Contains(listing.OriginalTicketCode, first.Data!.OrganizerFailures);
        }
        await using (var retryDb = new TicketShieldDbContext(options))
        {
            var retry = await new CancelEventCommandHandler(retryDb, verification.Object).Handle(
                new CancelEventCommand { EventId = listing.EventId }, CancellationToken.None);
            Assert.True(retry.Data!.WasAlreadyCancelled);
        }

        verification.Verify(v => v.CancelByListingId(
            It.IsAny<string>(), listing.Id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Event_cancellation_closes_a_published_workflow_and_can_be_repeated(bool previouslyRejected)
    {
        var (db, listing, _) = CreateTestFixture(fixture.Options, ListingStatus.Verified);
        await using var context = db;
        var seller = listing.SellerId.ToString("D");
        var session = new CoreSession
        {
            Id = Guid.NewGuid().ToString("D"), Seller = seller,
            ListingId = listing.Id, TicketCode = listing.OriginalTicketCode, State = "Published"
        };
        db.CoreResaleRecords.AddRange(
            new CoreResaleRow { Id = "session:" + session.Id, Json = JsonSerializer.Serialize(session) },
            new CoreResaleRow { Id = $"listing:{listing.Id:D}", Json = JsonSerializer.Serialize(new { VerificationId = session.Id, Seller = seller }) });
        await db.SaveChangesAsync();
        var gateway = new Mock<IOrganizerGateway>(MockBehavior.Strict);
        gateway.Setup(g => g.Close(It.IsAny<CloseVerificationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VerificationView
            {
                Verification = new VerificationReference { VerificationId = session.Id, RequesterRef = seller },
                State = VerificationState.Closed
            });

        if (previouslyRejected)
        {
            // Reproduce an operation rejected by the old guard, before the event flag was persisted.
            listing.ListingStatus = ListingStatus.Cancelled;
            await db.SaveChangesAsync();
            var oldVerification = new TicketVerificationService(db, gateway.Object,
                new OrganizerConnectionOptions { HmacKey = "cancellation-test-key" }, TimeProvider.System,
                Mock.Of<ISystemSettingRepository>(), Mock.Of<IHostEnvironment>());
            await Assert.ThrowsAsync<ResaleWorkflowException>(() => oldVerification.CancelByListingId(
                seller, listing.Id, listing.Id.ToString("D"), CancellationToken.None));
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var cancelDb = new TicketShieldDbContext(fixture.Options);
            var verification = new TicketVerificationService(cancelDb, gateway.Object,
                new OrganizerConnectionOptions { HmacKey = "cancellation-test-key" }, TimeProvider.System,
                Mock.Of<ISystemSettingRepository>(), Mock.Of<IHostEnvironment>());
            var result = await new CancelEventCommandHandler(cancelDb, verification).Handle(
                new CancelEventCommand { EventId = listing.EventId }, CancellationToken.None);
            Assert.Empty(result.Data!.OrganizerFailures);
            Assert.Equal(attempt == 0 && !previouslyRejected ? 1 : 0, result.Data.UnlistedListings);
        }

        await using var readDb = new TicketShieldDbContext(fixture.Options);
        var closed = await readDb.ReadCoreResaleRecordAsync<CoreSession>("session:" + session.Id);
        Assert.Equal("Closed", closed!.State);
        gateway.Verify(g => g.Close(It.IsAny<CloseVerificationRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Payment_after_event_flag_is_cancelled_refunds_without_transferring_or_relisting()
    {
        var (db, listing, escrow) = CreateTestFixture(fixture.Options);
        await using var context = db;
        listing.Event.Status = "CANCELLED";
        await db.SaveChangesAsync();
        var verification = new Mock<ITicketVerificationService>(MockBehavior.Strict);
        var result = await new ProcessSePayWebhookCommandHandler(db, ticketVerificationService: verification.Object)
            .Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
            {
                Content = escrow.PaymentReference!, TransferType = "in", TransferAmount = escrow.TotalBuyerPaid,
                ReferenceCode = "FT" + escrow.PaymentReference
            }), CancellationToken.None);
        Assert.True(result.Success);
        await using var readDb = new TicketShieldDbContext(fixture.Options);
        Assert.Equal(EscrowStatus.RefundQueued,
            (await readDb.EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == escrow.Id)).Status);
        Assert.Equal(ListingStatus.Cancelled,
            (await readDb.ResaleListings.AsNoTracking().SingleAsync(l => l.Id == listing.Id)).ListingStatus);
        verification.VerifyNoOtherCalls();
    }
    private static (TicketShieldDbContext dbContext, ResaleListing listing, EscrowTransaction escrow) CreateTestFixture(
        DbContextOptions<TicketShieldDbContext> options,
        ListingStatus listingStatus = ListingStatus.Transacting)
    {
        var context = new TicketShieldDbContext(options);
        var paymentReference = "TS" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var totalBuyerPaid = 550_000m;
        var escrowStatus = EscrowStatus.Pending;

        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "seller@test.com", FullName = "Seller User" };
        var buyer = new ShadowUser { Id = Guid.NewGuid(), Email = "buyer@test.com", FullName = "Buyer User" };
        var organizer = new Organizer
        {
            Id = Guid.NewGuid(),
            Name = "Test Organizer",
            OfficialEmail = $"organizer-{Guid.NewGuid():N}@test.com"
        };
        var testEvent = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = organizer.Id,
            Name = "Test Concert",
            Venue = "Test Venue",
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
            OriginalPrice = 500_000m,
            Event = testEvent
        };

        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            TicketCode = "TCK12345",
            EventId = testEvent.Id,
            TierId = tier.Id,
            CurrentOwnerId = seller.Id,
            OriginalPrice = 500_000m,
            Status = TicketStatus.LockedForResale,
            Event = testEvent,
            Tier = tier
        };

        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = tier.Id,
            SellerId = seller.Id,
            TicketId = ticket.Id,
            Ticket = ticket,
            OriginalTicketCode = "TCK12345",
            OriginalPrice = 500_000m,
            ResalePrice = 500_000m,
            ListingStatus = listingStatus,
            Event = testEvent,
            Tier = tier
        };

        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listing.Id,
            BuyerId = buyer.Id,
            SellerId = seller.Id,
            OriginalTicketPrice = 500_000m,
            BuyerFee = 50_000m,
            SellerFee = 25_000m,
            TotalBuyerPaid = totalBuyerPaid,
            NetSellerPayout = 475_000m,
            PaymentReference = paymentReference,
            Status = escrowStatus,
            UnlockAt = DateTimeOffset.UtcNow.AddMinutes(10)
        };

        listing.EscrowTransaction = escrow;

        context.Organizers.Add(organizer);
        context.Events.Add(testEvent);
        context.TicketTiers.Add(tier);
        context.ShadowUsers.AddRange(seller, buyer);
        context.Tickets.Add(ticket);
        context.ResaleListings.Add(listing);
        context.EscrowTransactions.Add(escrow);
        context.SaveChanges();

        return (context, listing, escrow);
    }

}

public sealed class CancellationDatabaseFixture : IAsyncLifetime
{
    private readonly PostgresCluster cluster = new();
    public DbContextOptions<TicketShieldDbContext> Options { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await cluster.Start();
        Options = new DbContextOptionsBuilder<TicketShieldDbContext>().UseNpgsql(cluster.CoreConnection).Options;
        await using var db = new TicketShieldDbContext(Options);
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await cluster.DisposeAsync();
}
