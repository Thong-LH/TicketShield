using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.UnitTests.Features.Support;

public class SupportAutoCloseWorkerTests
{
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    [Fact]
    public async Task AutoCloseWorker_ClosesInactiveRequestsAt72Hours_AndSkipsRecentTickets()
    {
        var dbName = Guid.NewGuid().ToString("D");
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var policy = new TicketShield.Application.Features.Support.SupportAutoClosePolicy(
            TimeSpan.FromHours(72),
            new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));
        var notifierMock = new Mock<ISupportRealtimeNotifier>();

        var services = new ServiceCollection();
        services.AddDbContext<TicketShieldDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        services.AddScoped<ITicketShieldDbContext>(sp => sp.GetRequiredService<TicketShieldDbContext>());
        services.AddSingleton(notifierMock.Object);
        await using var provider = services.BuildServiceProvider();

        var customerId = Guid.NewGuid();
        var oldResolvedId = Guid.NewGuid();
        var recentResolvedId = Guid.NewGuid();
        var inProgressOldId = Guid.NewGuid();
        var escalatedOldId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            db.ShadowUsers.Add(new ShadowUser { Id = customerId, Email = "buyer@test.com", FullName = "Buyer", IsActive = true });
            db.SupportRequests.AddRange(
                new SupportRequest
                {
                    Id = oldResolvedId,
                    Code = "SUP-OLD-RES",
                    UserId = customerId,
                    Category = SupportRequestCategory.Other,
                    Status = SupportRequestStatus.Resolved,
                    Subject = "Old resolved",
                    Description = "Desc",
                    ResolvedAt = now.AddHours(-72),
                    CreatedAt = now.AddHours(-80),
                    UpdatedAt = now.AddHours(-72)
                },
                new SupportRequest
                {
                    Id = recentResolvedId,
                    Code = "SUP-REC-RES",
                    UserId = customerId,
                    Category = SupportRequestCategory.Other,
                    Status = SupportRequestStatus.Resolved,
                    Subject = "Recent resolved",
                    Description = "Desc",
                    ResolvedAt = now.AddHours(-71),
                    CreatedAt = now.AddHours(-75),
                    UpdatedAt = now.AddHours(-71)
                },
                new SupportRequest
                {
                    Id = inProgressOldId,
                    Code = "SUP-OLD-IP",
                    UserId = customerId,
                    Category = SupportRequestCategory.PaymentNotReflected,
                    Status = SupportRequestStatus.InProgress,
                    Subject = "Still investigating",
                    Description = "Desc",
                    CreatedAt = now.AddHours(-120),
                    UpdatedAt = now.AddHours(-100)
                },
                new SupportRequest
                {
                    Id = escalatedOldId,
                    Code = "SUP-OLD-ESC",
                    UserId = customerId,
                    Category = SupportRequestCategory.PaymentNotReflected,
                    Status = SupportRequestStatus.EscalatedToAdmin,
                    EscalatedToAdmin = true,
                    Subject = "Escalated money check",
                    Description = "Desc",
                    CreatedAt = now.AddHours(-120),
                    UpdatedAt = now.AddHours(-100)
                });
            await db.SaveChangesAsync();
        }

        var worker = new SupportAutoCloseWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SupportAutoCloseWorker>.Instance,
            configuration: null,
            clock: clock,
            policy: policy);

        var closedCount = await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(3, closedCount);

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            var oldResolved = await db.SupportRequests.Include(r => r.Messages).SingleAsync(r => r.Id == oldResolvedId);
            var recentResolved = await db.SupportRequests.SingleAsync(r => r.Id == recentResolvedId);
            var inProgressOld = await db.SupportRequests.SingleAsync(r => r.Id == inProgressOldId);
            var escalatedOld = await db.SupportRequests.SingleAsync(r => r.Id == escalatedOldId);

            Assert.Equal(SupportRequestStatus.Closed, oldResolved.Status);
            Assert.Equal(now, oldResolved.ClosedAt);
            Assert.Single(oldResolved.Messages, m => m.SenderRole == "System" && m.IsInternal);

            Assert.Equal(SupportRequestStatus.Resolved, recentResolved.Status);
            Assert.Equal(SupportRequestStatus.Closed, inProgressOld.Status);
            Assert.Equal(SupportRequestStatus.Closed, escalatedOld.Status);
        }

        notifierMock.Verify(
            n => n.NotifyRequestUpdatedAsync(oldResolvedId, customerId, true, It.IsAny<CancellationToken>()),
            Times.Once);
        foreach (var id in new[] { inProgressOldId, escalatedOldId })
            notifierMock.Verify(n => n.NotifyRequestUpdatedAsync(id, customerId, true, It.IsAny<CancellationToken>()), Times.Once);
        notifierMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AutoCloseWorker_SkipsSweep_WhenWorkerLockIsNotAcquired()
    {
        var dbMock = new Mock<ITicketShieldDbContext>();
        dbMock.Setup(d => d.TryAcquireWorkerLockAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IAsyncDisposable?)null);

        var services = new ServiceCollection();
        services.AddScoped(_ => dbMock.Object);
        await using var provider = services.BuildServiceProvider();

        var clock = new MutableClock(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var worker = new SupportAutoCloseWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SupportAutoCloseWorker>.Instance,
            configuration: null,
            clock: clock);

        var closedCount = await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, closedCount);
        dbMock.Verify(d => d.TryAcquireWorkerLockAsync(It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
