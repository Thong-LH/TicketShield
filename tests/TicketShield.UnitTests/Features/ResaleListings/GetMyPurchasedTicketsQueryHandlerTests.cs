using Microsoft.EntityFrameworkCore;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.ResaleListings.Queries.GetMyPurchasedTickets;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Persistence;
using Xunit;

namespace TicketShield.UnitTests.Features.ResaleListings;

public class GetMyPurchasedTicketsQueryHandlerTests
{
    private static (TicketShieldDbContext dbContext, Guid buyerId, string buyerEmail) CreateTestFixture()
    {
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;

        var context = new TicketShieldDbContext(options);

        var buyerId = Guid.NewGuid();
        var buyerEmail = "buyer@test.com";

        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "seller@test.com", FullName = "Seller User" };
        var buyer = new ShadowUser { Id = buyerId, Email = buyerEmail, FullName = "Buyer User" };
        var organizer = new Organizer
        {
            Id = Guid.NewGuid(),
            Name = "Test Organizer",
            OfficialEmail = "organizer@test.com"
        };
        var testEvent = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = organizer.Id,
            Name = "Anh Trai Say Hi Concert",
            Venue = "My Dinh Stadium",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(15),
            EventEndAt = DateTimeOffset.UtcNow.AddDays(15).AddHours(3),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(14),
            Organizer = organizer
        };
        var tier = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierName = "SVIP",
            OriginalPrice = 1_500_000m,
            Event = testEvent
        };

        var listing = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = testEvent.Id,
            TierId = tier.Id,
            SellerId = seller.Id,
            OriginalTicketCode = "OLD-SELLER-TICKET-001",
            ResalePrice = 1_500_000m,
            ListingStatus = ListingStatus.Sold,
            Event = testEvent,
            Tier = tier,
            Seller = seller
        };

        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listing.Id,
            BuyerId = buyerId,
            SellerId = seller.Id,
            OriginalTicketPrice = 1_500_000m,
            BuyerFee = 50_000m,
            SellerFee = 50_000m,
            TotalBuyerPaid = 1_550_000m,
            NetSellerPayout = 1_450_000m,
            Status = EscrowStatus.Locked,
            PaymentReference = "TSBUYERPASS1",
            RecipientEmail = buyerEmail,
            RecipientName = "Buyer User",
            NewTicketCode = "BTC-AUTHENTIC-PASS-777",
            QrCodeData = "https://organizer.ticket/authentic-pass-777",
            Listing = listing,
            Buyer = buyer,
            Seller = seller
        };

        context.ShadowUsers.AddRange(seller, buyer);
        context.Organizers.Add(organizer);
        context.Events.Add(testEvent);
        context.TicketTiers.Add(tier);
        context.ResaleListings.Add(listing);
        context.EscrowTransactions.Add(escrow);
        context.SaveChanges();

        return (context, buyerId, buyerEmail);
    }

    [Fact]
    public async Task Handle_WhenUnauthenticated_ShouldThrowUnauthorizedException()
    {
        var (context, _, _) = CreateTestFixture();
        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns((Guid?)null);
        currentUserService.Setup(u => u.Email).Returns((string?)null);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);

        await Assert.ThrowsAsync<UnauthorizedException>(() =>
            handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None));
    }

    [Fact]
    public async Task Handle_WhenAuthenticated_ShouldReturnAuthenticBtcTicketCodeAndQrPayload()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);

        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Single(result.Data!);

        var ticket = result.Data!.First();
        Assert.Equal("BTC-AUTHENTIC-PASS-777", ticket.TicketPassCode);
        Assert.Equal("https://organizer.ticket/authentic-pass-777", ticket.QrCodeData);
        Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.TicketPassCode);
        Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.QrCodeData);
        Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.QrCodeImageUrl);
        Assert.DoesNotContain("TICKETSHIELD:OFFICIAL_PASS", ticket.QrCodeData);
        Assert.Equal("IN_ESCROW", ticket.Status);
    }

    [Fact]
    public async Task Handle_WhenEscrowIsPendingHold_ShouldNotReturnItAsPurchasedTicket()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var paid = context.EscrowTransactions.Single();
        paid.Status = EscrowStatus.Pending;
        paid.NewTicketCode = null;
        paid.QrCodeData = null;
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Empty(result.Data!);
    }

    [Fact]
    public async Task Handle_WhenPendingHoldExistsBesidePaidTicket_ShouldNotLeakSellerOriginalTicketCode()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var listing = context.ResaleListings.Single();
        var paid = context.EscrowTransactions.Single();

        context.EscrowTransactions.Add(new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listing.Id,
            BuyerId = buyerId,
            SellerId = listing.SellerId,
            OriginalTicketPrice = 1_500_000m,
            BuyerFee = 50_000m,
            SellerFee = 50_000m,
            TotalBuyerPaid = 1_550_000m,
            NetSellerPayout = 1_450_000m,
            Status = EscrowStatus.Pending,
            PaymentReference = "TSPENDHOLD1",
            RecipientEmail = buyerEmail,
            RecipientName = "Buyer User",
            NewTicketCode = null,
            QrCodeData = null,
            Listing = listing
        });
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Single(result.Data!);
        Assert.Equal(paid.Id, result.Data![0].EscrowId);
        Assert.All(result.Data, ticket =>
        {
            Assert.NotEqual("PENDING_PAYMENT", ticket.Status);
            Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.TicketPassCode);
            Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.QrCodeData);
            Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.QrCodeImageUrl);
        });
    }

    [Fact]
    public async Task Handle_WhenPaidButOrganizerCodeMissing_ShouldNotFallbackToSellerOriginalTicketCode()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var paid = context.EscrowTransactions.Single();
        paid.NewTicketCode = null;
        paid.QrCodeData = null;
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Single(result.Data!);
        var ticket = result.Data![0];
        Assert.Equal("IN_ESCROW", ticket.Status);
        Assert.True(string.IsNullOrWhiteSpace(ticket.TicketPassCode));
        Assert.True(string.IsNullOrWhiteSpace(ticket.QrCodeData));
        Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.TicketPassCode ?? string.Empty);
        Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.QrCodeData ?? string.Empty);
        Assert.DoesNotContain("OLD-SELLER-TICKET-001", ticket.QrCodeImageUrl ?? string.Empty);
    }

    [Theory]
    [InlineData(EscrowStatus.Refunded)]
    [InlineData(EscrowStatus.RefundQueued)]
    public async Task Handle_WhenEscrowIsRefundState_ShouldNotReturnAsPurchasedTicket(EscrowStatus refundStatus)
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var paid = context.EscrowTransactions.Single();
        paid.Status = refundStatus;
        paid.NewTicketCode = null;
        paid.QrCodeData = null;
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Empty(result.Data!);
    }

    [Fact]
    public async Task Handle_WhenHoldExpiredAndMarkedReleasedWithoutPayment_ShouldNotReturnAsPurchasedTicket()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var hold = context.EscrowTransactions.Single();
        hold.Status = EscrowStatus.Released;
        hold.NewTicketCode = null;
        hold.QrCodeData = null;
        hold.BankTransactionReference = null;
        hold.InSettlementBuffer = false;
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Empty(result.Data!);
    }

    [Fact]
    public async Task Handle_WhenReleasedAfterPaidSettlement_ShouldReturnValidTicket()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var paid = context.EscrowTransactions.Single();
        paid.Status = EscrowStatus.Released;
        paid.BankTransactionReference = "FT12345678";
        paid.InSettlementBuffer = false;
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Single(result.Data!);
        Assert.Equal("VALID", result.Data![0].Status);
        Assert.Equal("BTC-AUTHENTIC-PASS-777", result.Data![0].TicketPassCode);
    }

    [Fact]
    public async Task Handle_WhenPayoutIsReleasing_ShouldExposeReleasingStatusNotInEscrow()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var paid = context.EscrowTransactions.Single();
        paid.Status = EscrowStatus.Releasing;
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.NotNull(result.Data);
        Assert.Single(result.Data!);
        Assert.Equal("RELEASING", result.Data![0].Status);
    }

    [Fact]
    public async Task Handle_WhenBundleComesFromRealListings_ShouldReturnOneItemPerListingWithoutFabricatedCodes()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var escrow = context.EscrowTransactions.Single();
        var anchor = context.ResaleListings.Single();

        var bundleId = Guid.NewGuid();
        anchor.BundleId = bundleId;
        anchor.BundleTotalTickets = 3;
        anchor.IsBundleAllOrNothing = true;

        var siblings = new List<ResaleListing>();
        for (var i = 2; i <= 3; i++)
        {
            siblings.Add(new ResaleListing
            {
                Id = Guid.NewGuid(),
                EventId = anchor.EventId,
                TierId = anchor.TierId,
                SellerId = anchor.SellerId,
                OriginalTicketCode = $"OLD-SELLER-TICKET-00{i}",
                ResalePrice = 1_500_000m,
                ListingStatus = ListingStatus.Sold,
                BundleId = bundleId,
                BundleTotalTickets = 3,
                IsBundleAllOrNothing = true
            });
        }
        context.ResaleListings.AddRange(siblings);

        // BTC cấp 3 mã/3 QR thật, lưu theo thứ tự CreatedAt rồi Id.
        escrow.BundleId = bundleId;
        escrow.NewTicketCode = "BTC-REAL-PASS-1,BTC-REAL-PASS-2,BTC-REAL-PASS-3";
        escrow.QrCodeData = "https://organizer.ticket/real-1,https://organizer.ticket/real-2,https://organizer.ticket/real-3";
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        Assert.True(result.Success);
        var ticket = Assert.Single(result.Data!);
        Assert.Equal(3, ticket.BundleTotalTickets);
        Assert.NotNull(ticket.BundleItems);
        Assert.Equal(3, ticket.BundleItems!.Count);
        Assert.Equal(new[] { "BTC-REAL-PASS-1", "BTC-REAL-PASS-2", "BTC-REAL-PASS-3" },
            ticket.BundleItems!.Select(i => i.TicketCode).ToArray());
        Assert.Equal(new[] { "https://organizer.ticket/real-1", "https://organizer.ticket/real-2", "https://organizer.ticket/real-3" },
            ticket.BundleItems!.Select(i => i.QrCodeData).ToArray());
        Assert.Equal("BTC-REAL-PASS-1", ticket.TicketPassCode);
    }

    [Theory]
    [InlineData(EscrowStatus.Locked, true)]
    [InlineData(EscrowStatus.Releasing, false)]
    [InlineData(EscrowStatus.Released, false)]
    [InlineData(EscrowStatus.Disputed, false)]
    public async Task Handle_ShouldShowReleaseTimeOnlyWhileMoneyIsHeld(EscrowStatus status, bool showsReleaseTime)
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var unlockAt = new DateTimeOffset(2026, 12, 2, 1, 26, 0, TimeSpan.Zero);
        var escrow = context.EscrowTransactions.Single();
        escrow.Status = status;
        escrow.UnlockAt = unlockAt;
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Equal(status.ToString(), ticket.EscrowStatus);
        Assert.Equal(showsReleaseTime ? unlockAt : null, ticket.EscrowUnlockAt);
    }

    [Theory]
    [InlineData(1, "IN_ESCROW", "BTC-REAL-PASS-2")]
    [InlineData(2, "IN_ESCROW", "BTC-REAL-PASS-1")]
    [InlineData(3, "USED", "BTC-REAL-PASS-1")]
    public async Task Handle_WhenOnlyPartOfComboWasScanned_ShouldKeepTheComboUsable(int scannedMask, string expectedStatus, string expectedPass)
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var escrow = context.EscrowTransactions.Single();
        var first = context.ResaleListings.Single();
        first.BundleId = Guid.NewGuid();
        first.BundleTotalTickets = 2;
        first.SeatZone = "Seat 1";
        first.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        context.ResaleListings.Add(new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = first.EventId,
            TierId = first.TierId,
            SellerId = first.SellerId,
            OriginalTicketCode = "OLD-SELLER-TICKET-002",
            ResalePrice = 1_500_000m,
            ListingStatus = ListingStatus.Sold,
            BundleId = first.BundleId,
            BundleTotalTickets = 2,
            SeatZone = "Seat 2",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        escrow.BundleId = first.BundleId;
        escrow.NewTicketCode = "BTC-REAL-PASS-1,BTC-REAL-PASS-2";
        escrow.QrCodeData = "qr-1,qr-2";
        for (var i = 1; i <= 2; i++)
        {
            var scanned = (scannedMask & i) != 0;
            context.Tickets.Add(new Ticket
            {
                Id = Guid.NewGuid(),
                EventId = first.EventId,
                TierId = first.TierId,
                CurrentOwnerId = buyerId,
                TicketCode = $"BTC-REAL-PASS-{i}",
                SeatZone = $"Seat {i}",
                Status = scanned ? TicketStatus.Used : TicketStatus.Valid
            });
        }
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Equal(expectedStatus, ticket.Status);
        Assert.Equal(expectedPass, ticket.TicketPassCode);
        Assert.Equal(expectedPass.Replace("BTC-REAL-PASS-", "qr-"), ticket.QrCodeData);
        Assert.Equal(expectedPass.Replace("BTC-REAL-PASS-", "Seat "), ticket.SeatZone);
        Assert.Equal(
            new[] { (scannedMask & 1) != 0 ? "USED" : "IN_ESCROW", (scannedMask & 2) != 0 ? "USED" : "IN_ESCROW" },
            ticket.BundleItems!.Select(i => i.Status));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Handle_WhenBuyerPurchasedSelectedAmountOfThree_ShouldReturnExactlySelectedListings(int selectedCount)
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var escrow = context.EscrowTransactions.Single();
        var first = context.ResaleListings.Single();
        var bundleId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow.AddMinutes(-3);

        first.BundleId = bundleId;
        first.BundleTotalTickets = 3;
        first.IsBundleAllOrNothing = false;
        first.CreatedAt = createdAt;

        var listings = new List<ResaleListing> { first };
        for (var index = 2; index <= 3; index++)
        {
            listings.Add(new ResaleListing
            {
                Id = Guid.NewGuid(),
                EventId = first.EventId,
                TierId = first.TierId,
                SellerId = first.SellerId,
                OriginalTicketCode = $"OLD-SELLER-TICKET-00{index}",
                ResalePrice = 1_500_000m,
                ListingStatus = index <= selectedCount ? ListingStatus.Sold : ListingStatus.Verified,
                BundleId = bundleId,
                BundleTotalTickets = 3,
                IsBundleAllOrNothing = false,
                CreatedAt = createdAt.AddMinutes(index - 1)
            });
        }
        context.ResaleListings.AddRange(listings.Skip(1));

        escrow.BundleId = bundleId;
        escrow.NewTicketCode = string.Join(",", Enumerable.Range(1, selectedCount).Select(index => $"BTC-SELECTED-PASS-{index}"));
        escrow.QrCodeData = string.Join(",", Enumerable.Range(1, selectedCount).Select(index => $"https://organizer.ticket/selected-{index}"));
        context.EscrowTransactionListings.AddRange(listings.Take(selectedCount).Select(listing =>
            new EscrowTransactionListing { Id = Guid.NewGuid(), EscrowId = escrow.Id, ListingId = listing.Id }));
        context.SaveChanges();

        var handler = new GetMyPurchasedTicketsQueryHandler(context, CurrentUser(buyerId, buyerEmail));
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Equal(selectedCount, ticket.BundleItems!.Count);
        if (selectedCount == 1)
        {
            Assert.Null(ticket.BundleTotalTickets);
        }
        else
        {
            Assert.Equal(selectedCount, ticket.BundleTotalTickets);
        }
        Assert.Equal(listings.Take(selectedCount).Select(listing => listing.Id),
            ticket.BundleItems.Select(item => item.ListingId));
        Assert.Equal(Enumerable.Range(1, selectedCount).Select(index => $"BTC-SELECTED-PASS-{index}"),
            ticket.BundleItems.Select(item => item.TicketCode));
        Assert.DoesNotContain(ticket.BundleItems, item => listings.Skip(selectedCount).Any(listing => listing.Id == item.ListingId));
    }

    [Fact]
    public async Task Handle_WhenBundleHasNoRealListings_ShouldNotFabricateTicketCodes()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var escrow = context.EscrowTransactions.Single();

        // Escrow cũ ghi "3 vé" nhưng DB không có listing nào thuộc bundle -> không được bịa vé.
        escrow.BundleId = Guid.NewGuid();
        escrow.NewTicketCode = "BTC-AUTHENTIC-PASS-777";
        escrow.QrCodeData = "https://organizer.ticket/authentic-pass-777";
        context.SaveChanges();

        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(buyerId);
        currentUserService.Setup(u => u.Email).Returns(buyerEmail);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, currentUserService.Object);
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Empty(ticket.BundleItems!);
        Assert.Null(ticket.BundleTotalTickets);
        Assert.DoesNotContain("-T1", ticket.TicketPassCode);
        Assert.DoesNotContain("-T2", ticket.TicketPassCode);
        Assert.DoesNotContain("-T3", ticket.TicketPassCode);
        Assert.DoesNotContain(",", ticket.TicketPassCode);
    }

    [Fact]
    public async Task Handle_WhenSaleHasNoDispute_ShouldReturnEmptyDisputeId()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();

        var handler = new GetMyPurchasedTicketsQueryHandler(context, CurrentUser(buyerId, buyerEmail));
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Null(ticket.DisputeId);
    }

    [Theory]
    [InlineData(DisputeStatus.Open, EscrowStatus.Disputed)]
    [InlineData(DisputeStatus.Rejected, EscrowStatus.Releasing)]
    public async Task Handle_WhenBuyerFiledDispute_ShouldReturnSameDisputeIdBeforeAndAfterDecision(
        DisputeStatus disputeStatus,
        EscrowStatus escrowStatus)
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var disputeId = AddDispute(context, buyerId, disputeStatus, escrowStatus);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, CurrentUser(buyerId, buyerEmail));
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Equal(disputeId, ticket.DisputeId);
    }

    [Fact]
    public async Task Handle_WhenRecipientSeesDisputedSale_ShouldHideDisputeId()
    {
        var (context, buyerId, _) = CreateTestFixture();
        var paid = context.EscrowTransactions.Single();
        paid.RecipientEmail = "friend@test.com";
        context.SaveChanges();
        AddDispute(context, buyerId, DisputeStatus.Open, EscrowStatus.Disputed);

        var friendId = Guid.NewGuid();
        var handler = new GetMyPurchasedTicketsQueryHandler(context, CurrentUser(friendId, "friend@test.com"));
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Equal("DISPUTED", ticket.Status);
        Assert.Null(ticket.DisputeId);
    }

    [Fact]
    public async Task Handle_WhenRefundedThroughDispute_ShouldShowRowWithoutTicketCodeOrQr()
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var disputeId = AddDispute(context, buyerId, DisputeStatus.Resolved, EscrowStatus.Refunded);

        var handler = new GetMyPurchasedTicketsQueryHandler(context, CurrentUser(buyerId, buyerEmail));
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);

        var ticket = Assert.Single(result.Data!);
        Assert.Equal("REFUNDED", ticket.Status);
        Assert.Equal(disputeId, ticket.DisputeId);
        Assert.Empty(ticket.TicketPassCode);
        Assert.Empty(ticket.QrCodeData);
        Assert.Empty(ticket.QrCodeImageUrl);
        Assert.All(ticket.BundleItems, item =>
        {
            Assert.Empty(item.TicketCode);
            Assert.Empty(item.QrCodeData);
            Assert.Empty(item.QrCodeImageUrl);
        });
    }

    [Theory]
    [InlineData(EscrowStatus.RefundQueued, "CANCELLED")]
    [InlineData(EscrowStatus.Refunded, "REFUNDED")]
    public async Task Handle_WhenBundleRefundTargetsFirstPass_ShouldKeepTheOtherQr(
        EscrowStatus escrowStatus, string revokedStatus)
    {
        var (context, buyerId, buyerEmail) = CreateTestFixture();
        var escrow = context.EscrowTransactions.Single();
        var anchor = context.ResaleListings.Single();
        anchor.CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var sibling = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = anchor.EventId,
            TierId = anchor.TierId,
            SellerId = anchor.SellerId,
            OriginalTicketCode = "SELLER-PASS-2",
            ResalePrice = 400_000m,
            ListingStatus = ListingStatus.Sold,
            CreatedAt = DateTimeOffset.UtcNow
        };
        context.ResaleListings.Add(sibling);
        context.EscrowTransactionListings.AddRange(
            new EscrowTransactionListing { EscrowId = escrow.Id, ListingId = sibling.Id },
            new EscrowTransactionListing { EscrowId = escrow.Id, ListingId = anchor.Id });
        escrow.NewTicketCode = "REVOKED-PASS,VALID-PASS";
        escrow.QrCodeData = "REVOKED-QR,VALID-QR";
        var disputeId = AddDispute(context, buyerId, DisputeStatus.Resolved, escrowStatus);
        context.Disputes.Single(dispute => dispute.Id == disputeId).DisputedTicketCode = "REVOKED-PASS";
        await context.SaveChangesAsync();

        var handler = new GetMyPurchasedTicketsQueryHandler(context, CurrentUser(buyerId, buyerEmail));
        var result = await handler.Handle(new GetMyPurchasedTicketsQuery(), CancellationToken.None);
        var ticket = Assert.Single(result.Data!);

        Assert.Equal("VALID", ticket.Status);
        Assert.Equal("VALID-PASS", ticket.TicketPassCode);
        Assert.Equal("VALID-QR", ticket.QrCodeData);
        Assert.Collection(ticket.BundleItems,
            revoked =>
            {
                Assert.Equal(revokedStatus, revoked.Status);
                Assert.Empty(revoked.TicketCode);
                Assert.Empty(revoked.QrCodeData);
                Assert.Empty(revoked.QrCodeImageUrl);
            },
            retained => Assert.Equal("VALID-QR", retained.QrCodeData));
    }

    private static Guid AddDispute(TicketShieldDbContext context, Guid buyerId, DisputeStatus disputeStatus, EscrowStatus escrowStatus)
    {
        var paid = context.EscrowTransactions.Single();
        paid.Status = escrowStatus;
        var dispute = new Dispute
        {
            Id = Guid.NewGuid(),
            EscrowId = paid.Id,
            BuyerId = buyerId,
            DisputeCode = "DP-LIST",
            Status = disputeStatus,
            Resolution = disputeStatus == DisputeStatus.Resolved ? DisputeResolution.RefundBuyer : null
        };
        context.Disputes.Add(dispute);
        context.SaveChanges();
        return dispute.Id;
    }

    private static ICurrentUserService CurrentUser(Guid userId, string email)
    {
        var currentUserService = new Mock<ICurrentUserService>();
        currentUserService.Setup(u => u.UserId).Returns(userId);
        currentUserService.Setup(u => u.Email).Returns(email);
        return currentUserService.Object;
    }
}

