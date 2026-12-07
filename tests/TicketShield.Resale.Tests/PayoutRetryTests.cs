using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// BR-E06 on the test Postgres: a failed payout keeps the money held and is asked for again (hourly, and at
/// once when the seller changes the bank account) until the bank accepts it, with a new idempotency key per
/// attempt and never two payouts at the same time. BR-E04: a malformed account blocks publishing.
/// </summary>
public sealed class PayoutRetryTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    private const string BankRejected = "Invalid bank account number: the bank rejected the account.";

    [Fact]
    public async Task Failed_payout_is_retried_after_an_hour_with_a_new_key_and_then_paid()
    {
        var (orderId, _) = await OrderWhosePayoutIsInFlight(account: "0938434102");

        Assert.True(await Report(orderId, attempt: 0, succeeded: false, reason: BankRejected));
        Assert.Equal(EscrowStatus.Locked, (await Order(orderId)).Status);
        var failed = await Payout(orderId);
        Assert.Equal(PayoutStatus.Failed, failed.Status);
        Assert.Equal(BankRejected, failed.LastErrorMessage);

        // Not due yet: nothing is sent within the hour.
        Assert.Equal(0, await HourlyWorker().RetryDueAsync());
        Assert.Equal(EscrowStatus.Locked, (await Order(orderId)).Status);

        // An hour later the worker asks again, with attempt 1.
        await f.Sql(f.Database.CoreConnection,
            "UPDATE payout_transactions SET updated_at = now() - interval '61 minutes' WHERE escrow_id=@id", ("id", orderId));
        Assert.Equal(1, await HourlyWorker().RetryDueAsync());
        var retried = await Order(orderId);
        Assert.Equal(EscrowStatus.Releasing, retried.Status);
        Assert.Equal(1, retried.RetryCount);
        Assert.Equal(PayoutIdempotency.Key(orderId, 1), (await Letters(orderId)).Last().IdempotencyKey);
        Assert.Equal(PayoutStatus.Processing, (await Payout(orderId)).Status);

        // A late copy of the old failure must not undo the attempt in flight.
        Assert.False(await Report(orderId, attempt: 0, succeeded: false, reason: BankRejected));
        Assert.Equal(EscrowStatus.Releasing, (await Order(orderId)).Status);

        Assert.True(await Report(orderId, attempt: 1, succeeded: true));
        Assert.Equal(EscrowStatus.Released, (await Order(orderId)).Status);
        var paid = await Payout(orderId);
        Assert.Equal(PayoutStatus.Success, paid.Status);
        Assert.Equal(1, await PayoutRows(orderId));
        Assert.Equal(54_000m, paid.Amount);
    }

    [Fact]
    public async Task Seller_fixing_the_bank_account_retries_at_once_and_is_paid_to_the_new_account()
    {
        var (orderId, sellerId) = await OrderWhosePayoutIsInFlight(account: "12345");
        Assert.True(await Report(orderId, attempt: 0, succeeded: false, reason: BankRejected));

        // Even when due, a malformed account is not sent again: the page says why.
        await f.Sql(f.Database.CoreConnection,
            "UPDATE payout_transactions SET updated_at = now() - interval '61 minutes' WHERE escrow_id=@id", ("id", orderId));
        Assert.Equal(0, await HourlyWorker().RetryDueAsync());
        Assert.Equal(EscrowStatus.Locked, (await Order(orderId)).Status);
        Assert.Contains("6 to 19 digits", (await Payout(orderId)).LastErrorMessage);

        // The seller links a correct account (what UserBankAccountLinkedConsumer does on the account event).
        await f.Sql(f.Database.CoreConnection,
            "UPDATE shadow_users SET payout_account_number='0938434102' WHERE id=@id", ("id", sellerId));
        using (var scope = f.Core.Services.CreateScope())
        {
            Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<IPayoutRetryService>()
                .RetryFailedPayoutsAsync(sellerId, dueOnly: false));
        }

        var retried = await Order(orderId);
        Assert.Equal(EscrowStatus.Releasing, retried.Status);
        var letter = (await Letters(orderId)).Last();
        Assert.Equal(PayoutIdempotency.Key(orderId, 1), letter.IdempotencyKey);
        Assert.Equal("0938434102", letter.AccountNumber);
        Assert.Equal("0938434102", (await Payout(orderId)).RecipientAccountNumber);

        Assert.True(await Report(orderId, attempt: 1, succeeded: true));
        Assert.Equal(EscrowStatus.Released, (await Order(orderId)).Status);
        Assert.Equal(PayoutStatus.Success, (await Payout(orderId)).Status);
    }

    [Fact]
    public async Task Retries_fired_at_the_same_moment_send_one_payout()
    {
        var (orderId, sellerId) = await OrderWhosePayoutIsInFlight(account: "0938434102");
        Assert.True(await Report(orderId, attempt: 0, succeeded: false, reason: BankRejected));
        await f.Sql(f.Database.CoreConnection,
            "UPDATE payout_transactions SET updated_at = now() - interval '61 minutes' WHERE escrow_id=@id", ("id", orderId));

        // The hourly worker, an account change and a gate scan, all at once, several times over.
        var triggers = Enumerable.Range(0, 12).Select(async i =>
        {
            using var scope = f.Core.Services.CreateScope();
            var services = scope.ServiceProvider;
            return (i % 3) switch
            {
                0 => await services.GetRequiredService<IPayoutRetryService>().RetryAsync(orderId) ? 1 : 0,
                1 => await services.GetRequiredService<IPayoutRetryService>().RetryFailedPayoutsAsync(sellerId, dueOnly: false),
                _ => await services.GetRequiredService<IEscrowPayoutSettler>().TrySettleAsync(orderId) ? 1 : 0
            };
        }).ToList();
        var sent = (await Task.WhenAll(triggers)).Sum();

        Assert.Equal(1, sent);
        var order = await Order(orderId);
        Assert.Equal(EscrowStatus.Releasing, order.Status);
        Assert.Equal(1, order.RetryCount);
        var letters = await Letters(orderId);
        Assert.Equal(2, letters.Count); // the first attempt and exactly one retry
        Assert.Equal(PayoutIdempotency.Key(orderId, 1), letters.Last().IdempotencyKey);
        Assert.Equal(1, await PayoutRows(orderId));
    }

    [Fact]
    public async Task Listing_cannot_be_published_while_the_payout_account_number_is_malformed()
    {
        var seller = Guid.Parse(ResaleFixture.Seller);
        await f.Sql(f.Database.CoreConnection,
            "UPDATE shadow_users SET payout_account_number='12345' WHERE id=@id", ("id", seller));
        try
        {
            var (verificationId, otp) = await f.Start();
            var confirmed = await f.Post($"api/ticket-verifications/{verificationId}/confirm", new { otp });
            Assert.True(confirmed.Status == HttpStatusCode.OK, confirmed.Body.ToString());

            var published = await f.Post("api/resale-listings", new { verificationId, resalePrice = 2_500_000, isPrivate = false });

            Assert.Equal(HttpStatusCode.UnprocessableEntity, published.Status);
            Assert.Contains("PAYOUT_ACCOUNT_INVALID", published.Body.ToString());
            Assert.Equal(0L, (long)(await f.Sql(f.Database.CoreConnection,
                "SELECT count(*) FROM resale_listings WHERE organizer_verification_id=@v", ("v", verificationId)))!);
        }
        finally
        {
            await f.Sql(f.Database.CoreConnection,
                "UPDATE shadow_users SET payout_account_number='123456789' WHERE id=@id", ("id", seller));
        }
    }

    /// <summary>
    /// A paid single-ticket order whose first payout (attempt 0) is with the bank, for a seller of its own.
    /// Buyer paid 63,000; the seller's share is 54,000.
    /// </summary>
    private async Task<(Guid OrderId, Guid SellerId)> OrderWhosePayoutIsInFlight(string account)
    {
        var sellerId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var now = DateTimeOffset.UtcNow;
        var seller = new ShadowUser
        {
            Id = sellerId, Email = $"seller-{sellerId:N}@example.invalid", FullName = "Retry Seller",
            PayoutBankCode = "MB", PayoutAccountNumber = account, PayoutAccountName = "RETRY SELLER",
            CreatedAt = now, UpdatedAt = now
        };
        db.ShadowUsers.Add(seller);
        var order = new EscrowTransaction
        {
            Id = orderId, ListingId = await db.ResaleListings.Select(l => l.Id).FirstAsync(),
            BuyerId = Guid.Parse(ResaleFixture.OtherSeller), SellerId = sellerId,
            OriginalTicketPrice = 60_000m, BuyerFee = 3_000m, SellerFee = 6_000m,
            TotalBuyerPaid = 63_000m, NetSellerPayout = 54_000m,
            PaymentReference = "TS" + orderId.ToString("N")[..8].ToUpperInvariant(),
            BankTransactionReference = "FT" + orderId.ToString("N")[..10],
            Status = EscrowStatus.Releasing, TransferredAt = now.AddHours(-25), UnlockAt = now.AddHours(-1),
            CreatedAt = now, UpdatedAt = now
        };
        db.EscrowTransactions.Add(order);
        var letter = PayoutReleaseLetter.Create(order, seller);
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(), EventType = nameof(PayoutRequestedEvent), Payload = JsonSerializer.Serialize(letter),
            CreatedAt = now, UpdatedAt = now
        });
        var payout = new PayoutTransaction
        {
            Id = Guid.NewGuid(), EscrowId = orderId, SellerId = sellerId,
            PayoutCode = PayoutReleaseLetter.Code(orderId), CreatedAt = now
        };
        PayoutReleaseLetter.Apply(payout, letter, now);
        db.PayoutTransactions.Add(payout);
        await db.SaveChangesAsync();
        return (orderId, sellerId);
    }

    private async Task<bool> Report(Guid orderId, int attempt, bool succeeded, string? reason = null)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IPayoutReportApplier>().ApplyAsync(new PayoutReport(
            orderId, succeeded, succeeded ? $"FT{attempt}{orderId:N}"[..12].ToUpperInvariant() : null,
            PayoutIdempotency.Key(orderId, attempt), succeeded ? null : reason));
    }

    private PayoutRetryWorker HourlyWorker() => new(
        f.Core.Services.GetRequiredService<IServiceScopeFactory>(),
        new ConfigurationBuilder().Build(),
        NullLogger<PayoutRetryWorker>.Instance);

    private async Task<EscrowTransaction> Order(Guid orderId)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
            .EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == orderId);
    }

    private async Task<PayoutTransaction> Payout(Guid orderId)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
            .PayoutTransactions.AsNoTracking().SingleAsync(p => p.EscrowId == orderId);
    }

    private async Task<long> PayoutRows(Guid orderId) => (long)(await f.Sql(f.Database.CoreConnection,
        "SELECT count(*) FROM payout_transactions WHERE escrow_id=@id", ("id", orderId)))!;

    private async Task<List<PayoutRequestedEvent>> Letters(Guid orderId)
    {
        using var scope = f.Core.Services.CreateScope();
        var payloads = await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>().OutboxMessages.AsNoTracking()
            .Where(m => m.EventType == nameof(PayoutRequestedEvent) && m.Payload.Contains(orderId.ToString()))
            .OrderBy(m => m.CreatedAt)
            .Select(m => m.Payload)
            .ToListAsync();
        return payloads.Select(p => JsonSerializer.Deserialize<PayoutRequestedEvent>(p)!).ToList();
    }
}
