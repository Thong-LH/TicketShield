using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;

namespace TicketShield.UnitTests.Workers;

public class AutomaticSettlementWorkerTests
{
    private sealed class RecordingSettler : IEscrowPayoutSettler
    {
        public List<Guid> SettledIds { get; } = [];

        public Task<bool> TrySettleAsync(Guid escrowId, CancellationToken cancellationToken = default)
        {
            SettledIds.Add(escrowId);
            return Task.FromResult(true);
        }

        public Task<bool> TryResumeReleaseAsync(Guid escrowId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    private sealed class NeverPaysSettler : IEscrowPayoutSettler
    {
        public List<Guid> Tried { get; } = [];
        public Task<bool> TrySettleAsync(Guid escrowId, CancellationToken cancellationToken = default)
        {
            Tried.Add(escrowId);
            return Task.FromResult(false);
        }

        public Task<bool> TryResumeReleaseAsync(Guid escrowId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);
    }

    [Fact]
    public async Task Seller_without_payout_account_is_emailed_once_a_day_and_admins_are_told()
    {
        var databaseName = Guid.NewGuid().ToString();
        var settler = new NeverPaysSettler();
        var email = new Mock<IEmailService>();
        var alerts = new Mock<IAdminAlertService>();
        var services = new ServiceCollection();
        services.AddDbContext<TicketShieldDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddScoped<ITicketShieldDbContext>(provider => provider.GetRequiredService<TicketShieldDbContext>());
        services.AddSingleton<IEscrowPayoutSettler>(settler);
        services.AddSingleton(email.Object);
        services.AddSingleton(alerts.Object);
        var provider = services.BuildServiceProvider();

        var noAccount = new ShadowUser { Id = Guid.NewGuid(), Email = "noacc@test.local", FullName = "No Account" };
        var withAccount = new ShadowUser { Id = Guid.NewGuid(), Email = "acc@test.local", FullName = "Has Account", PayoutAccountNumber = "0938434102" };
        var due = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = Guid.NewGuid(), BuyerId = Guid.NewGuid(), SellerId = noAccount.Id,
            Status = EscrowStatus.Locked, InSettlementBuffer = true, UnlockAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            NetSellerPayout = 95_000m, PaymentReference = "TSNOACC001"
        };
        using (var setup = provider.CreateScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            db.ShadowUsers.AddRange(noAccount, withAccount);
            db.EscrowTransactions.AddRange(due, new EscrowTransaction
            {
                Id = Guid.NewGuid(), ListingId = Guid.NewGuid(), BuyerId = Guid.NewGuid(), SellerId = withAccount.Id,
                Status = EscrowStatus.Locked, InSettlementBuffer = true, UnlockAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
            await db.SaveChangesAsync();
        }

        var worker = new AutomaticSettlementWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AutomaticSettlementWorker>.Instance, TimeSpan.FromSeconds(60));

        Assert.Equal(1, await worker.RemindMissingPayoutAccountsAsync());
        // It first tries to pay (the settler syncs a newly linked account from Identity).
        Assert.Equal([due.Id], settler.Tried);
        email.Verify(e => e.SendEmailAsync("noacc@test.local", It.IsAny<string>(), It.Is<string>(h => h.Contains("95,000") && h.Contains("TSNOACC001")), It.IsAny<CancellationToken>()), Times.Once);
        alerts.Verify(a => a.NotifyAdminsAsync(It.IsAny<string>(), It.Is<string>(h => h.Contains("noacc@test.local")), It.IsAny<CancellationToken>()), Times.Once);

        // Not again within the day.
        Assert.Equal(0, await worker.RemindMissingPayoutAccountsAsync());
        email.Verify(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);

        // A day later: reminded again.
        using (var later = provider.CreateScope())
        {
            var db = later.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            (await db.ShadowUsers.FindAsync(noAccount.Id))!.PayoutAccountReminderSentAt = DateTimeOffset.UtcNow.AddHours(-25);
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await worker.RemindMissingPayoutAccountsAsync());
        email.Verify(e => e.SendEmailAsync("noacc@test.local", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ProcessAutomaticPayouts_SettlesOnlyEscrowsWhoseUnlockTimeHasPassed()
    {
        var databaseName = Guid.NewGuid().ToString();
        var settler = new RecordingSettler();
        var services = new ServiceCollection();
        services.AddDbContext<TicketShieldDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddScoped<ITicketShieldDbContext>(provider => provider.GetRequiredService<TicketShieldDbContext>());
        services.AddSingleton<IEscrowPayoutSettler>(settler);
        var provider = services.BuildServiceProvider();

        var dueId = Guid.NewGuid();
        var waitingId = Guid.NewGuid();
        var dueSeller = new ShadowUser { Id = Guid.NewGuid(), Email = "due@test.local", FullName = "Due", PayoutAccountNumber = "0938434102" };
        var waitingSeller = new ShadowUser { Id = Guid.NewGuid(), Email = "waiting@test.local", FullName = "Waiting", PayoutAccountNumber = "0938434102" };
        await using (var db = provider.GetRequiredService<TicketShieldDbContext>())
        {
            db.ShadowUsers.AddRange(dueSeller, waitingSeller);
            db.EscrowTransactions.AddRange(
                new EscrowTransaction
                {
                    Id = dueId,
                    ListingId = Guid.NewGuid(),
                    BuyerId = Guid.NewGuid(),
                    SellerId = dueSeller.Id,
                    Status = EscrowStatus.Locked,
                    InSettlementBuffer = true,
                    UnlockAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                },
                new EscrowTransaction
                {
                    Id = waitingId,
                    ListingId = Guid.NewGuid(),
                    BuyerId = Guid.NewGuid(),
                    SellerId = waitingSeller.Id,
                    Status = EscrowStatus.Locked,
                    InSettlementBuffer = true,
                    UnlockAt = DateTimeOffset.UtcNow.AddHours(2)
                });
            await db.SaveChangesAsync();
        }

        var worker = new AutomaticSettlementWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<AutomaticSettlementWorker>.Instance,
            TimeSpan.FromSeconds(60));

        var settled = await worker.ProcessAutomaticPayoutsAsync();

        Assert.Equal(1, settled);
        Assert.Equal([dueId], settler.SettledIds);
    }
}
