using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.API.Middlewares;
using TicketShield.Application.Common.Behaviors;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes;
using TicketShield.Application.Features.Disputes.OrganizerReview;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using TicketShield.Application.Features.Disputes.Queries.GetDisputes;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Contracts.Organizer.V1;

namespace TicketShield.UnitTests.Features.Disputes;

public class ResolveDisputeCommandHandlerTests
{
    [Theory]
    [InlineData(null, DisputeDecision.Approve)]
    [InlineData("PENDING", DisputeDecision.Approve)]
    [InlineData(null, DisputeDecision.Reject)]
    [InlineData("PENDING", DisputeDecision.Reject)]
    [InlineData(null, DisputeDecision.ResolveReleaseSeller)]
    [InlineData("PENDING", DisputeDecision.ResolveReleaseSeller)]
    public async Task Handle_WithoutOrganizerResponse_LeavesDisputeAndMoneyFrozen(string? organizerStatus, DisputeDecision decision)
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, accountNumber: "0123456789", organizerReviewStatus: organizerStatus);
        var gateway = CreateOrganizerGatewayMock();
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true), gateway);

        var error = await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(Command(seeded.DisputeId, decision, "Review complete"), CancellationToken.None));
        Assert.Contains("wait for their response", error.Message);
        db.ChangeTracker.Clear();
        var dispute = await db.Disputes.AsNoTracking().SingleAsync();
        Assert.Equal(DisputeStatus.Open, dispute.Status);
        Assert.Null(dispute.AdminNotes);
        Assert.Equal(EscrowStatus.Disputed, (await db.EscrowTransactions.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await db.PayoutTransactions.AsNoTracking().ToListAsync());
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
        gateway.Verify(service => service.InvalidateTicket(It.IsAny<InvalidateTicketRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_WhenModeratorApproves_RecordsFullRefundAndWritesNoPayout()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, recommendation: DisputeRecommendation.RecommendRejectFraud);
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Moderator", true));

        var result = await handler.Handle(Command(seeded.DisputeId, DisputeDecision.Approve, "  Vé lỗi thật  "), CancellationToken.None);

        db.ChangeTracker.Clear();
        var dispute = await db.Disputes.AsNoTracking().SingleAsync();
        var escrow = await db.EscrowTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(DisputeStatus.Resolved, dispute.Status);
        Assert.Equal(DisputeResolution.RefundBuyer, dispute.Resolution);
        Assert.Equal(550_000m, dispute.RefundAmount);
        Assert.Equal("Vé lỗi thật", dispute.AdminNotes);
        Assert.Equal(seeded.AdminId, dispute.ResolvedBy);
        Assert.NotNull(dispute.ResolvedAt);
        Assert.Equal(EscrowStatus.RefundQueued, escrow.Status);
        Assert.Equal(nameof(DisputeStatus.Resolved), result.Data!.DisputeStatus);
        Assert.Equal(nameof(EscrowStatus.RefundQueued), result.Data.EscrowStatus);
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Handle_WhenAdminApproves_RecordsFullRefundAndWritesNoPayout()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, recommendation: DisputeRecommendation.RecommendRejectFraud);
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        var result = await handler.Handle(Command(seeded.DisputeId, DisputeDecision.Approve, "  Vé lỗi thật  "), CancellationToken.None);

        db.ChangeTracker.Clear();
        var dispute = await db.Disputes.AsNoTracking().SingleAsync();
        var escrow = await db.EscrowTransactions.AsNoTracking().SingleAsync();
        Assert.Equal(DisputeStatus.Resolved, dispute.Status);
        Assert.Equal(DisputeResolution.RefundBuyer, dispute.Resolution);
        Assert.Equal(550_000m, dispute.RefundAmount);
        Assert.Equal("Vé lỗi thật", dispute.AdminNotes);
        Assert.Equal(seeded.AdminId, dispute.ResolvedBy);
        Assert.NotNull(dispute.ResolvedAt);
        Assert.Equal(EscrowStatus.RefundQueued, escrow.Status);
        Assert.Equal(nameof(DisputeStatus.Resolved), result.Data!.DisputeStatus);
        Assert.Equal(nameof(EscrowStatus.RefundQueued), result.Data.EscrowStatus);
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Handle_WhenOrganizerDoesNotConfirmInvalidation_RollsBackRefund()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, recommendation: DisputeRecommendation.RecommendRefund);
        var organizerGateway = new Mock<IOrganizerGateway>();
        organizerGateway
            .Setup(service => service.InvalidateTicket(It.IsAny<InvalidateTicketRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InvalidateTicketRequest request, CancellationToken _) => new InvalidateTicketResponse
            {
                Outcome = InvalidateOutcome.Unspecified,
                Ticket = request.Ticket
            });
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true), organizerGateway);

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(Command(seeded.DisputeId, DisputeDecision.Approve, "Approve refund"), CancellationToken.None));

        db.ChangeTracker.Clear();
        Assert.Equal(DisputeStatus.Open, (await db.Disputes.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(EscrowStatus.Disputed, (await db.EscrowTransactions.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Handle_WhenAdminApprovesPartialDisputeInBundle_RefundsFaultyTicketAndReleasesValidTicketPayoutToSeller()
    {
        await using var db = CreateDb(supportDisputeOrdering: true);
        var adminId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.local" };
        var concert = new Event
        {
            Id = Guid.NewGuid(),
            OrganizerId = org.Id,
            Name = "Concert",
            Venue = "Hall",
            EventStartAt = DateTimeOffset.UtcNow.AddDays(5),
            EventEndAt = DateTimeOffset.UtcNow.AddDays(5).AddHours(2),
            ResaleDeadline = DateTimeOffset.UtcNow.AddDays(4)
        };
        var tier = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierName = "VIP",
            OriginalPrice = 500_000m
        };
        var admin = new ShadowUser { Id = adminId, Email = "admin@ticketshield.vn", Role = UserRole.Admin, IsActive = true };
        var buyer = new ShadowUser { Id = buyerId, Email = "buyer@test.local", PayoutAccountNumber = "9876543210", PayoutBankCode = "VCB" };
        var seller = new ShadowUser { Id = sellerId, Email = "seller@test.local", PayoutAccountNumber = "0123456789", PayoutBankCode = "TCB" };

        var ticket1 = new Ticket
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierId = tier.Id,
            CurrentOwnerId = buyerId,
            TicketCode = "TCK-BUNDLE-01",
            OriginalPrice = 500_000m,
            Status = TicketStatus.Valid
        };
        var ticket2 = new Ticket
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierId = tier.Id,
            CurrentOwnerId = buyerId,
            TicketCode = "TCK-BUNDLE-02",
            OriginalPrice = 500_000m,
            Status = TicketStatus.Used
        };

        var bundleId = Guid.NewGuid();
        var originalTicket1 = new Ticket
        {
            Id = Guid.NewGuid(), EventId = concert.Id, TierId = tier.Id,
            CurrentOwnerId = sellerId, TicketCode = "ORIGINAL-01", Status = TicketStatus.Transferred
        };
        var originalTicket2 = new Ticket
        {
            Id = Guid.NewGuid(), EventId = concert.Id, TierId = tier.Id,
            CurrentOwnerId = sellerId, TicketCode = "ORIGINAL-02", Status = TicketStatus.Transferred
        };
        ticket1.PreviousTicketId = originalTicket1.Id;
        ticket2.PreviousTicketId = originalTicket2.Id;
        var listing1 = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierId = tier.Id,
            SellerId = sellerId,
            TicketId = originalTicket1.Id,
            Ticket = originalTicket1,
            OriginalTicketCode = originalTicket1.TicketCode,
            OriginalPrice = 500_000m,
            ResalePrice = 300_000m,
            BundleId = bundleId,
            ListingStatus = ListingStatus.Sold
        };
        var listing2 = new ResaleListing
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierId = tier.Id,
            SellerId = sellerId,
            TicketId = originalTicket2.Id,
            Ticket = originalTicket2,
            OriginalTicketCode = originalTicket2.TicketCode,
            OriginalPrice = 500_000m,
            ResalePrice = 700_000m,
            BundleId = bundleId,
            ListingStatus = ListingStatus.Sold
        };

        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listing1.Id,
            BuyerId = buyerId,
            SellerId = sellerId,
            BundleId = bundleId,
            Status = EscrowStatus.Disputed,
            NewTicketCode = "TCK-BUNDLE-01, TCK-BUNDLE-02",
            OriginalTicketPrice = 1_000_000m,
            TotalBuyerPaid = 1_100_000m,
            NetSellerPayout = 950_000m
        };
        var link1 = new EscrowTransactionListing { EscrowId = escrow.Id, ListingId = listing1.Id };
        var link2 = new EscrowTransactionListing { EscrowId = escrow.Id, ListingId = listing2.Id };

        var dispute = new Dispute
        {
            Id = Guid.NewGuid(),
            EscrowId = escrow.Id,
            BuyerId = buyerId,
            DisputeCode = "DP-PARTIAL-01",
            OrganizerReviewStatus = OrganizerReviewStatuses.RefundRecommended,
            OrganizerRespondedAt = DateTimeOffset.UtcNow,
            Status = DisputeStatus.Open,
            Description = "Vé 1 không vào cổng được",
            DisputedTicketCode = "TCK-BUNDLE-01"
        };

        db.Organizers.Add(org);
        db.Events.Add(concert);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(admin, buyer, seller);
        db.Tickets.AddRange(originalTicket1, originalTicket2, ticket1, ticket2);
        db.ResaleListings.AddRange(listing2, listing1);
        db.EscrowTransactions.Add(escrow);
        db.EscrowTransactionListings.AddRange(link2, link1);
        db.Disputes.Add(dispute);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var organizerGateway = CreateOrganizerGatewayMock();
        var currentUser = new StubUser(adminId, "Admin", true);
        var handler = CreateHandler(db, currentUser, organizerGateway);
        var overview = await new GetDisputesQueryHandler(db, currentUser)
            .Handle(new GetDisputesQuery(), CancellationToken.None);
        var preview = Assert.Single(overview.Data!.Items);
        Assert.Equal(330_000m, preview.BuyerRefundAmount);
        Assert.Equal(665_000m, preview.SellerPayoutAmount);

        // Act: Admin duyệt hoàn tiền cho vé bị lỗi
        var result = await handler.Handle(Command(dispute.Id, DisputeDecision.Approve, "Chấp thuận hoàn vé 1"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var savedDispute = await db.Disputes.AsNoTracking().SingleAsync(d => d.Id == dispute.Id);
        var savedEscrow = await db.EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == escrow.Id);
        var outboxList = await db.OutboxMessages.AsNoTracking().ToListAsync();
        var payoutList = await db.PayoutTransactions.AsNoTracking().ToListAsync();
        var savedTicket1 = await db.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticket1.Id);
        var savedTicket2 = await db.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticket2.Id);

        Assert.Equal(DisputeStatus.Resolved, savedDispute.Status);
        Assert.Equal(DisputeResolution.RefundBuyer, savedDispute.Resolution);
        Assert.Equal(330_000m, savedDispute.RefundAmount);
        Assert.Equal(EscrowStatus.RefundQueued, savedEscrow.Status);
        Assert.Equal(nameof(EscrowStatus.RefundQueued), result.Data!.EscrowStatus);

        var payoutMessage = Assert.Single(outboxList);
        Assert.Equal(nameof(PayoutRequestedEvent), payoutMessage.EventType);
        var payoutPayload = JsonSerializer.Deserialize<PayoutRequestedEvent>(payoutMessage.Payload);
        Assert.NotNull(payoutPayload);
        Assert.Equal(665_000m, payoutPayload.Amount);
        Assert.Equal("0123456789", payoutPayload.AccountNumber);

        var payoutTx = Assert.Single(payoutList);
        Assert.Equal(665_000m, payoutTx.Amount);
        Assert.Equal(PayoutStatus.Processing, payoutTx.Status);

        // D10: the dispute list shows the payout amount together with its status.
        var decided = Assert.Single((await new GetDisputesQueryHandler(db, currentUser)
            .Handle(new GetDisputesQuery(), CancellationToken.None)).Data!.Items);
        Assert.Equal(665_000m, decided.SellerPayoutAmount);
        Assert.Equal("Processing", decided.SellerPayoutStatus);
        Assert.Null(preview.SellerPayoutStatus);

        organizerGateway.Verify(gateway => gateway.InvalidateTicket(
            It.Is<InvalidateTicketRequest>(request => request.Ticket.TicketCode == "TCK-BUNDLE-01"),
            It.IsAny<CancellationToken>()), Times.Once);

        // 3. Vé lỗi bị huỷ, vé hợp lệ đã dùng giữ nguyên trạng thái Used (không bị huỷ nhầm)
        Assert.Equal(TicketStatus.Cancelled, savedTicket1.Status);
        Assert.Equal(TicketStatus.Used, savedTicket2.Status);
    }

    [Fact]
    public async Task Handle_WhenAdminRejectsAndSellerHasAccount_ReleasesNetPayout()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, accountNumber: "0123456789");
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        await handler.Handle(Command(seeded.DisputeId, DisputeDecision.Reject, "Đã vào cửa"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var dispute = await db.Disputes.AsNoTracking().SingleAsync();
        var escrow = await db.EscrowTransactions.AsNoTracking().SingleAsync();
        var letter = Assert.Single(await db.OutboxMessages.AsNoTracking().ToListAsync());
        var payout = Assert.Single(await db.PayoutTransactions.AsNoTracking().ToListAsync());
        var payload = JsonSerializer.Deserialize<PayoutRequestedEvent>(letter.Payload);
        Assert.Equal(DisputeStatus.Rejected, dispute.Status);
        Assert.Equal(DisputeResolution.ReleaseSeller, dispute.Resolution);
        Assert.Equal(0, dispute.RefundAmount);
        Assert.Equal(EscrowStatus.Releasing, escrow.Status);
        Assert.Equal(nameof(PayoutRequestedEvent), letter.EventType);
        Assert.Equal(PayoutIdempotency.Key(seeded.EscrowId, 0), payload!.IdempotencyKey);
        Assert.Equal(475_000m, payload.Amount);
        Assert.Equal("0123456789", payload.AccountNumber);
        Assert.Equal(PayoutStatus.Processing, payout.Status);
        Assert.Equal(475_000m, payout.Amount);
    }

    [Fact]
    public async Task Handle_WhenAnotherOrderHasTheSameShortPayoutCode_UsesALongerCode()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, accountNumber: "0123456789");
        // B5: another order whose id starts with the same 8 hex digits already holds PO-xxxxxxxx.
        var order = await db.EscrowTransactions.AsNoTracking().SingleAsync();
        var twinId = Guid.Parse(seeded.EscrowId.ToString("N")[..8] + "000000000000000000000001");
        db.EscrowTransactions.Add(new EscrowTransaction
        {
            Id = twinId, ListingId = order.ListingId, BuyerId = order.BuyerId, SellerId = order.SellerId,
            Status = EscrowStatus.Released, TotalBuyerPaid = 1m, NetSellerPayout = 1m
        });
        db.PayoutTransactions.Add(new PayoutTransaction
        {
            Id = Guid.NewGuid(), EscrowId = twinId, SellerId = order.SellerId,
            PayoutCode = PayoutReleaseLetter.Code(seeded.EscrowId), Amount = 1m, Status = PayoutStatus.Success
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        await handler.Handle(Command(seeded.DisputeId, DisputeDecision.Reject, "Đã vào cửa"), CancellationToken.None);

        db.ChangeTracker.Clear();
        var payout = await db.PayoutTransactions.AsNoTracking().SingleAsync(p => p.EscrowId == seeded.EscrowId);
        Assert.Equal(PayoutReleaseLetter.Code(seeded.EscrowId, 12), payout.PayoutCode);
        Assert.Equal(EscrowStatus.Releasing, (await db.EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == seeded.EscrowId)).Status);
    }

    [Fact]
    public async Task Handle_WhenSellerHasNoAccount_LeavesTheDisputeOpen()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, accountNumber: "  ");
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        var ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(Command(seeded.DisputeId, DisputeDecision.Reject, "Bác bỏ"), CancellationToken.None));

        db.ChangeTracker.Clear();
        Assert.Equal(422, await StatusCodeOf(ex));
        Assert.Equal(DisputeStatus.Open, (await db.Disputes.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(EscrowStatus.Disputed, (await db.EscrowTransactions.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Handle_WhenBuyerHasNoAccount_LeavesTheDisputeOpen()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, buyerAccountNumber: "  ");
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        var ex = await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(Command(seeded.DisputeId, DisputeDecision.Approve, "Đồng ý hoàn"), CancellationToken.None));

        Assert.Equal("Buyer has not linked a bank account to receive the refund.", ex.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(422, await StatusCodeOf(ex));
        Assert.Equal(DisputeStatus.Open, (await db.Disputes.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(EscrowStatus.Disputed, (await db.EscrowTransactions.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Handle_WhenDisputeIsAlreadyResolved_LeavesTheStoredDecision()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, disputeStatus: DisputeStatus.Resolved, accountNumber: "0123456789");
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(Command(seeded.DisputeId, DisputeDecision.Approve, "Bấm lại"), CancellationToken.None));

        db.ChangeTracker.Clear();
        var dispute = await db.Disputes.AsNoTracking().SingleAsync();
        Assert.Equal(DisputeStatus.Resolved, dispute.Status);
        Assert.Null(dispute.AdminNotes);
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Handle_WhenEscrowIsNotDisputed_WritesNoPayout()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db, escrowStatus: EscrowStatus.Locked, accountNumber: "0123456789");
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(Command(seeded.DisputeId, DisputeDecision.Reject, "Trả người bán"), CancellationToken.None));

        db.ChangeTracker.Clear();
        Assert.Equal(EscrowStatus.Locked, (await db.EscrowTransactions.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(DisputeStatus.Open, (await db.Disputes.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Handle_WhenCallerIsTheBuyer_Returns403()
    {
        await using var db = CreateDb();
        var seeded = await SeedAsync(db);
        var handler = CreateHandler(db, new StubUser(seeded.BuyerId, "User", true));

        var ex = await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            handler.Handle(Command(seeded.DisputeId, DisputeDecision.Approve, "Tự duyệt"), CancellationToken.None));

        Assert.Equal(403, await StatusCodeOf(ex));
    }

    [Fact]
    public async Task Handle_WhenReasonIsBlank_Returns400()
    {
        var behavior = new ValidationBehavior<ResolveDisputeCommand, ApiResponse<ResolveDisputeResponse>>(
            new IValidator<ResolveDisputeCommand>[] { new ResolveDisputeCommandValidator() });

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            behavior.Handle(
                Command(Guid.NewGuid(), DisputeDecision.Approve, "   "),
                () => throw new InvalidOperationException("handler ran"),
                CancellationToken.None));

        Assert.Equal(400, await StatusCodeOf(ex));
    }

    [Fact]
    public async Task Handle_WhenSavingTheDecisionFails_RestoresTheFrozenEscrow()
    {
        await using var db = CreateFailingDb();
        var seeded = await SeedAsync(db);
        var handler = CreateHandler(db, new StubUser(seeded.AdminId, "Admin", true));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.Handle(Command(seeded.DisputeId, DisputeDecision.Approve, "Lưu lỗi"), CancellationToken.None));

        db.ChangeTracker.Clear();
        Assert.Equal(DisputeStatus.Open, (await db.Disputes.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(EscrowStatus.Disputed, (await db.EscrowTransactions.AsNoTracking().SingleAsync()).Status);
        Assert.Empty(await db.OutboxMessages.AsNoTracking().ToListAsync());
    }

    private static ResolveDisputeCommand Command(Guid disputeId, DisputeDecision decision, string reason) =>
        new() { DisputeId = disputeId, Decision = decision, Reason = reason };

    private static TicketShieldDbContext CreateDb(bool supportDisputeOrdering = false)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>().UseSqlite(connection).Options;
        var db = supportDisputeOrdering ? new DisputePreviewDbContext(options) : new TicketShieldDbContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static TicketShieldDbContext CreateFailingDb()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<TicketShieldDbContext>().UseSqlite(connection).Options;
        var db = new ResolveSaveFailingContext(options);
        db.Database.EnsureCreated();
        return db;
    }

    private static async Task<Seed> SeedAsync(
        TicketShieldDbContext db,
        string? recommendation = null,
        string accountNumber = "",
        DisputeStatus disputeStatus = DisputeStatus.Open,
        EscrowStatus escrowStatus = EscrowStatus.Disputed,
        string buyerAccountNumber = "987654321",
        string? organizerReviewStatus = OrganizerReviewStatuses.RefundRecommended)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var admin = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = $"admin-{suffix}@test.local",
            FullName = "Admin",
            Role = UserRole.Admin
        };
        var buyer = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = $"buyer-{suffix}@test.local",
            FullName = "Buyer",
            PayoutBankCode = "VCB",
            PayoutAccountNumber = buyerAccountNumber,
            PayoutAccountName = "BUYER"
        };
        var seller = new ShadowUser
        {
            Id = Guid.NewGuid(),
            Email = $"seller-{suffix}@test.local",
            FullName = "Seller",
            PayoutBankCode = "VCB",
            PayoutAccountNumber = accountNumber,
            PayoutAccountName = "SELLER"
        };
        var organizer = new Organizer
        {
            Id = Guid.NewGuid(),
            Name = "Organizer",
            OfficialEmail = $"org-{suffix}@test.local"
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
            OriginalPrice = 500_000m
        };
        var ticket = new Ticket
        {
            Id = Guid.NewGuid(),
            EventId = concert.Id,
            TierId = tier.Id,
            CurrentOwnerId = seller.Id,
            TicketCode = $"TCK-{suffix}",
            OriginalPrice = 500_000m,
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
            OriginalPrice = 500_000m,
            ResalePrice = 500_000m,
            ListingStatus = ListingStatus.Sold
        };
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(),
            ListingId = listing.Id,
            BuyerId = buyer.Id,
            SellerId = seller.Id,
            Status = escrowStatus,
            NewTicketCode = $"BUYER-{suffix}",
            TotalBuyerPaid = 550_000m,
            NetSellerPayout = 475_000m
        };
        var dispute = new Dispute
        {
            Id = Guid.NewGuid(),
            EscrowId = escrow.Id,
            BuyerId = buyer.Id,
            DisputeCode = "DP-RESOLVE",
            OrganizerReviewStatus = organizerReviewStatus,
            OrganizerRespondedAt = OrganizerReviewStatuses.IsValidResponse(organizerReviewStatus) ? DateTimeOffset.UtcNow : null,
            Status = disputeStatus,
            Description = "Vé lỗi",
            Recommendation = recommendation
        };
        db.Organizers.Add(organizer);
        db.Events.Add(concert);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(admin, buyer, seller);
        db.ResaleListings.Add(listing);
        db.EscrowTransactions.Add(escrow);
        db.Disputes.Add(dispute);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new Seed(dispute.Id, escrow.Id, buyer.Id, admin.Id);
    }

    private static async Task<int> StatusCodeOf(Exception exception)
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var middleware = new GlobalExceptionHandlingMiddleware(
            _ => throw exception,
            NullLogger<GlobalExceptionHandlingMiddleware>.Instance);
        await middleware.InvokeAsync(context);
        return context.Response.StatusCode;
    }

    private static ResolveDisputeCommandHandler CreateHandler(
        ITicketShieldDbContext db,
        ICurrentUserService currentUser,
        Mock<IOrganizerGateway>? organizerGateway = null)
    {
        return new ResolveDisputeCommandHandler(
            db,
            currentUser,
            (organizerGateway ?? CreateOrganizerGatewayMock()).Object);
    }

    internal static Mock<IOrganizerGateway> CreateOrganizerGatewayMock()
    {
        var gateway = new Mock<IOrganizerGateway>();
        gateway
            .Setup(service => service.InvalidateTicket(It.IsAny<InvalidateTicketRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InvalidateTicketRequest request, CancellationToken _) => new InvalidateTicketResponse
            {
                Outcome = InvalidateOutcome.Revoked,
                Ticket = request.Ticket
            });
        return gateway;
    }

    private sealed record Seed(Guid DisputeId, Guid EscrowId, Guid BuyerId, Guid AdminId);

    private sealed class DisputePreviewDbContext(DbContextOptions<TicketShieldDbContext> options)
        : TicketShieldDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Dispute>().Property(dispute => dispute.CreatedAt)
                .HasConversion(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
        }
    }

    private sealed class ResolveSaveFailingContext : TicketShieldDbContext
    {
        public ResolveSaveFailingContext(DbContextOptions<TicketShieldDbContext> options) : base(options)
        {
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (ChangeTracker.Entries<Dispute>().Any(entry => entry.State == EntityState.Modified))
            {
                throw new InvalidOperationException("resolve save failed");
            }

            return base.SaveChangesAsync(cancellationToken);
        }
    }

    private sealed class StubUser(Guid? userId, string? role, bool authenticated) : ICurrentUserService
    {
        public Guid? UserId { get; } = userId;
        public string? Email => "staff@test.local";
        public string? Role { get; } = role;
        public bool IsAuthenticated { get; } = authenticated;
    }
}
