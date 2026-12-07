using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Disputes.Commands.CreateDispute;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Services;

namespace TicketShield.UnitTests.Features.Disputes;

/// <summary>
/// Khiếu nại từng vé trong combo: vé bị báo lỗi tách thành đơn con mang đúng phần tiền của nó (gồm cả phí 5%),
/// phần còn lại giải ngân như đơn vé thường.
/// </summary>
public class CreateDisputePerTicketTests
{
    private static readonly DateTimeOffset UnlockAt = new(2026, 12, 1, 16, 40, 0, TimeSpan.Zero);

    [Fact]
    public async Task Reporting_the_unscanned_ticket_splits_it_and_pays_the_seller_for_the_scanned_one()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 150_000m], scanned: [1]);

        var response = await ReportAsync(db, combo, "PASS-2");

        var (rest, split) = await OrdersAsync(db, combo);
        Assert.Equal(EscrowStatus.Disputed, split.Status);
        Assert.False(split.InSettlementBuffer);
        Assert.Equal("PASS-2", split.NewTicketCode);
        Assert.Equal("qr-2", split.QrCodeData);
        Assert.Equal(combo.Listings[1], split.ListingId);
        Assert.Equal((150_000m, 7_500m, 15_000m, 157_500m, 135_000m), Money(split));
        Assert.Equal("TSCOMBO001-1", split.PaymentReference);
        Assert.Null(split.BankTransactionReference);
        Assert.Null(split.BundleId);
        Assert.Equal(rest.CreatedAt, split.CreatedAt);
        Assert.Equal(rest.TransferredAt, split.TransferredAt);

        Assert.Equal(EscrowStatus.Releasing, rest.Status);
        Assert.Equal("PASS-1", rest.NewTicketCode);
        Assert.Equal("qr-1", rest.QrCodeData);
        Assert.Equal(combo.Listings[0], rest.ListingId);
        Assert.Equal((100_000m, 5_000m, 10_000m, 105_000m, 90_000m), Money(rest));
        Assert.Null(rest.BundleId);
        var payout = await db.PayoutTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(rest.Id, payout.EscrowId);
        Assert.Equal(90_000m, payout.Amount);

        Assert.Equal([combo.Listings[0]], await LinkedListingsAsync(db, rest.Id));
        Assert.Equal([combo.Listings[1]], await LinkedListingsAsync(db, split.Id));
        var dispute = await db.Disputes.AsNoTracking().SingleAsync();
        Assert.Equal(split.Id, dispute.EscrowId);
        Assert.Equal(dispute.Id, response.DisputeId);
        Assert.Equal(1, await db.OutboxMessages.CountAsync(m => m.EventType == "DisputeHarvestRequested"));
    }

    [Fact]
    public async Task Reporting_one_ticket_keeps_an_unscanned_rest_on_its_own_24h_clock()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 150_000m], scanned: []);

        await ReportAsync(db, combo, "PASS-1");

        var (rest, split) = await OrdersAsync(db, combo);
        Assert.Equal(EscrowStatus.Disputed, split.Status);
        Assert.Equal("PASS-1", split.NewTicketCode);
        Assert.Equal(EscrowStatus.Locked, rest.Status);
        Assert.True(rest.InSettlementBuffer);
        Assert.Equal(UnlockAt, rest.UnlockAt);
        Assert.Equal("PASS-2", rest.NewTicketCode);
        Assert.Equal(combo.Listings[1], rest.ListingId);
        Assert.Empty(await db.PayoutTransactions.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task A_larger_combo_keeps_its_remaining_tickets_together_and_never_loses_money()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 133_333m, 77_777m], scanned: [1]);

        await ReportAsync(db, combo, "PASS-2");

        var (rest, split) = await OrdersAsync(db, combo);
        Assert.Equal("PASS-1,PASS-3", rest.NewTicketCode);
        Assert.Equal("qr-1,qr-3", rest.QrCodeData);
        Assert.Equal(EscrowStatus.Locked, rest.Status);
        Assert.Equal(combo.BundleId, rest.BundleId);
        Assert.Equal(combo.Total.Original, rest.OriginalTicketPrice + split.OriginalTicketPrice);
        Assert.Equal(combo.Total.BuyerFee, rest.BuyerFee + split.BuyerFee);
        Assert.Equal(combo.Total.SellerFee, rest.SellerFee + split.SellerFee);
        Assert.Equal(combo.Total.Paid, rest.TotalBuyerPaid + split.TotalBuyerPaid);
        Assert.Equal(combo.Total.Net, rest.NetSellerPayout + split.NetSellerPayout);
        foreach (var order in new[] { rest, split })
        {
            Assert.Equal(order.OriginalTicketPrice + order.BuyerFee, order.TotalBuyerPaid);
            Assert.Equal(order.OriginalTicketPrice - order.SellerFee, order.NetSellerPayout);
        }
    }

    [Fact]
    public async Task Each_reported_ticket_gets_its_own_order_reference()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 100_000m, 100_000m], scanned: []);

        await ReportAsync(db, combo, "PASS-1");
        await ReportAsync(db, combo, "PASS-2");

        var references = await db.EscrowTransactions.AsNoTracking().OrderBy(e => e.PaymentReference)
            .Select(e => e.PaymentReference + ":" + e.NewTicketCode).ToListAsync();
        Assert.Equal(["TSCOMBO001:PASS-3", "TSCOMBO001-1:PASS-1", "TSCOMBO001-2:PASS-2"], references);
    }

    [Fact]
    public async Task Approving_the_report_refunds_only_that_ticket()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 150_000m], scanned: [1]);
        var response = await ReportAsync(db, combo, "PASS-2");

        var staff = new StubUser(Guid.NewGuid(), "Admin");
        await OrganizerReviewTestFlow.CompleteAsync(db, response.DisputeId, staff, "REFUND_RECOMMENDED");
        await new ResolveDisputeCommandHandler(
            db,
            staff,
            ResolveDisputeCommandHandlerTests.CreateOrganizerGatewayMock().Object).Handle(
            new ResolveDisputeCommand { DisputeId = response.DisputeId, Decision = DisputeDecision.Approve, Reason = "Vé lỗi" },
            CancellationToken.None);
        db.ChangeTracker.Clear();

        var (rest, split) = await OrdersAsync(db, combo);
        Assert.Equal(EscrowStatus.RefundQueued, split.Status);
        Assert.Equal(157_500m, (await db.Disputes.AsNoTracking().SingleAsync()).RefundAmount);
        Assert.Equal(EscrowStatus.Releasing, rest.Status);
        Assert.Equal(TicketStatus.Used, await TicketStatusAsync(db, "PASS-1"));
        Assert.Equal(TicketStatus.Cancelled, await TicketStatusAsync(db, "PASS-2"));
    }

    [Fact]
    public async Task A_scanned_ticket_cannot_be_reported()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 150_000m], scanned: [1]);

        var error = await Assert.ThrowsAsync<BusinessRuleViolationException>(() => ReportAsync(db, combo, "PASS-1"));

        Assert.Contains("PASS-1", error.Message);
        Assert.Contains("has already been scanned at venue entrance", error.Message);
        await AssertUntouchedAsync(db, combo);
    }

    [Fact]
    public async Task A_ticket_of_another_order_cannot_be_reported()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 150_000m], scanned: []);

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => ReportAsync(db, combo, "PASS-9"));

        await AssertUntouchedAsync(db, combo);
    }

    [Fact]
    public async Task Reporting_every_ticket_freezes_the_whole_order_without_splitting()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 150_000m], scanned: []);

        await ReportAsync(db, combo, "pass-2", "PASS-1", "PASS-1");

        var order = await db.EscrowTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(EscrowStatus.Disputed, order.Status);
        Assert.Equal(262_500m, order.TotalBuyerPaid);
        Assert.Equal("PASS-1,PASS-2", order.NewTicketCode);
    }

    [Fact]
    public async Task An_order_already_being_paid_out_cannot_be_split()
    {
        await using var db = CreateDb();
        var combo = await SeedComboAsync(db, [100_000m, 150_000m], scanned: [], status: EscrowStatus.Releasing);

        await Assert.ThrowsAsync<DisputeDeadlineExpiredException>(() => ReportAsync(db, combo, "PASS-2"));

        Assert.Equal(1, await db.EscrowTransactions.CountAsync());
        Assert.Empty(await db.Disputes.AsNoTracking().ToListAsync());
    }

    private static async Task<CreateDisputeResponse> ReportAsync(TicketShieldDbContext db, Combo combo, params string[] codes)
    {
        db.ChangeTracker.Clear();
        var settler = new EscrowPayoutSettler(db, new EscrowSettlementCas(db));
        var handler = new CreateDisputeCommandHandler(db, new StubUser(combo.BuyerId), settler);
        var result = await handler.Handle(new CreateDisputeCommand
        {
            EscrowId = combo.EscrowId,
            Reason = "Cổng báo vé không hợp lệ",
            TicketCodes = codes.ToList()
        }, CancellationToken.None);
        db.ChangeTracker.Clear();
        return result.Data!;
    }

    private static async Task<(EscrowTransaction Remaining, EscrowTransaction Split)> OrdersAsync(TicketShieldDbContext db, Combo combo)
    {
        var orders = await db.EscrowTransactions.AsNoTracking().ToListAsync();
        Assert.Equal(2, orders.Count);
        return (orders.Single(e => e.Id == combo.EscrowId), orders.Single(e => e.Id != combo.EscrowId));
    }

    private static async Task AssertUntouchedAsync(TicketShieldDbContext db, Combo combo)
    {
        var order = await db.EscrowTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(EscrowStatus.Locked, order.Status);
        Assert.Equal(combo.Total.Paid, order.TotalBuyerPaid);
        Assert.Empty(await db.Disputes.AsNoTracking().ToListAsync());
    }

    private static (decimal, decimal, decimal, decimal, decimal) Money(EscrowTransaction e) =>
        (e.OriginalTicketPrice, e.BuyerFee, e.SellerFee, e.TotalBuyerPaid, e.NetSellerPayout);

    private static Task<List<Guid>> LinkedListingsAsync(TicketShieldDbContext db, Guid escrowId) =>
        db.EscrowTransactionListings.AsNoTracking().Where(l => l.EscrowId == escrowId).Select(l => l.ListingId).ToListAsync();

    private static Task<TicketStatus> TicketStatusAsync(TicketShieldDbContext db, string code) =>
        db.Tickets.AsNoTracking().Where(t => t.TicketCode == code).Select(t => t.Status).SingleAsync();

    private static TicketShieldDbContext CreateDb()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var db = new TicketShieldDbContext(new DbContextOptionsBuilder<TicketShieldDbContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        return db;
    }

    private sealed record Totals(decimal Original, decimal BuyerFee, decimal SellerFee, decimal Paid, decimal Net);

    private sealed record Combo(Guid EscrowId, Guid BuyerId, Guid BundleId, IReadOnlyList<Guid> Listings, Totals Total);

    /// <summary>Combo đã mua xong. <paramref name="scanned"/> là số thứ tự (từ 1) các vé đã qua cổng.</summary>
    private static async Task<Combo> SeedComboAsync(
        TicketShieldDbContext db, decimal[] prices, int[] scanned, EscrowStatus status = EscrowStatus.Locked)
    {
        var seller = new ShadowUser
        {
            Id = Guid.NewGuid(), Email = "seller@test.local", FullName = "Seller",
            PayoutBankCode = "MB", PayoutAccountNumber = "0938434102", PayoutAccountName = "SELLER"
        };
        var buyer = new ShadowUser
        {
            Id = Guid.NewGuid(), Email = "buyer@test.local", FullName = "Buyer",
            PayoutBankCode = "VCB", PayoutAccountNumber = "123456789"
        };
        var organizer = new Organizer { Id = Guid.NewGuid(), Name = "Organizer", OfficialEmail = "org@test.local" };
        var concert = new Event
        {
            Id = Guid.NewGuid(), OrganizerId = organizer.Id, Name = "Concert", Venue = "Hall",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(10), EventEndAt = DateTimeOffset.UtcNow.AddDays(10).AddHours(2),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(9)
        };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = concert.Id, TierName = "GA", OriginalPrice = 100_000m };
        db.AddRange(seller, buyer, organizer, concert, tier);

        var bundleId = Guid.NewGuid();
        var listings = new List<ResaleListing>();
        for (var i = 1; i <= prices.Length; i++)
        {
            var sold = new Ticket
            {
                Id = Guid.NewGuid(), EventId = concert.Id, TierId = tier.Id, CurrentOwnerId = seller.Id,
                TicketCode = $"OLD-{i}", OriginalPrice = prices[i - 1], Status = TicketStatus.Transferred
            };
            listings.Add(new ResaleListing
            {
                Id = Guid.NewGuid(), EventId = concert.Id, TierId = tier.Id, SellerId = seller.Id, TicketId = sold.Id,
                OriginalTicketCode = sold.TicketCode, OriginalPrice = prices[i - 1], ResalePrice = prices[i - 1],
                ListingStatus = ListingStatus.Sold, BundleId = bundleId, BundleTotalTickets = prices.Length,
                SeatZone = $"Seat {i}", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
            });
            db.Add(sold);
            db.Add(new Ticket
            {
                Id = Guid.NewGuid(), EventId = concert.Id, TierId = tier.Id, CurrentOwnerId = buyer.Id, PreviousTicketId = sold.Id,
                TicketCode = $"PASS-{i}", OriginalPrice = prices[i - 1],
                Status = scanned.Contains(i) ? TicketStatus.Used : TicketStatus.Valid
            });
        }
        db.AddRange(listings);

        var buyerFees = prices.Select(p => Math.Round(p * 0.05m)).ToArray();
        var sellerFees = prices.Select(p => Math.Round(p * 0.10m)).ToArray();
        var total = new Totals(prices.Sum(), buyerFees.Sum(), sellerFees.Sum(),
            prices.Sum() + buyerFees.Sum(), prices.Sum() - sellerFees.Sum());
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = listings[^1].Id, BundleId = bundleId, BuyerId = buyer.Id, SellerId = seller.Id,
            OriginalTicketPrice = total.Original, BuyerFee = total.BuyerFee, SellerFee = total.SellerFee,
            TotalBuyerPaid = total.Paid, NetSellerPayout = total.Net,
            PaymentReference = "TSCOMBO001", BankTransactionReference = "FT-1", Status = status, InSettlementBuffer = true,
            UnlockAt = UnlockAt, TransferredAt = UnlockAt.AddHours(-24), CreatedAt = UnlockAt.AddHours(-25),
            NewTicketCode = string.Join(",", Enumerable.Range(1, prices.Length).Select(i => $"PASS-{i}")),
            QrCodeData = string.Join(",", Enumerable.Range(1, prices.Length).Select(i => $"qr-{i}"))
        };
        db.Add(escrow);
        db.AddRange(listings.Select(l => new EscrowTransactionListing { Id = Guid.NewGuid(), EscrowId = escrow.Id, ListingId = l.Id }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new Combo(escrow.Id, buyer.Id, bundleId, listings.Select(l => l.Id).ToList(), total);
    }

    private sealed class StubUser(Guid userId, string role = "User") : ICurrentUserService
    {
        public Guid? UserId => userId;
        public string? Email => "user@test.local";
        public string? Role => role;
        public bool IsAuthenticated => true;
    }
}
