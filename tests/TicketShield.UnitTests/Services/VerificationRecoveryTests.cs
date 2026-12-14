using System.Text.Json;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Hosting;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Resale;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Persistence.Resale;
using TicketShield.Infrastructure.Services;
using Xunit;

namespace TicketShield.UnitTests.Services;

public class VerificationRecoveryTests
{
    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private static TicketShieldDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("D"))
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new TicketShieldDbContext(options);
    }

    private static OrganizerConnectionOptions CreateOptions(int abandonedMinutes = 30) => new()
    {
        Enabled = true,
        Address = "http://localhost:5001",
        ApiKey = new string('k', 32),
        HmacKey = new string('h', 32),
        OrganizerId = Guid.NewGuid().ToString("D"),
        DeadlineSeconds = 15,
        AbandonedVerificationMinutes = abandonedMinutes
    };

    private static string SessionKey(string id) => "session:" + id;

    [Fact]
    public async Task GetActiveSessions_ReturnsOnlyOpenSessionsOwnedBySeller()
    {
        await using var db = CreateDb();
        var sellerA = Guid.NewGuid().ToString("D");
        var sellerB = Guid.NewGuid().ToString("D");
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = org.Id,
            Name = "Live Fest",
            Venue = "Stadium",
            ExternalEventId = "EXT-EV-1",
            MaxResaleMarkupPercentage = 10m,
            EventStartAt = now.AddDays(10),
            EventEndAt = now.AddDays(10).AddHours(3),
            ResaleDeadline = now.AddDays(9),
            Organizer = org
        };
        var tier = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = ev.Id,
            TierName = "VIP",
            OriginalPrice = 1_000_000m,
            Event = ev
        };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);

        var receipt = new VerificationReceipt
        {
            Ticket = new TicketSnapshot
            {
                Ticket = new TicketReference { OrganizerId = org.Id.ToString("D"), TicketCode = "TCK-001" },
                ExternalEventId = "EXT-EV-1",
                EventName = "Live Fest",
                SeatZone = "VIP",
                OriginalPrice = 1_000_000
            }
        };

        var verifiedId = Guid.NewGuid().ToString("D");
        var otpId = Guid.NewGuid().ToString("D");
        var closedId = Guid.NewGuid().ToString("D");
        var publishedId = Guid.NewGuid().ToString("D");
        var otherSellerId = Guid.NewGuid().ToString("D");

        var verifiedOlder = new CoreSession
        {
            Id = verifiedId,
            Seller = sellerA,
            TicketCode = "TCK-001",
            State = "Verified",
            ReceiptJson = JsonFormatter.Default.Format(receipt),
            UpdatedAt = now.AddMinutes(-10)
        };
        var otpNewer = new CoreSession
        {
            Id = otpId,
            Seller = sellerA,
            TicketCode = "TCK-002",
            State = "OtpReady",
            UpdatedAt = now.AddMinutes(-2)
        };
        var closedSession = new CoreSession
        {
            Id = closedId,
            Seller = sellerA,
            TicketCode = "TCK-003",
            State = "Closed",
            UpdatedAt = now
        };
        var publishedSession = new CoreSession
        {
            Id = publishedId,
            Seller = sellerA,
            TicketCode = "TCK-004",
            State = "Published",
            ListingId = Guid.NewGuid(),
            UpdatedAt = now
        };
        var otherSeller = new CoreSession
        {
            Id = otherSellerId,
            Seller = sellerB,
            TicketCode = "TCK-999",
            State = "Verified",
            UpdatedAt = now
        };

        db.CoreResaleRecords.AddRange(
            new CoreResaleRow { Id = SessionKey(verifiedOlder.Id), Json = JsonSerializer.Serialize(verifiedOlder) },
            new CoreResaleRow { Id = SessionKey(otpNewer.Id), Json = JsonSerializer.Serialize(otpNewer) },
            new CoreResaleRow { Id = SessionKey(closedSession.Id), Json = JsonSerializer.Serialize(closedSession) },
            new CoreResaleRow { Id = SessionKey(publishedSession.Id), Json = JsonSerializer.Serialize(publishedSession) },
            new CoreResaleRow { Id = SessionKey(otherSeller.Id), Json = JsonSerializer.Serialize(otherSeller) });
        await db.SaveChangesAsync();

        var service = new TicketVerificationService(
            db,
            Mock.Of<IOrganizerGateway>(),
            CreateOptions(),
            new MutableTimeProvider(now),
            Mock.Of<ISystemSettingRepository>(),
            Mock.Of<IHostEnvironment>());

        IReadOnlyList<ActiveVerificationSessionDto> active = await service.GetActiveSessions(sellerA, CancellationToken.None);

        Assert.Equal(2, active.Count);
        Assert.Equal(otpId, active[0].VerificationId);
        Assert.Equal(verifiedId, active[1].VerificationId);
        Assert.Equal("Live Fest", active[1].EventName);
        Assert.Equal(1_100_000, active[1].PriceCeiling);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoverPending_AutoReleasesAbandonedSession_EvenWithAPendingOperationMissingItsSession(
        bool includeOperationWithoutSession)
    {
        await using var db = CreateDb();
        var seller = Guid.NewGuid().ToString("D");
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);

        var staleId = Guid.NewGuid().ToString("D");
        var freshId = Guid.NewGuid().ToString("D");

        var staleVerified = new CoreSession
        {
            Id = staleId,
            Seller = seller,
            TicketCode = "TCK-STALE",
            State = "Verified",
            UpdatedAt = now.AddMinutes(-31)
        };
        var freshVerified = new CoreSession
        {
            Id = freshId,
            Seller = seller,
            TicketCode = "TCK-FRESH",
            State = "Verified",
            UpdatedAt = now.AddMinutes(-10)
        };

        db.ShadowUsers.Add(new ShadowUser
        {
            Id = Guid.Parse(seller),
            Email = "seller@test.com",
            FullName = "Seller",
            IsActive = true
        });
        db.CoreResaleRecords.AddRange(
            new CoreResaleRow { Id = SessionKey(staleVerified.Id), Json = JsonSerializer.Serialize(staleVerified) },
            new CoreResaleRow { Id = SessionKey(freshVerified.Id), Json = JsonSerializer.Serialize(freshVerified) });

        var operationId = Guid.NewGuid().ToString("D");
        var operationKey = $"op:{seller}:Confirm:{operationId}";
        if (includeOperationWithoutSession)
        {
            var pendingOperation = new CoreOperation
            {
                Id = operationId,
                SessionId = Guid.NewGuid().ToString("D"),
                Seller = seller,
                Kind = "Confirm",
                NextAttemptAt = now
            };

            db.CoreResaleRecords.Add(new CoreResaleRow
            {
                Id = operationKey,
                Json = JsonSerializer.Serialize(pendingOperation)
            });
        }

        await db.SaveChangesAsync();

        var gateway = new Mock<IOrganizerGateway>(MockBehavior.Strict);
        gateway.Setup(g => g.Close(
                It.Is<CloseVerificationRequest>(r => r.Operation.VerificationId == staleId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VerificationView
            {
                Verification = new VerificationReference { VerificationId = staleId, RequesterRef = seller },
                State = VerificationState.Closed,
                CurrentLock = new ResaleLockView
                {
                    ResaleLock = new LockReference { LockId = "lock-stale", Generation = 3 },
                    State = LockState.Held
                }
            });
        gateway.Setup(g => g.Release(
                It.Is<ReleaseResaleLockRequest>(r =>
                    r.LockId == "lock-stale" && r.Reason == ReleaseReason.VerificationAbandoned),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseResaleLockResponse
            {
                ResaleLock = new ResaleLockView
                {
                    ResaleLock = new LockReference { LockId = "lock-stale", Generation = 3 },
                    State = LockState.Released
                }
            });

        var service = new TicketVerificationService(
            db, gateway.Object, CreateOptions(30), clock, Mock.Of<ISystemSettingRepository>(), Mock.Of<IHostEnvironment>());

        await service.RecoverPending(CancellationToken.None);

        var staleReloaded = await db.ReadCoreResaleRecordAsync<CoreSession>(SessionKey(staleId));
        var freshReloaded = await db.ReadCoreResaleRecordAsync<CoreSession>(SessionKey(freshId));

        Assert.Equal("Closed", staleReloaded!.State);
        Assert.Equal("Verified", freshReloaded!.State);
        if (includeOperationWithoutSession)
        {
            var pendingOperation = await db.ReadCoreResaleRecordAsync<CoreOperation>(operationKey);
            Assert.NotNull(pendingOperation);
            Assert.Equal("Pending", pendingOperation.State);
            Assert.Equal(1, pendingOperation.Attempts);
            Assert.True(pendingOperation.NextAttemptAt > now);
        }

        gateway.VerifyAll();
    }

    [Fact]
    public async Task ForceCloseByStaffAsync_ClosesStuckConfirmPendingSessionAndReleasesHeldLock()
    {
        await using var db = CreateDb();
        var seller = Guid.NewGuid().ToString("D");
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

        var stuckId = Guid.NewGuid().ToString("D");
        var stuck = new CoreSession
        {
            Id = stuckId,
            Seller = seller,
            TicketCode = "TCK-STUCK",
            State = "ConfirmPending",
            PendingOperationId = $"op:{seller}:Confirm:k1",
            UpdatedAt = now.AddMinutes(-5)
        };
        db.ShadowUsers.Add(new ShadowUser
        {
            Id = Guid.Parse(seller),
            Email = "seller@test.com",
            FullName = "Seller",
            IsActive = true
        });
        db.CoreResaleRecords.Add(new CoreResaleRow
        {
            Id = SessionKey(stuck.Id),
            Json = JsonSerializer.Serialize(stuck)
        });
        await db.SaveChangesAsync();

        var gateway = new Mock<IOrganizerGateway>(MockBehavior.Strict);
        gateway.Setup(g => g.Close(
                It.Is<CloseVerificationRequest>(r => r.Operation.VerificationId == stuckId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VerificationView
            {
                Verification = new VerificationReference { VerificationId = stuckId, RequesterRef = seller },
                State = VerificationState.Closed,
                CurrentLock = new ResaleLockView
                {
                    ResaleLock = new LockReference { LockId = "lock-stuck", Generation = 1 },
                    State = LockState.Held
                }
            });
        gateway.Setup(g => g.Release(
                It.Is<ReleaseResaleLockRequest>(r =>
                    r.LockId == "lock-stuck" && r.Reason == ReleaseReason.VerificationAbandoned),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseResaleLockResponse
            {
                ResaleLock = new ResaleLockView
                {
                    ResaleLock = new LockReference { LockId = "lock-stuck", Generation = 1 },
                    State = LockState.Released
                }
            });

        var service = new TicketVerificationService(
            db, gateway.Object, CreateOptions(), new MutableTimeProvider(now), Mock.Of<ISystemSettingRepository>(), Mock.Of<IHostEnvironment>());

        await service.ForceCloseByStaffAsync(stuckId, "staff-42", CancellationToken.None);

        var updated = await db.ReadCoreResaleRecordAsync<CoreSession>(SessionKey(stuckId));
        Assert.Equal("Closed", updated!.State);
        Assert.Null(updated.PendingOperationId);
        gateway.VerifyAll();
    }
}
