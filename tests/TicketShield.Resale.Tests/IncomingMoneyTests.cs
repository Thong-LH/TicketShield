using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MediatR;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.IncomingTransfers;
using TicketShield.Application.Features.IncomingTransfers.Commands;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.Resale.Tests;

/// <summary>
/// Money coming in from SePay, on the test Postgres: concurrent calls for one order (D5) and, with the
/// incoming-money ledger (BR-E07), every kind of transfer that does not simply pay one open order.
/// The organizer transfer is the handler's local fallback (no gRPC), so these tests are about money only.
/// </summary>
public sealed class IncomingMoneyTests(ResaleFixture f) : IClassFixture<ResaleFixture>
{
    [Fact]
    public async Task Two_webhooks_for_one_order_at_the_same_moment_lock_it_once()
    {
        var order = await NewOpenOrder();

        // The same bank transfer delivered several times at once (SePay retries) plus a second transfer.
        var calls = Enumerable.Range(0, 6).Select(i => Pay(order.PaymentReference!, order.TotalBuyerPaid,
            bankReference: i < 5 ? "FT" + order.Id.ToString("N")[..10] : "FT2" + order.Id.ToString("N")[..9])).ToList();
        var results = await Task.WhenAll(calls);

        Assert.Equal(1, results.Count(r => r.Data!.EscrowStatus == nameof(EscrowStatus.Locked) && !r.Data.IsIdempotentDuplicate));
        var saved = await Order(order.Id);
        Assert.Equal(EscrowStatus.Locked, saved.Status);
        Assert.Equal(1L, (long)(await f.Sql(f.Database.CoreConnection,
            "SELECT count(*) FROM tickets WHERE previous_ticket_id = (SELECT ticket_id FROM resale_listings WHERE id=@l)",
            ("l", order.ListingId)))!);
    }

    [Fact]
    public async Task Exact_amount_pays_the_order_and_is_recorded_as_matched()
    {
        var order = await NewOpenOrder();
        var bank = "FTX" + order.Id.ToString("N")[..12];

        var result = await Pay("CK " + order.PaymentReference, 63_000m, bank);

        Assert.Equal("Locked", result.Data!.EscrowStatus);
        var row = await Ledger(bank);
        Assert.Equal(IncomingTransferStatus.Matched, row.MatchStatus);
        Assert.Equal(order.Id, row.EscrowId);
        Assert.Equal(IncomingRefundStatus.None, row.RefundStatus);
        Assert.Equal(0m, row.RefundAmount);
    }

    [Fact]
    public async Task Same_bank_transfer_twice_is_recorded_once_and_a_second_transfer_is_returned_in_full()
    {
        var order = await NewOpenOrder();
        var bank = "FTD" + order.Id.ToString("N")[..12];
        await Pay(order.PaymentReference!, 63_000m, bank);

        var replay = await Pay(order.PaymentReference!, 63_000m, bank);
        Assert.True(replay.Data!.IsIdempotentDuplicate);
        Assert.Equal("Locked", replay.Data.EscrowStatus);
        Assert.Equal(1, await Count(t => t.BankReference == bank));

        var second = await Pay(order.PaymentReference!, 63_000m, bank + "B");
        Assert.Equal("Duplicate", second.Data!.MatchStatus);
        var row = await Ledger(bank + "B");
        Assert.Equal(63_000m, row.RefundAmount);
        Assert.Equal(IncomingRefundStatus.Queued, row.RefundStatus);
        Assert.Equal(EscrowStatus.Locked, (await Order(order.Id)).Status);

        // The simulated return goes out once and the buyer is told.
        using var scope = f.Core.Services.CreateScope();
        var worker = ActivatorUtilities.CreateInstance<SimulatedRefundWorker>(scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        Assert.True(await worker.ProcessLedgerReturnsAsync(db, null, CancellationToken.None) >= 1);
        var returned = await Ledger(bank + "B");
        Assert.Equal(IncomingRefundStatus.Refunded, returned.RefundStatus);
        Assert.NotNull(returned.RefundedAt);
        Assert.Equal(0, await worker.ProcessLedgerReturnsAsync(db, null, CancellationToken.None));
    }

    [Fact]
    public async Task Overpayment_pays_the_order_and_returns_the_extra()
    {
        var order = await NewOpenOrder();
        var bank = "FTO" + order.Id.ToString("N")[..12];

        var result = await Pay(order.PaymentReference!, 70_000m, bank);

        Assert.Equal("Locked", result.Data!.EscrowStatus);
        Assert.Equal("Overpaid", result.Data.MatchStatus);
        var row = await Ledger(bank);
        Assert.Equal(7_000m, row.RefundAmount);
        Assert.Equal(IncomingRefundStatus.Queued, row.RefundStatus);
        // The order itself still holds exactly what it costs (OrderMoney is unchanged).
        Assert.Equal(63_000m, (await Order(order.Id)).TotalBuyerPaid);
    }

    [Fact]
    public async Task Underpayment_is_returned_and_the_buyer_can_pay_again_while_the_hold_lasts()
    {
        var order = await NewOpenOrder();
        var bank = "FTU" + order.Id.ToString("N")[..12];

        var under = await Pay(order.PaymentReference!, 50_000m, bank);
        Assert.Equal("Underpaid", under.Data!.MatchStatus);
        Assert.Equal(50_000m, under.Data.RefundAmount);
        Assert.Equal(EscrowStatus.Pending, (await Order(order.Id)).Status);
        Assert.Equal(IncomingRefundStatus.Queued, (await Ledger(bank)).RefundStatus);

        var again = await Pay(order.PaymentReference!, 63_000m, bank + "2");
        Assert.Equal("Locked", again.Data!.EscrowStatus);
    }

    [Fact]
    public async Task Unmatched_money_counts_on_the_dashboard_until_an_admin_matches_it_to_the_order()
    {
        var order = await NewOpenOrder();
        var bank = "FTN" + order.Id.ToString("N")[..12];
        var before = await Totals();

        var result = await Pay("chuyen tien mua ve, quen ghi ma", 63_000m, bank);
        Assert.Equal("Unmatched", result.Data!.MatchStatus);
        Assert.Equal(before.Unmatched + 63_000m, (await Totals()).Unmatched);

        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var admin = new Admin();
        var match = new MatchIncomingTransferCommandHandler(db, new LocalSender(f), admin);
        var row = await Ledger(bank);

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            match.Handle(new MatchIncomingTransferCommand { IncomingTransferId = row.Id, PaymentReference = "not a code" }, CancellationToken.None));
        var matched = await match.Handle(new MatchIncomingTransferCommand { IncomingTransferId = row.Id, PaymentReference = order.PaymentReference!.ToLowerInvariant() }, CancellationToken.None);

        Assert.Equal("Locked", matched.Data!.EscrowStatus);
        var after = await Ledger(bank);
        Assert.Equal(IncomingTransferStatus.Matched, after.MatchStatus);
        Assert.Equal(order.Id, after.EscrowId);
        Assert.Equal(admin.UserId, after.MatchedBy);
        Assert.Equal(1, await Count(t => t.BankReference == bank));
        Assert.Equal(before.Unmatched, (await Totals()).Unmatched);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            match.Handle(new MatchIncomingTransferCommand { IncomingTransferId = row.Id, PaymentReference = order.PaymentReference! }, CancellationToken.None));
    }

    [Fact]
    public async Task Unmatched_money_goes_back_after_72_hours_and_can_no_longer_be_matched()
    {
        var order = await NewOpenOrder();
        var bank = "FTR" + order.Id.ToString("N")[..12];
        await Pay("khong co ma", 41_000m, bank);
        await f.Sql(f.Database.CoreConnection,
            "UPDATE incoming_transfers SET created_at = now() - interval '73 hours' WHERE bank_reference=@b", ("b", bank));

        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        Assert.True(await IncomingTransferWorker.ReturnUnmatchedAsync(db) >= 1);

        var row = await Ledger(bank);
        Assert.Equal(IncomingRefundStatus.Queued, row.RefundStatus);
        Assert.Equal(41_000m, row.RefundAmount);
        Assert.Contains(bank, row.Resolution);
        Assert.False(IncomingTransferRules.CanMatch(row, DateTimeOffset.UtcNow));
        var match = new MatchIncomingTransferCommandHandler(db, new LocalSender(f), new Admin());
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            match.Handle(new MatchIncomingTransferCommand { IncomingTransferId = row.Id, PaymentReference = order.PaymentReference! }, CancellationToken.None));
        Assert.Equal(EscrowStatus.Pending, (await Order(order.Id)).Status);
    }

    [Fact]
    public async Task Paid_in_time_by_the_bank_clock_still_buys_the_ticket_after_the_hold_worker_ran()
    {
        var order = await NewOpenOrder(holdUntil: DateTimeOffset.UtcNow.AddMinutes(-1));
        await f.Sql(f.Database.CoreConnection, "UPDATE escrow_transactions SET status='Expired' WHERE id=@i", ("i", order.Id));
        await f.Sql(f.Database.CoreConnection, "UPDATE resale_listings SET listing_status='Verified' WHERE id=@i", ("i", order.ListingId));

        var result = await Pay(order.PaymentReference!, 63_000m, "FTB" + order.Id.ToString("N")[..12],
            transactionDate: Vn(DateTimeOffset.UtcNow.AddMinutes(-3)));

        Assert.Equal("Locked", result.Data!.EscrowStatus);
    }

    [Fact]
    public async Task Late_payment_by_the_bank_clock_returns_everything_received()
    {
        var order = await NewOpenOrder(holdUntil: DateTimeOffset.UtcNow.AddMinutes(-1));
        var bank = "FTL" + order.Id.ToString("N")[..12];

        var result = await Pay(order.PaymentReference!, 70_000m, bank, transactionDate: Vn(DateTimeOffset.UtcNow));

        Assert.Equal("RefundQueued", result.Data!.EscrowStatus);
        var row = await Ledger(bank);
        Assert.Equal(IncomingTransferStatus.Late, row.MatchStatus);
        // 63,000 goes back through the order's own refund, the 7,000 above it through the ledger.
        Assert.Equal(7_000m, row.RefundAmount);
        Assert.Equal(EscrowStatus.RefundQueued, (await Order(order.Id)).Status);
    }

    [Fact]
    public async Task Late_payment_never_reopens_a_listing_someone_else_is_holding()
    {
        var order = await NewOpenOrder(holdUntil: DateTimeOffset.UtcNow.AddMinutes(-1));
        var other = await SecondHold(order.ListingId);

        var result = await Pay(order.PaymentReference!, 63_000m, "FTH" + order.Id.ToString("N")[..12]);

        Assert.Equal("RefundQueued", result.Data!.EscrowStatus);
        Assert.Equal("Transacting", (string)(await f.Sql(f.Database.CoreConnection,
            "SELECT listing_status FROM resale_listings WHERE id=@i", ("i", order.ListingId)))!);
        Assert.Equal(EscrowStatus.Pending, (await Order(other)).Status);
    }

    [Fact]
    public async Task Payment_codes_are_unique_and_the_migration_renames_older_duplicates()
    {
        var newer = await NewOpenOrder();
        var older = await NewOpenOrder();
        var code = newer.PaymentReference!;

        // The unique index refuses a second order with the same code.
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => f.Sql(f.Database.CoreConnection,
            "UPDATE escrow_transactions SET payment_reference=@c WHERE id=@i", ("c", code), ("i", older.Id)));
        Assert.Contains("23505", refused.ToString());

        // Data from before the index: drop it, make a duplicate, run the migration's clean-up and the index again.
        await f.Sql(f.Database.CoreConnection, "DROP INDEX ix_escrow_transactions_payment_reference");
        await f.Sql(f.Database.CoreConnection,
            "UPDATE escrow_transactions SET payment_reference=@c, created_at = now() - interval '1 day' WHERE id=@i", ("c", code), ("i", older.Id));
        await f.Sql(f.Database.CoreConnection,
            TicketShield.Infrastructure.Persistence.Migrations.MakePaymentReferenceUnique.DeduplicateSql);
        await f.Sql(f.Database.CoreConnection,
            "CREATE UNIQUE INDEX ix_escrow_transactions_payment_reference ON escrow_transactions (payment_reference) WHERE payment_reference IS NOT NULL");

        Assert.Equal(code, (await Order(newer.Id)).PaymentReference);
        Assert.Equal(code + "-DUP1", (await Order(older.Id)).PaymentReference);
    }

    private static string Vn(DateTimeOffset t) => t.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd HH:mm:ss");

    private async Task<IncomingTransfer> Ledger(string bank)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
            .IncomingTransfers.AsNoTracking().SingleAsync(t => t.BankReference == bank);
    }

    private async Task<int> Count(System.Linq.Expressions.Expression<Func<IncomingTransfer, bool>> where)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>().IncomingTransfers.CountAsync(where);
    }

    private async Task<IncomingMoneyTotals> Totals()
    {
        using var scope = f.Core.Services.CreateScope();
        return await IncomingMoney.TotalsAsync(scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>());
    }

    private async Task<Guid> SecondHold(Guid listingId)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        db.EscrowTransactions.Add(new EscrowTransaction
        {
            Id = id, ListingId = listingId, BuyerId = Guid.Parse(ResaleFixture.OtherSeller), SellerId = Guid.Parse(ResaleFixture.Seller),
            OriginalTicketPrice = 60_000m, BuyerFee = 3_000m, SellerFee = 6_000m, TotalBuyerPaid = 63_000m, NetSellerPayout = 54_000m,
            PaymentReference = "TS" + id.ToString("N")[..8].ToUpperInvariant(), Status = EscrowStatus.Pending,
            UnlockAt = now.AddMinutes(9), CreatedAt = now, UpdatedAt = now
        });
        db.EscrowTransactionListings.Add(new EscrowTransactionListing { EscrowId = id, ListingId = listingId });
        await db.SaveChangesAsync();
        return id;
    }

    private sealed class Admin : ICurrentUserService
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public string? Email => "admin@example.invalid";
        public string? Role => "Admin";
        public bool IsAuthenticated => true;
    }

    /// <summary>Sends the replayed payment to the same local handler the other tests use (no gRPC).</summary>
    private sealed class LocalSender(ResaleFixture f) : ISender
    {
        public async Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            using var scope = f.Core.Services.CreateScope();
            var handler = new ProcessSePayWebhookCommandHandler(scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>());
            return (TResponse)(object)await handler.Handle((ProcessSePayWebhookCommand)(object)request, cancellationToken);
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest =>
            throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    internal async Task<ApiResponse<ProcessSePayWebhookResponse>> Pay(
        string content, decimal amount, string bankReference, string? transactionDate = null)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var handler = new ProcessSePayWebhookCommandHandler(db);
        return await handler.Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
        {
            Id = Random.Shared.NextInt64(1, long.MaxValue),
            Gateway = "TEST", TransferType = "in", TransferAmount = amount, Content = content,
            ReferenceCode = bankReference, TransactionDate = transactionDate
        }), CancellationToken.None);
    }

    /// <summary>A new listing of 60,000 held by the other test user: the buyer owes 63,000.</summary>
    internal async Task<EscrowTransaction> NewOpenOrder(DateTimeOffset? holdUntil = null)
    {
        using var scope = f.Core.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var now = DateTimeOffset.UtcNow;
        var code = "INC-" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant();
        var ticket = new Ticket
        {
            Id = Guid.NewGuid(), EventId = Guid.Parse(ResaleFixture.Event), TierId = Guid.Parse(ResaleFixture.Tier),
            CurrentOwnerId = Guid.Parse(ResaleFixture.Seller), TicketCode = code, OriginalPrice = 60_000m,
            Status = TicketStatus.LockedForResale, CreatedAt = now, UpdatedAt = now
        };
        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = ticket.EventId, TierId = ticket.TierId, SellerId = Guid.Parse(ResaleFixture.Seller),
            TicketId = ticket.Id, OriginalTicketCode = code, OriginalPrice = 60_000m, ResalePrice = 60_000m,
            ListingStatus = ListingStatus.Transacting, CreatedAt = now, UpdatedAt = now
        };
        var id = Guid.NewGuid();
        var order = new EscrowTransaction
        {
            Id = id, ListingId = listing.Id, BuyerId = Guid.Parse(ResaleFixture.OtherSeller), SellerId = listing.SellerId,
            OriginalTicketPrice = 60_000m, BuyerFee = 3_000m, SellerFee = 6_000m, TotalBuyerPaid = 63_000m, NetSellerPayout = 54_000m,
            PaymentReference = "TS" + id.ToString("N")[..8].ToUpperInvariant(), Status = EscrowStatus.Pending,
            UnlockAt = holdUntil ?? now.AddMinutes(10), CreatedAt = now, UpdatedAt = now
        };
        db.Tickets.Add(ticket);
        db.ResaleListings.Add(listing);
        db.EscrowTransactions.Add(order);
        db.EscrowTransactionListings.Add(new EscrowTransactionListing { EscrowId = id, ListingId = listing.Id });
        await db.SaveChangesAsync();
        return order;
    }

    internal async Task<EscrowTransaction> Order(Guid id)
    {
        using var scope = f.Core.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>()
            .EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == id);
    }
}
