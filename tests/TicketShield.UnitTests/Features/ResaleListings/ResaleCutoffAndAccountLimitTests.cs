using System.Text.Json;
using Google.Protobuf;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using MockOrganizer.API.AntiBotScoring;
using MockOrganizer.API.Controllers;
using MockOrganizer.API.Data;
using MockOrganizer.API.Entities;
using MockOrganizer.API.Models;
using MockOrganizer.API.Resale;
using MockOrganizer.API.Services;
using Moq;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Services;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Admin.FeeSettings.Models;
using TicketShield.Application.Resale;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Persistence.Resale;
using TicketShield.Infrastructure.Services;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

public class ResaleCutoffAndAccountLimitTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task Publish_WhenEventIsWithin2HoursCutoff_ThrowsEventNotAvailable_EvenIfResaleDeadlineStillInFuture()
    {
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("D"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new TicketShieldDbContext(options);

        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = org.Id,
            Name = "Soon Show",
            Venue = "Arena",
            ExternalEventId = "EXT-SOON",
            Status = "UPCOMING",
            EventStartAt = now.AddMinutes(90), // < 2h cutoff (BR-L04)
            EventEndAt = now.AddHours(4),
            ResaleDeadline = now.AddHours(1), // mistakenly still in future
            Organizer = org
        };
        var tier = new TicketShield.Domain.Entities.TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = ev.Id,
            TierName = "VIP",
            OriginalPrice = 500_000m,
            Event = ev
        };
        var sellerId = Guid.NewGuid();
        var seller = new ShadowUser
        {
            Id = sellerId,
            Email = "seller@test.com",
            FullName = "Seller",
            IsActive = true,
            PayoutBankCode = "VCB",
            PayoutAccountNumber = "1234567890",
            PayoutAccountName = "SELLER"
        };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.Add(seller);

        var verificationId = Guid.NewGuid().ToString("D");
        var receipt = new VerificationReceipt
        {
            ResaleLock = new LockReference { LockId = "lock-1", Generation = 1 },
            Ticket = new TicketSnapshot
            {
                Ticket = new TicketReference { OrganizerId = org.Id.ToString("D"), TicketCode = "TCK-SOON-1" },
                ExternalEventId = "EXT-SOON",
                SeatZone = "VIP",
                OriginalPrice = 500_000
            }
        };
        var session = new CoreSession
        {
            Id = verificationId,
            Seller = sellerId.ToString("D"),
            TicketCode = "TCK-SOON-1",
            OrganizerId = org.Id.ToString("D"),
            State = "Verified",
            ReceiptJson = JsonFormatter.Default.Format(receipt),
            UpdatedAt = now.AddMinutes(-2)
        };
        db.CoreResaleRecords.Add(new CoreResaleRow
        {
            Id = "session:" + verificationId,
            Json = JsonSerializer.Serialize(session)
        });
        await db.SaveChangesAsync();

        var gateway = new Mock<IOrganizerGateway>();
        gateway.Setup(g => g.Lock(It.IsAny<GetResaleLockRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResaleLockView
            {
                ResaleLock = new LockReference { LockId = "lock-1", Generation = 1 },
                Verification = new VerificationReference { VerificationId = verificationId, RequesterRef = sellerId.ToString("D") },
                Ticket = new TicketReference { OrganizerId = org.Id.ToString("D"), TicketCode = "TCK-SOON-1" },
                State = LockState.Held
            });

        var settings = new Mock<ISystemSettingRepository>();
        settings.Setup(s => s.GetResaleFeeConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResaleFeeConfig { MinimumSellerFee = 10_000m });

        var service = new TicketVerificationService(
            db,
            gateway.Object,
            new OrganizerConnectionOptions
            {
                Enabled = true,
                Address = "http://localhost:5001",
                ApiKey = new string('k', 32),
                HmacKey = new string('h', 32),
                OrganizerId = org.Id.ToString("D"),
                DeadlineSeconds = 15
            },
            new FixedClock(now),
            settings.Object,
            Mock.Of<IHostEnvironment>());

        var ex = await Assert.ThrowsAsync<ResaleWorkflowException>(() =>
            service.Publish(
                sellerId.ToString("D"),
                Guid.NewGuid().ToString("D"),
                new PublishBody(verificationId, 500_000L, false),
                CancellationToken.None));

        Assert.Equal("EVENT_NOT_AVAILABLE", ex.Code);
    }

    [Fact]
    public async Task StorefrontCheckout_EnforcesMax4TicketsPerAccountPerEvent_AndAllowsSeparateEvents()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new OrganizerDbContext(new DbContextOptionsBuilder<OrganizerDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();

        var event1Tier = new MockOrganizer.API.Entities.TicketTier { Id = Guid.NewGuid(), EventId = "ev-1", TierName = "VIP", Price = 500_000, TotalQuantity = 50, AvailableQuantity = 50 };
        var event2Tier = new MockOrganizer.API.Entities.TicketTier { Id = Guid.NewGuid(), EventId = "ev-2", TierName = "VIP", Price = 500_000, TotalQuantity = 50, AvailableQuantity = 50 };
        db.TicketTiers.AddRange(event1Tier, event2Tier);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var clock = new FixedClock(now);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SessionToken:SecretKey"] = "SecretKey_AccountLimit_Test_Key_12345!" })
            .Build();
        var tokens = new MockOrganizer.API.Services.SessionTokenService(config, clock);
        var telemetry = new Mock<IServerTransactionTelemetryService>();
        telemetry.Setup(t => t.MeasureAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTransactionTelemetryResult(10.0, 0, now.AddSeconds(-10), now, 0.2, true));

        var controller = new OrdersController(
            db,
            telemetry.Object,
            tokens,
            new ReplayGuardService(tokens, clock: clock),
            NullLogger<OrdersController>.Instance,
            resaleOptions: new ResaleOptions { MaxTicketsPerAccountPerEvent = 4 },
            clock: clock);

        CheckoutRequest BuildRequest(Guid tierId, int qty)
        {
            var issued = tokens.GenerateSessionTokenWithNonce(tierId, now, 300);
            return new CheckoutRequest
            {
                TierId = tierId,
                Quantity = qty,
                BuyerEmail = "fan@test.com",
                SessionToken = issued.Token,
                Telemetry = new ClientTelemetryDto
                {
                    IsWebdriver = 0,
                    ActionIntervalStdDev = 210f,
                    DeviceFingerprint = "a1b2c3d4e5f67890abcdef1234567890",
                    Nonce = issued.Nonce,
                    ClientTimestamp = now.ToUnixTimeMilliseconds()
                }
            };
        }

        // 1. Single request > 4 tickets -> 400 BadRequest
        var overResult = await controller.Checkout(BuildRequest(event1Tier.Id, 5), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(overResult);

        // 2. First purchase: 3 tickets on ev-1 -> 200 OK
        var okResult = await controller.Checkout(BuildRequest(event1Tier.Id, 3), CancellationToken.None);
        Assert.IsType<OkObjectResult>(okResult);

        // 3. Second purchase: +2 tickets on ev-1 (total 5 > 4) -> 409 Conflict
        var conflictResult = await controller.Checkout(BuildRequest(event1Tier.Id, 2), CancellationToken.None);
        Assert.IsType<ConflictObjectResult>(conflictResult);

        // 4. Separate event ev-2: 4 tickets -> 200 OK
        var ev2Result = await controller.Checkout(BuildRequest(event2Tier.Id, 4), CancellationToken.None);
        Assert.IsType<OkObjectResult>(ev2Result);
    }

    [Fact]
    public void AntiBotIntegrityGuard_MultiAccountSameDeviceCluster_ForcesChallenge_WhileSingleNormalUserStaysAllow()
    {
        var opts = new TicketShield.AntiBot.Gateway.Models.AntiBotScoringOptions { AllowThreshold = 0.40f, BlockThreshold = 0.70f };
        var lowScore = new TicketShield.AntiBot.Gateway.Models.AntiBotScoreResponse { RiskScore = 0.12f, Decision = "Allow", Details = "ONNX" };

        var multiAccountDevice = new BotRiskVectorV2
        {
            TimeToCheckout = 8.0f,
            ActionIntervalStdDev = 280.0f,
            DeviceAccountOverlap = 3.0f,
            ConcurrentHold = 2.0f
        };
        var normalHuman = new BotRiskVectorV2
        {
            TimeToCheckout = 8.0f,
            ActionIntervalStdDev = 280.0f,
            DeviceAccountOverlap = 1.0f,
            ConcurrentHold = 1.0f
        };

        var multiResult = TicketShield.AntiBot.Gateway.Services.AntiBotGuardService.ApplyDeterministicIntegrityGuard(lowScore, multiAccountDevice, opts);
        var humanResult = TicketShield.AntiBot.Gateway.Services.AntiBotGuardService.ApplyDeterministicIntegrityGuard(lowScore, normalHuman, opts);

        Assert.Equal("Challenge", multiResult.Decision);
        Assert.Contains("cluster_velocity", multiResult.Details);
        Assert.Equal("Allow", humanResult.Decision);
    }
}
