using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Helpers;
using TicketShield.Application.Features.Admin.Attention;
using TicketShield.Application.Features.Admin.Transactions.Queries.GetAdminTransactions;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.UnitTests.Features;

/// <summary>Admin redesign: the Transactions tabs (where the money is) and the Dashboard "Needs attention" block.</summary>
public class AdminMoneyStageAndAttentionTests
{
    [Theory]
    [InlineData(EscrowStatus.Pending, null, MoneyStage.NotPaid)]
    [InlineData(EscrowStatus.Expired, null, MoneyStage.NotPaid)]
    [InlineData(EscrowStatus.Cancelled, null, MoneyStage.NotPaid)]
    [InlineData(EscrowStatus.Locked, null, MoneyStage.Held)]
    [InlineData(EscrowStatus.Locked, PayoutStatus.Failed, MoneyStage.PayingOut)]
    [InlineData(EscrowStatus.Releasing, PayoutStatus.Processing, MoneyStage.PayingOut)]
    [InlineData(EscrowStatus.Released, PayoutStatus.Success, MoneyStage.PaidOut)]
    [InlineData(EscrowStatus.RefundQueued, null, MoneyStage.Refund)]
    [InlineData(EscrowStatus.Refunded, null, MoneyStage.Refund)]
    [InlineData(EscrowStatus.Disputed, null, MoneyStage.Dispute)]
    [InlineData(EscrowStatus.TransferNeedsReview, null, MoneyStage.Review)]
    public void EveryOrderIsInExactlyOneStage(EscrowStatus status, PayoutStatus? payout, MoneyStage expected)
    {
        Assert.Equal(expected, MoneyStages.Of(status, payout));
    }

    [Fact]
    public async Task StageTab_FiltersRowsAndSummary_ButCountsStayForEveryTab()
    {
        await using var db = CreateDb();
        var seed = await SeedAsync(db);
        var handler = new GetAdminTransactionsQueryHandler(db);

        var all = (await handler.Handle(new GetAdminTransactionsQuery(), CancellationToken.None)).Data!;
        var held = (await handler.Handle(new GetAdminTransactionsQuery { Stage = MoneyStage.Held }, CancellationToken.None)).Data!;

        Assert.Equal(all.StageCounts, held.StageCounts);
        Assert.Equal(1, held.StageCounts["Held"]);
        Assert.Equal(1, held.StageCounts["PayingOut"]);
        Assert.Equal(1, held.StageCounts["Dispute"]);
        Assert.Equal(1, held.StageCounts["NotPaid"]);
        Assert.Equal(0, held.StageCounts["PaidOut"]);
        Assert.Equal(all.Transactions.TotalCount, held.StageCounts.Values.Sum());

        var row = Assert.Single(held.Transactions.Items);
        Assert.Equal(seed.Held.Id, row.EscrowId);
        Assert.Equal(MoneyStage.Held, row.Stage);
        Assert.Equal(seed.Held.TotalBuyerPaid, held.Summary.TotalInflowAmount);
    }

    [Fact]
    public async Task Rows_CarryTheNextAutomaticAction()
    {
        await using var db = CreateDb();
        var seed = await SeedAsync(db);
        var handler = new GetAdminTransactionsQueryHandler(db);

        var items = (await handler.Handle(new GetAdminTransactionsQuery(), CancellationToken.None)).Data!.Transactions.Items;

        var failed = items.Single(i => i.EscrowId == seed.FailedPayout.Id);
        Assert.Equal(MoneyStage.PayingOut, failed.Stage);
        Assert.Equal(seed.FailedPayoutUpdatedAt.AddHours(1), failed.PayoutNextRetryAt);

        var disputed = items.Single(i => i.EscrowId == seed.Disputed.Id);
        Assert.Equal(seed.DisputeOpenedAt.AddHours(72), disputed.DisputeAutoDecideAt);

        Assert.All(items.Where(i => i.EscrowId != seed.FailedPayout.Id), i => Assert.Null(i.PayoutNextRetryAt));
        Assert.All(items.Where(i => i.EscrowId != seed.Disputed.Id), i => Assert.Null(i.DisputeAutoDecideAt));
    }

    [Fact]
    public async Task EventFilter_KeepsOnlyThatEvent()
    {
        await using var db = CreateDb();
        var seed = await SeedAsync(db);
        var handler = new GetAdminTransactionsQueryHandler(db);

        var other = (await handler.Handle(new GetAdminTransactionsQuery { EventId = Guid.NewGuid() }, CancellationToken.None)).Data!;
        var same = (await handler.Handle(new GetAdminTransactionsQuery { EventId = seed.EventId }, CancellationToken.None)).Data!;

        Assert.Equal(0, other.Transactions.TotalCount);
        Assert.Equal(4, same.Transactions.TotalCount);
    }

    [Fact]
    public async Task Attention_ListsOnlyWaitingMoney_WithTheEarliestDeadline()
    {
        await using var db = CreateDb();
        var seed = await SeedAsync(db);
        var unmatchedAt = DateTimeOffset.UtcNow.AddHours(-10);
        db.IncomingTransfers.Add(new IncomingTransfer
        {
            Id = Guid.NewGuid(), BankReference = "FT-1", Amount = 50_000m, Content = "no code",
            MatchStatus = IncomingTransferStatus.Unmatched, CreatedAt = unmatchedAt
        });
        db.IncomingTransfers.Add(new IncomingTransfer
        {
            Id = Guid.NewGuid(), BankReference = "FT-2", Amount = 70_000m, Content = "matched",
            MatchStatus = IncomingTransferStatus.Matched
        });
        await db.SaveChangesAsync();

        var items = (await new GetAdminAttentionQueryHandler(db).Handle(new GetAdminAttentionQuery(), CancellationToken.None)).Data!.Items;

        Assert.Equal(new[] { "disputes", "unmatchedMoney", "payoutRetry" }, items.Select(i => i.Key).ToArray());
        var disputes = items.Single(i => i.Key == "disputes");
        Assert.Equal(1, disputes.Count);
        Assert.Equal(seed.DisputeOpenedAt.AddHours(72), disputes.NextActionAt);
        var unmatched = items.Single(i => i.Key == "unmatchedMoney");
        Assert.Equal(50_000m, unmatched.Amount);
        Assert.Equal(unmatchedAt.AddHours(72), unmatched.NextActionAt);
        var payout = items.Single(i => i.Key == "payoutRetry");
        Assert.Equal(seed.FailedPayoutUpdatedAt.AddHours(1), payout.NextActionAt);
        Assert.Equal(90_000m, payout.Amount);
    }

    [Fact]
    public async Task Attention_IsEmptyWhenNothingWaits()
    {
        await using var db = CreateDb();
        var items = (await new GetAdminAttentionQueryHandler(db).Handle(new GetAdminAttentionQuery(), CancellationToken.None)).Data!.Items;
        Assert.Empty(items);
    }

    private sealed record Seed(Guid EventId, EscrowTransaction Held, EscrowTransaction FailedPayout, DateTimeOffset FailedPayoutUpdatedAt,
        EscrowTransaction Disputed, DateTimeOffset DisputeOpenedAt);

    private static TicketShieldDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<TicketShieldDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<Seed> SeedAsync(TicketShieldDbContext db)
    {
        var organizer = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.local" };
        var ev = new Event
        {
            Id = Guid.NewGuid(), OrganizerId = organizer.Id, Name = "Show", Venue = "Hall",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(3), EventEndAt = DateTimeOffset.UtcNow.AddDays(3).AddHours(2),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(2)
        };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "GA", OriginalPrice = 100_000m };
        var buyer = new ShadowUser { Id = Guid.NewGuid(), FullName = "Buyer", Email = "buyer@test.local" };
        var seller = new ShadowUser { Id = Guid.NewGuid(), FullName = "Seller", Email = "seller@test.local", PayoutAccountNumber = "0123456789" };
        db.AddRange(organizer, ev, tier, buyer, seller);

        EscrowTransaction Order(EscrowStatus status, string code)
        {
            var listing = new ResaleListing
            {
                Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id, OriginalTicketCode = code,
                OriginalPrice = 100_000m, ResalePrice = 100_000m, ListingStatus = ListingStatus.Sold
            };
            var order = new EscrowTransaction
            {
                Id = Guid.NewGuid(), ListingId = listing.Id, BuyerId = buyer.Id, SellerId = seller.Id,
                OriginalTicketPrice = 100_000m, BuyerFee = 5_000m, SellerFee = 10_000m,
                TotalBuyerPaid = 105_000m, NetSellerPayout = 90_000m, Status = status, PaymentReference = "PAY-" + code
            };
            db.AddRange(listing, order);
            return order;
        }

        var held = Order(EscrowStatus.Locked, "A");
        var failed = Order(EscrowStatus.Locked, "B");
        var failedAt = DateTimeOffset.UtcNow.AddMinutes(-20);
        db.Add(new PayoutTransaction
        {
            Id = Guid.NewGuid(), EscrowId = failed.Id, SellerId = seller.Id, PayoutCode = "PO-B", Amount = 90_000m,
            Status = PayoutStatus.Failed, UpdatedAt = failedAt
        });
        var disputed = Order(EscrowStatus.Disputed, "C");
        var openedAt = DateTimeOffset.UtcNow.AddHours(-30);
        db.Add(new Dispute { Id = Guid.NewGuid(), EscrowId = disputed.Id, BuyerId = buyer.Id, DisputeCode = "D-1", Status = DisputeStatus.Open, CreatedAt = openedAt });
        Order(EscrowStatus.Expired, "D");

        await db.SaveChangesAsync();
        // SaveChanges may stamp UpdatedAt / CreatedAt: put the times the test reads back.
        db.PayoutTransactions.Single().UpdatedAt = failedAt;
        db.Disputes.Single().CreatedAt = openedAt;
        await db.SaveChangesAsync();
        return new Seed(ev.Id, held, failed, db.PayoutTransactions.Single().UpdatedAt, disputed, db.Disputes.Single().CreatedAt);
    }
}
