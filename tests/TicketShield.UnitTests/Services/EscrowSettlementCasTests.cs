using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Services;

namespace TicketShield.UnitTests.Services;

public class EscrowSettlementCasTests
{
    [Fact]
    public async Task TryBeginRelease_WhenEscrowIsLocked_MovesItToReleasing()
    {
        await using var db = CreateDb();
        var escrowId = await SeedEscrowAsync(db, EscrowStatus.Locked);
        var cas = new EscrowSettlementCas(db);

        var won = await cas.TryBeginReleaseAsync(escrowId);

        Assert.True(won);
        Assert.Equal(EscrowStatus.Releasing, await CurrentStatusAsync(db, escrowId));

        var message = await db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal("PayoutRequestedEvent", message.EventType);
        Assert.Contains(escrowId.ToString(), message.Payload);
        Assert.Contains($"IDEMP-{escrowId}-0", message.Payload);
    }

    [Fact]
    public async Task TryBeginRelease_WhenThereIsNothingToPay_ClosesTheOrderWithoutAPayout()
    {
        await using var db = CreateDb();
        var escrowId = await SeedEscrowAsync(db, EscrowStatus.Locked);
        await db.EscrowTransactions.Where(e => e.Id == escrowId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.NetSellerPayout, 0m));
        var cas = new EscrowSettlementCas(db);

        var won = await cas.TryBeginReleaseAsync(escrowId);

        // BR-L07 safety net: no payout of 0 is ever sent.
        Assert.False(won);
        Assert.Equal(EscrowStatus.Released, await CurrentStatusAsync(db, escrowId));
        Assert.False(await db.PayoutTransactions.AnyAsync());
        Assert.False(await db.OutboxMessages.AnyAsync());
    }

    [Fact]
    public async Task TryBeginRelease_WhenDisputeAlreadyWon_LeavesStatusDisputed()
    {
        await using var db = CreateDb();
        var escrowId = await SeedEscrowAsync(db, EscrowStatus.Locked);
        var cas = new EscrowSettlementCas(db);

        var disputeWon = await cas.TryBeginDisputeAsync(escrowId);
        var releaseWon = await cas.TryBeginReleaseAsync(escrowId);

        Assert.True(disputeWon);
        Assert.False(releaseWon);
        Assert.Equal(EscrowStatus.Disputed, await CurrentStatusAsync(db, escrowId));
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task TryBeginDispute_WhenReleaseAlreadyWon_LeavesStatusReleasing()
    {
        await using var db = CreateDb();
        var escrowId = await SeedEscrowAsync(db, EscrowStatus.Locked);
        var cas = new EscrowSettlementCas(db);

        var releaseWon = await cas.TryBeginReleaseAsync(escrowId);
        var disputeWon = await cas.TryBeginDisputeAsync(escrowId);

        Assert.True(releaseWon);
        Assert.False(disputeWon);
        Assert.Equal(EscrowStatus.Releasing, await CurrentStatusAsync(db, escrowId));
    }

    [Fact]
    public async Task TryBeginRelease_WhenTheAmountChangesJustBeforeItWins_PaysTheNewAmount()
    {
        // A per-ticket dispute splits the order and commits between the read and the status change.
        await using var db = CreateDb(new ShrinkPayoutBeforeStatusUpdate());
        var escrowId = await SeedEscrowAsync(db, EscrowStatus.Locked);

        Assert.True(await new EscrowSettlementCas(db).TryBeginReleaseAsync(escrowId));

        Assert.Equal(1_234m, (await db.PayoutTransactions.AsNoTracking().SingleAsync()).Amount);
    }

    private sealed class ShrinkPayoutBeforeStatusUpdate : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"EscrowTransactions\"", StringComparison.OrdinalIgnoreCase) ||
                command.CommandText.StartsWith("UPDATE \"escrow_transactions\"", StringComparison.OrdinalIgnoreCase))
            {
                await using var split = command.Connection!.CreateCommand();
                split.Transaction = command.Transaction;
                split.CommandText = command.CommandText.Contains("escrow_transactions")
                    ? "UPDATE escrow_transactions SET net_seller_payout = '1234.0'"
                    : "UPDATE \"EscrowTransactions\" SET \"NetSellerPayout\" = '1234.0'";
                await split.ExecuteNonQueryAsync(cancellationToken);
            }
            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static TicketShieldDbContext CreateDb(params IInterceptor[] interceptors)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptors)
            .Options;
        var db = new TicketShieldDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static async Task<Guid> SeedEscrowAsync(TicketShieldDbContext db, EscrowStatus status)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var organizer = new Organizer
        {
            Id = Guid.NewGuid(),
            Name = "Organizer",
            OfficialEmail = $"org-{suffix}@test.local"
        };
        var seller = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = $"seller-{suffix}@test.local",
            FullName = "Seller",
            PayoutBankCode = "MB",
            PayoutAccountNumber = "0938434102",
            PayoutAccountName = "SELLER"
        };
        var buyer = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = $"buyer-{suffix}@test.local",
            FullName = "Buyer"
        };
        var concert = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = organizer.Id,
            Name = "Concert",
            Venue = "Hall",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(10),
            EventEndAt = DateTimeOffset.UtcNow.AddDays(10).AddHours(2),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(9)
        };
        var tier = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierName = "GA",
            OriginalPrice = 100_000m
        };
        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierId = tier.Id,
            CurrentOwnerId = seller.Id,
            TicketCode = $"TCK-{suffix}",
            OriginalPrice = 100_000m,
            Status = TicketStatus.Transferred
        };
        db.Tickets.Add(ticket);

        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierId = tier.Id,
            SellerId = seller.Id,
            TicketId = ticket.Id,
            Ticket = ticket,
            OriginalTicketCode = $"TCK-{suffix}",
            OriginalPrice = 100_000m,
            ResalePrice = 100_000m,
            ListingStatus = ListingStatus.Sold
        };
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listing.Id,
            BuyerId = buyer.Id,
            SellerId = seller.Id,
            NetSellerPayout = 54_000m,
            Status = status,
            InSettlementBuffer = true
        };

        db.Organizers.Add(organizer);
        db.ShadowUsers.AddRange(seller, buyer);
        db.Events.Add(concert);
        db.TicketTiers.Add(tier);
        db.ResaleListings.Add(listing);
        db.EscrowTransactions.Add(escrow);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return escrow.Id;
    }

    private static async Task<EscrowStatus> CurrentStatusAsync(TicketShieldDbContext db, Guid escrowId)
    {
        db.ChangeTracker.Clear();
        var escrow = await db.EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == escrowId);
        return escrow.Status;
    }
}
