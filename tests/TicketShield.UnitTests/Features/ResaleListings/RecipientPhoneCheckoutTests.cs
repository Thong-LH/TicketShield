using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.FeeSettings.Models;
using TicketShield.Application.Features.Admin.Transactions.Queries.GetAdminTransactions;
using TicketShield.Application.Features.Disputes.Commands.CreateDispute;
using TicketShield.Application.Features.ResaleListings.Commands.HoldListingForPurchase;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Application.Features.ResaleListings.Queries.GetMyPurchasedTickets;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

public class RecipientPhoneCheckoutTests
{
    private sealed class MockCurrentUser(Guid userId, string email) : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Email { get; } = email;
        public string? FullName => "Test Buyer";
        public string? Role => "User";
        public bool IsAuthenticated => true;
    }

    private sealed class FixedFeeCalculator : IResaleFeeCalculator
    {
        public Task<ResaleFeeCalculationResult> CalculateFeeAsync(decimal resalePrice, bool isPrivate, CancellationToken ct = default)
            => Task.FromResult(new ResaleFeeCalculationResult
            {
                OriginalPrice = resalePrice,
                BuyerFee = Math.Round(resalePrice * 0.05m, 0),
                SellerFee = Math.Round(resalePrice * 0.03m, 0),
                TotalBuyerPaid = resalePrice + Math.Round(resalePrice * 0.05m, 0),
                NetSellerPayout = resalePrice - Math.Round(resalePrice * 0.03m, 0)
            });

        public void InvalidateCache() { }
    }

    private static (SqliteConnection connection, TicketShieldDbContext db) CreateRelationalDb()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseSqlite(connection)
            .Options;
        var db = new TicketShieldDbContext(options);
        db.Database.EnsureCreated();
        return (connection, db);
    }

    private static TicketShieldDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("D"))
            .Options;
        return new TicketShieldDbContext(options);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("0901234567", true)]
    [InlineData("+84912345678", true)]
    [InlineData("not-a-phone", false)]
    [InlineData("12345", false)]
    public void Validator_ChecksRecipientPhoneOnlyWhenProvided(string? phone, bool expectedValid)
    {
        var validator = new HoldListingForPurchaseCommandValidator();
        var cmd = new HoldListingForPurchaseCommand(Guid.NewGuid(), recipientPhone: phone);

        var result = validator.Validate(cmd);

        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public async Task HoldListing_PersistsProvidedRecipientPhone_OrFallsBackToBuyerPhoneNumber()
    {
        await using var db = CreateDb();
        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = org.Id,
            Name = "Show",
            Venue = "Arena",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(5),
            EventEndAt = DateTimeOffset.UtcNow.AddDays(5).AddHours(3),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(4),
            Organizer = org
        };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "GA", OriginalPrice = 500_000m, Event = ev };
        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "seller@test.com", FullName = "Seller" };
        var buyer = new ShadowUser { Id = Guid.NewGuid(), Email = "buyer@test.com", FullName = "Buyer", PhoneNumber = "0988777666" };
        var listing1 = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id,
            OriginalTicketCode = "TCK-PH-1", OriginalPrice = 500_000m, ResalePrice = 500_000m,
            ListingStatus = ListingStatus.Verified, CreatedAt = DateTimeOffset.UtcNow
        };
        var listing2 = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id,
            OriginalTicketCode = "TCK-PH-2", OriginalPrice = 500_000m, ResalePrice = 500_000m,
            ListingStatus = ListingStatus.Verified, CreatedAt = DateTimeOffset.UtcNow
        };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(seller, buyer);
        db.ResaleListings.AddRange(listing1, listing2);
        await db.SaveChangesAsync();

        var handler = new HoldListingForPurchaseCommandHandler(
            db,
            new FixedFeeCalculator(),
            new MockCurrentUser(buyer.Id, buyer.Email),
            Mock.Of<IVietQrService>());

        await handler.Handle(
            new HoldListingForPurchaseCommand(listing1.Id, recipientName: "Gift Friend", recipientEmail: "friend@test.com", recipientPhone: "0911222333"),
            CancellationToken.None);

        await handler.Handle(
            new HoldListingForPurchaseCommand(listing2.Id, recipientName: "Self", recipientEmail: buyer.Email),
            CancellationToken.None);

        var escrow1 = await db.EscrowTransactions.SingleAsync(e => e.ListingId == listing1.Id);
        var escrow2 = await db.EscrowTransactions.SingleAsync(e => e.ListingId == listing2.Id);

        Assert.Equal("0911222333", escrow1.RecipientPhone);
        Assert.Equal("0988777666", escrow2.RecipientPhone);
    }

    [Fact]
    public async Task ProcessSePayWebhook_PassesEscrowRecipientPhoneToTransferOwnership()
    {
        var (context, listing, escrow) = ProcessSePayWebhookCommandHandlerTests.CreateTestFixture("TS99887766", 550_000m);
        var buyer = await context.ShadowUsers.SingleAsync(u => u.Id == escrow.BuyerId);
        buyer.PhoneNumber = "0900000000";
        escrow.RecipientName = "Actual Recipient";
        escrow.RecipientEmail = "recipient@test.com";
        escrow.RecipientPhone = "0933444555";
        await context.SaveChangesAsync();

        var verification = new Mock<ITicketVerificationService>();
        verification.Setup(v => v.TransferOwnershipByListingId(
                listing.Id,
                buyer.Id,
                "recipient@test.com",
                "Actual Recipient",
                "0933444555",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransferOwnershipResponse
            {
                Outcome = TransferOutcome.Transferred,
                NewTicket = new TicketSnapshot
                {
                    Ticket = new TicketReference { TicketCode = "NEW-TCK-999" }
                }
            });

        var handler = new ProcessSePayWebhookCommandHandler(
            context,
            ticketVerificationService: verification.Object);

        await handler.Handle(new ProcessSePayWebhookCommand(new SePayWebhookRequest
        {
            Id = 50501,
            Gateway = "MBBank",
            TransferType = "in",
            TransferAmount = 550_000m,
            Content = "TS99887766 thanh toan"
        }), CancellationToken.None);

        verification.VerifyAll();
    }

    [Fact]
    public async Task Queries_ExposeRecipientPhone_OnPurchasedTicketAndAdminTransaction()
    {
        await using var db = CreateDb();
        var (buyer, _, _, escrow) = await SeedComboOrderAsync(db);

        var purchasedHandler = new GetMyPurchasedTicketsQueryHandler(db, new MockCurrentUser(buyer.Id, buyer.Email));
        var purchased = await purchasedHandler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);
        var ticketDto = Assert.Single(purchased.Data!);
        Assert.Equal("0977666555", ticketDto.RecipientPhone);

        var adminHandler = new GetAdminTransactionsQueryHandler(db);
        var admin = await adminHandler.Handle(new GetAdminTransactionsQuery(), CancellationToken.None);
        var adminDto = Assert.Single(admin.Data!.Transactions.Items);
        Assert.Equal("0977666555", adminDto.RecipientPhone);
    }

    [Fact]
    public async Task CreateDispute_PartialComboSplit_PreservesRecipientPhoneOnChildOrder()
    {
        var (connection, db) = CreateRelationalDb();
        await using var _conn = connection;
        await using var _db = db;
        var (buyer, _, _, escrow) = await SeedComboOrderAsync(db);

        var disputeHandler = new CreateDisputeCommandHandler(db, new MockCurrentUser(buyer.Id, buyer.Email));
        await disputeHandler.Handle(new CreateDisputeCommand
        {
            EscrowId = escrow.Id,
            Reason = "Ticket could not be scanned",
            TicketCodes = new List<string> { "NEW-1" }
        }, CancellationToken.None);

        var child = await db.EscrowTransactions.SingleAsync(e => e.Id != escrow.Id);
        Assert.Equal("0977666555", child.RecipientPhone);
    }

    private static async Task<(ShadowUser buyer, ResaleListing listing1, ResaleListing listing2, EscrowTransaction escrow)> SeedComboOrderAsync(TicketShieldDbContext db)
    {
        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event
        {
            Id = Guid.NewGuid(), OrganizerId = org.Id, Name = "Show", Venue = "Arena",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(5), EventEndAt = DateTimeOffset.UtcNow.AddDays(5).AddHours(3),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(4), Organizer = org
        };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "VIP", OriginalPrice = 500_000m, Event = ev };
        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "seller@test.com", FullName = "Seller" };
        var buyer = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = "buyer@test.com",
            FullName = "Buyer",
            PhoneNumber = "0900111222",
            PayoutBankCode = "VCB",
            PayoutAccountNumber = "1234567890",
            PayoutAccountName = "BUYER"
        };
        var ticket1 = new Ticket { Id = Guid.NewGuid(), TicketCode = "OLD-1", EventId = ev.Id, TierId = tier.Id, CurrentOwnerId = seller.Id, OriginalPrice = 500_000m, Status = TicketStatus.Transferred };
        var ticket2 = new Ticket { Id = Guid.NewGuid(), TicketCode = "OLD-2", EventId = ev.Id, TierId = tier.Id, CurrentOwnerId = seller.Id, OriginalPrice = 500_000m, Status = TicketStatus.Transferred };
        var newTicket1 = new Ticket { Id = Guid.NewGuid(), TicketCode = "NEW-1", PreviousTicketId = ticket1.Id, EventId = ev.Id, TierId = tier.Id, CurrentOwnerId = buyer.Id, OriginalPrice = 500_000m, Status = TicketStatus.Valid };
        var newTicket2 = new Ticket { Id = Guid.NewGuid(), TicketCode = "NEW-2", PreviousTicketId = ticket2.Id, EventId = ev.Id, TierId = tier.Id, CurrentOwnerId = buyer.Id, OriginalPrice = 500_000m, Status = TicketStatus.Valid };
        var listing1 = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id, TicketId = ticket1.Id,
            OriginalTicketCode = "OLD-1", OriginalPrice = 500_000m, ResalePrice = 500_000m,
            ListingStatus = ListingStatus.Sold, BundleId = Guid.NewGuid(), Event = ev, Tier = tier, Seller = seller
        };
        var listing2 = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id, TicketId = ticket2.Id,
            OriginalTicketCode = "OLD-2", OriginalPrice = 500_000m, ResalePrice = 500_000m,
            ListingStatus = ListingStatus.Sold, BundleId = listing1.BundleId, Event = ev, Tier = tier, Seller = seller
        };
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listing1.Id,
            BundleId = listing1.BundleId,
            BuyerId = buyer.Id,
            SellerId = seller.Id,
            OriginalTicketPrice = 1_000_000m,
            BuyerFee = 50_000m,
            SellerFee = 30_000m,
            TotalBuyerPaid = 1_050_000m,
            NetSellerPayout = 970_000m,
            Status = EscrowStatus.Locked,
            InSettlementBuffer = true,
            TransferredAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            DisputeDeadline = DateTimeOffset.UtcNow.AddHours(24),
            UnlockAt = DateTimeOffset.UtcNow.AddHours(24),
            RecipientName = "Friend Receiver",
            RecipientEmail = "friend@test.com",
            RecipientPhone = "0977666555",
            NewTicketCode = "NEW-1, NEW-2",
            QrCodeData = "NEW-1, NEW-2",
            PaymentReference = "TS88776655",
            BankTransactionReference = "SEP-1",
            Listing = listing1,
            Buyer = buyer,
            Seller = seller
        };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(seller, buyer);
        db.Tickets.AddRange(ticket1, ticket2, newTicket1, newTicket2);
        db.ResaleListings.AddRange(listing1, listing2);
        db.EscrowTransactions.Add(escrow);
        db.EscrowTransactionListings.AddRange(
            new EscrowTransactionListing { Id = Guid.NewGuid(), EscrowId = escrow.Id, ListingId = listing1.Id, BuyerFee = 25_000m, SellerFee = 15_000m },
            new EscrowTransactionListing { Id = Guid.NewGuid(), EscrowId = escrow.Id, ListingId = listing2.Id, BuyerFee = 25_000m, SellerFee = 15_000m });
        await db.SaveChangesAsync();
        return (buyer, listing1, listing2, escrow);
    }
}
