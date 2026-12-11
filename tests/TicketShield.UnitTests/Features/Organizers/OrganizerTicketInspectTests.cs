using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MockOrganizer.API.Controllers;
using MockOrganizer.API.Data;
using MockOrganizer.API.Entities;
using MockOrganizer.API.Models;
using MockOrganizer.API.Resale;
using TicketShield.Application.Features.Organizers.Queries.GetOrganizerTicketResaleTimeline;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.UnitTests.Features.Organizers;

public class OrganizerTicketInspectTests
{
    [Fact]
    public async Task GenerateTicket_CustomFormWithQuantity_CreatesConfiguredTicketsAndMappings()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        await using var db = new OrganizerDbContext(new DbContextOptionsBuilder<OrganizerDbContext>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();

        await using var store = new ResaleStore(new DbContextOptionsBuilder<ResaleStore>().UseInMemoryDatabase(Guid.NewGuid().ToString("D")).Options);
        var resaleOpts = new ResaleOptions { HmacKey = new string('h', 32) };
        var controller = new OrganizerPortalController(db, store, resaleOpts)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var startAt = new DateTimeOffset(2026, 12, 25, 13, 0, 0, TimeSpan.Zero);
        var result = await controller.GenerateTicket(new GenerateTicketRequest
        {
            TicketCode = "FEST-VIP",
            EventId = "atsh-2026",
            TierId = "vip-a",
            EventName = "Year End Festival",
            EventStartAt = startAt,
            SeatZone = "VIP A",
            OriginalPrice = 1_800_000m,
            OwnerName = "Le Van A",
            OwnerEmail = "a@test.com",
            OwnerPhone = "0901234567",
            Quantity = 3
        });

        Assert.IsType<OkObjectResult>(result);
        var saved = await db.MockTickets.OrderBy(t => t.TicketCode).ToListAsync();
        Assert.Equal(3, saved.Count);
        Assert.Equal("FEST-VIP-01", saved[0].TicketCode);
        Assert.Equal("FEST-VIP-03", saved[2].TicketCode);
        Assert.All(saved, t =>
        {
            Assert.Equal("Year End Festival", t.EventName);
            Assert.Equal(startAt, t.EventStartAt);
            Assert.Equal(1_800_000m, t.OriginalPrice);
            Assert.Equal("0901234567", t.OwnerPhone);
            Assert.True(resaleOpts.TicketMappings.ContainsKey(t.TicketCode));
        });
    }

    [Fact]
    public async Task InspectTicket_TracesFullOwnershipChain_PrimaryOrder_AndGateLogs()
    {
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        await using var db = new OrganizerDbContext(new DbContextOptionsBuilder<OrganizerDbContext>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();

        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var orgId = Guid.NewGuid();
        var f0 = new MockTicket
        {
            Id = Guid.NewGuid(),
            OrganizerId = orgId,
            TicketCode = "CONCERT-001",
            EventName = "Live Show",
            EventStartAt = now.AddDays(5),
            SeatZone = "VIP",
            OriginalPrice = 2_000_000m,
            OwnerName = "Original Owner",
            OwnerEmail = "f0@test.com",
            OwnerPhone = "0901111111",
            Status = "TRANSFERRED",
            CreatedAt = now.AddDays(-2),
            UpdatedAt = now.AddDays(-1)
        };
        var f1 = new MockTicket
        {
            Id = Guid.NewGuid(),
            OrganizerId = orgId,
            TicketCode = "CONCERT-001-TR-AAAA1111",
            PreviousTicketCode = "CONCERT-001",
            EventName = "Live Show",
            EventStartAt = now.AddDays(5),
            SeatZone = "VIP",
            OriginalPrice = 2_000_000m,
            OwnerName = "Second Owner",
            OwnerEmail = "f1@test.com",
            OwnerPhone = "0902222222",
            Status = "VALID",
            TransferredAt = now.AddDays(-1),
            CreatedAt = now.AddDays(-1),
            UpdatedAt = now.AddDays(-1)
        };
        var order = new MockOrder
        {
            Id = Guid.NewGuid(),
            EventId = "live-show",
            TierId = Guid.NewGuid(),
            TierName = "VIP",
            Quantity = 1,
            UnitPrice = 2_000_000m,
            TotalAmount = 2_000_000m,
            BuyerEmail = "f0@test.com",
            Status = "SUCCESS",
            CreatedAt = now.AddDays(-2)
        };
        var gateLog = new GateAccessLog
        {
            Id = Guid.NewGuid(),
            TicketCode = f1.TicketCode,
            GateName = "Gate A1",
            ScanResult = "SUCCESS",
            ScanId = "scan-1",
            ScannedAt = now
        };
        db.MockTickets.AddRange(f0, f1);
        db.MockOrders.Add(order);
        db.GateAccessLogs.Add(gateLog);
        await db.SaveChangesAsync();

        await using var store = new ResaleStore(new DbContextOptionsBuilder<ResaleStore>().UseInMemoryDatabase(Guid.NewGuid().ToString("D")).Options);
        var controller = new OrganizerPortalController(db, store, new ResaleOptions { HmacKey = new string('h', 32) })
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var res = await controller.InspectTicket(f1.TicketCode);
        var ok = Assert.IsType<OkObjectResult>(res);
        var payload = Assert.IsType<TicketInspectResponse>(ok.Value);

        Assert.Equal(2, payload.OwnershipChain.Count);
        Assert.Equal("F0", payload.OwnershipChain[0].Generation);
        Assert.Equal("Original Owner", payload.OwnershipChain[0].OwnerName);
        Assert.Equal("F1", payload.OwnershipChain[1].Generation);
        Assert.Equal("Second Owner", payload.OwnershipChain[1].OwnerName);
        Assert.True(payload.OwnershipChain[1].IsCurrent);
        Assert.NotNull(payload.PrimaryOrder);
        Assert.Equal(order.Id, payload.PrimaryOrder!.OrderId);
        Assert.Single(payload.GateAccessLogs);
        Assert.Equal("Gate A1", payload.GateAccessLogs[0].GateName);
    }

    [Fact]
    public async Task CoreResaleTimelineQuery_ReturnsBuyerPaymentDate_TransferDate_AndPayoutDate()
    {
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("D"))
            .Options;
        await using var db = new TicketShieldDbContext(options);

        var now = new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event
        {
            Id = Guid.NewGuid(), OrganizerId = org.Id, Name = "Mega Show", Venue = "Stadium",
            EventStartAt = now.AddDays(3), EventEndAt = now.AddDays(3).AddHours(3), ResaleDeadline = now.AddDays(2), Organizer = org
        };
        var tier = new TicketShield.Domain.Entities.TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "VIP", OriginalPrice = 1_000_000m, Event = ev };
        var seller = new ShadowUser { Id = Guid.NewGuid(), FullName = "Seller A", Email = "seller@test.com" };
        var buyer = new ShadowUser { Id = Guid.NewGuid(), FullName = "Buyer B", Email = "buyer@test.com", PhoneNumber = "0912345678" };
        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id,
            OriginalTicketCode = "ORIG-100", OriginalPrice = 1_000_000m, ResalePrice = 1_000_000m,
            ListingStatus = ListingStatus.Sold, Event = ev, Tier = tier, Seller = seller
        };
        var escrowId = Guid.NewGuid();
        var payout = new PayoutTransaction
        {
            Id = Guid.NewGuid(),
            EscrowId = escrowId,
            SellerId = seller.Id,
            PayoutCode = "PAY-100",
            Amount = 950_000m,
            Status = PayoutStatus.Success,
            ProcessedAt = now.AddHours(-1)
        };
        var escrow = new EscrowTransaction
        {
            Id = escrowId,
            ListingId = listing.Id,
            BuyerId = buyer.Id,
            SellerId = seller.Id,
            OriginalTicketPrice = 1_000_000m,
            BuyerFee = 50_000m,
            SellerFee = 50_000m,
            TotalBuyerPaid = 1_050_000m,
            NetSellerPayout = 950_000m,
            PaymentReference = "TS11223344",
            NewTicketCode = "ORIG-100-TR-NEW1",
            RecipientName = "Buyer B",
            RecipientEmail = "buyer@test.com",
            RecipientPhone = "0988777666",
            Status = EscrowStatus.Released,
            TransferredAt = now.AddHours(-5),
            Listing = listing,
            Buyer = buyer,
            Seller = seller,
            PayoutTransaction = payout
        };
        var incoming = new IncomingTransfer
        {
            Id = Guid.NewGuid(),
            EscrowId = escrowId,
            PaymentReference = "TS11223344",
            BankReference = "FT-100",
            Amount = 1_050_000m,
            TransactionDate = now.AddHours(-6)
        };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(seller, buyer);
        db.ResaleListings.Add(listing);
        db.PayoutTransactions.Add(payout);
        db.EscrowTransactions.Add(escrow);
        db.IncomingTransfers.Add(incoming);
        await db.SaveChangesAsync();

        var handler = new GetOrganizerTicketResaleTimelineQueryHandler(db);
        var response = await handler.Handle(new GetOrganizerTicketResaleTimelineQuery("ORIG-100-TR-NEW1"), CancellationToken.None);

        Assert.True(response.Success);
        var entry = Assert.Single(response.Data!.Transactions);
        Assert.Equal("ORIG-100", entry.OriginalTicketCode);
        Assert.Equal("0988777666", entry.RecipientPhone);
        Assert.Equal(now.AddHours(-6), entry.BuyerPaidAt);
        Assert.Equal(now.AddHours(-5), entry.TransferredAt);
        Assert.Equal(now.AddHours(-1), entry.PayoutCompletedAt);
    }
}
