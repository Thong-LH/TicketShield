using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using System.Net;
using System.Text.Json;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes.Queries.GetDisputeEvidenceFile;
using TicketShield.Application.Features.Admin.Attention;
using TicketShield.Application.Features.Support.Commands.CreateSupportRequest;
using TicketShield.Application.Features.Support.Commands.CustomerSupportAction;
using TicketShield.Application.Features.Support.Commands.ReplySupportRequest;
using TicketShield.Application.Features.Support.Queries.GetSupportRequestDetail;
using TicketShield.Application.Features.Support.Staff.Commands.ConvertSupportToDispute;
using TicketShield.Application.Features.Support.Staff.Commands.ForceReleaseSupportVerification;
using TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;
using TicketShield.Application.Features.Support.Staff.Commands.UpdateStaffSupportStatus;
using TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportDetail;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Services;
using TicketShield.Infrastructure.Services.Copilot;
using Xunit;

namespace TicketShield.UnitTests.Features.Support;

public class SupportRequestWorkflowTests
{
    private sealed class StubUser(Guid? id, string role, string email = "user@test.com", string name = "Test User") : ICurrentUserService
    {
        public Guid? UserId { get; } = id;
        public string? Email { get; } = email;
        public string? FullName { get; } = name;
        public string? Role { get; } = role;
        public bool IsAuthenticated => id.HasValue;
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private static TicketShieldDbContext CreateMemoryDb() =>
        new(new DbContextOptionsBuilder<TicketShieldDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("D")).Options);

    private static (SqliteConnection conn, TicketShieldDbContext db) CreateSqliteDb()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        var db = new TicketShieldDbContext(new DbContextOptionsBuilder<TicketShieldDbContext>().UseSqlite(conn).Options);
        db.Database.EnsureCreated();
        return (conn, db);
    }

    [Fact]
    public async Task CreateSupportRequest_EnforcesAuth_DuplicateGuard_AndMax5OpenLimit()
    {
        await using var db = CreateMemoryDb();
        var userId = Guid.NewGuid();
        db.ShadowUsers.Add(new ShadowUser { Id = userId, Email = "u@test.com", FullName = "U", IsActive = true });
        await db.SaveChangesAsync();

        var unauthHandler = new CreateSupportRequestCommandHandler(db, currentUser: null);
        await Assert.ThrowsAsync<UnauthorizedException>(() => unauthHandler.Handle(new CreateSupportRequestCommand
        {
            Category = SupportRequestCategory.Other,
            Subject = "Help",
            Description = "Desc"
        }, CancellationToken.None));

        var handler = new CreateSupportRequestCommandHandler(db, new StubUser(userId, "User", "u@test.com", "U"));
        await handler.Handle(new CreateSupportRequestCommand
        {
            Category = SupportRequestCategory.PaymentNotReflected,
            Subject = "Paid",
            Description = "No ticket",
            PaymentReference = "TS11112222"
        }, CancellationToken.None);

        // Duplicate (Category + PaymentReference) rejected
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => handler.Handle(new CreateSupportRequestCommand
        {
            Category = SupportRequestCategory.PaymentNotReflected,
            Subject = "Paid again",
            Description = "Dup",
            PaymentReference = "TS11112222"
        }, CancellationToken.None));

        // Create 4 more (total 5 open) -> 6th rejected
        for (var i = 0; i < 4; i++)
        {
            await handler.Handle(new CreateSupportRequestCommand
            {
                Category = SupportRequestCategory.Other,
                Subject = $"Issue {i}",
                Description = "Desc"
            }, CancellationToken.None);
        }

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => handler.Handle(new CreateSupportRequestCommand
        {
            Category = SupportRequestCategory.Other,
            Subject = "Issue 6",
            Description = "Over limit"
        }, CancellationToken.None));

        // Unescalated Open requests should not alert Admin dashboard
        var attentionBeforeEscalate = await new GetAdminAttentionQueryHandler(db).Handle(new GetAdminAttentionQuery(), CancellationToken.None);
        Assert.DoesNotContain(attentionBeforeEscalate.Data!.Items, i => i.Key == "openSupportRequests");

        // Escalating one request surfaces openSupportRequests = 1 on Admin attention
        var firstRequest = await db.SupportRequests.FirstAsync();
        firstRequest.Status = SupportRequestStatus.EscalatedToAdmin;
        await db.SaveChangesAsync();

        var attentionAfterEscalate = await new GetAdminAttentionQueryHandler(db).Handle(new GetAdminAttentionQuery(), CancellationToken.None);
        var item = Assert.Single(attentionAfterEscalate.Data!.Items, i => i.Key == "openSupportRequests");
        Assert.Equal(1, item.Count);
    }

    [Fact]
    public async Task StateMachine_AndRbac_EnforceInternalNotes_ModeratorMoneyBlock_AndNoAdminSelfApproval()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);

        var customerId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var admin1Id = Guid.NewGuid();
        var admin2Id = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = customerId, Email = "c@test.com", FullName = "Customer", IsActive = true },
            new ShadowUser { Id = modId, Email = "m@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true },
            new ShadowUser { Id = admin1Id, Email = "a1@test.com", FullName = "Admin1", Role = UserRole.Admin, IsActive = true },
            new ShadowUser { Id = admin2Id, Email = "a2@test.com", FullName = "Admin2", Role = UserRole.Admin, IsActive = true });
        await db.SaveChangesAsync();

        var emailMock = new Mock<IEmailService>();
        var created = (await new CreateSupportRequestCommandHandler(db, new StubUser(customerId, "User", "c@test.com", "Customer"), clock)
            .Handle(new CreateSupportRequestCommand
            {
                Category = SupportRequestCategory.PaymentNotReflected,
                Subject = "Missing transfer",
                Description = "Paid TS99998888",
                PaymentReference = "TS99998888"
            }, CancellationToken.None)).Data!;

        // Moderator claims -> posts internal note -> asks user info
        var modStatus = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(modId, "Moderator", "m@test.com", "Mod"), emailMock.Object, clock);
        await modStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);

        await new ReplySupportRequestCommandHandler(db, new StubUser(modId, "Moderator", "m@test.com", "Mod"), emailMock.Object, clock)
            .Handle(new ReplySupportRequestCommand { RequestId = created.Id, Content = "Internal check: SePay OK", AsStaff = true, IsInternal = true }, CancellationToken.None);

        // Customer detail hides internal note; Staff detail includes it
        var customerView = (await new GetSupportRequestDetailQueryHandler(db, new StubUser(customerId, "User")).Handle(new GetSupportRequestDetailQuery(created.Id), CancellationToken.None)).Data!;
        Assert.DoesNotContain(customerView.Messages, m => m.IsInternal);
        var staffView = (await new GetStaffSupportDetailQueryHandler(db).Handle(new GetStaffSupportDetailQuery(created.Id), CancellationToken.None)).Data!;
        Assert.Contains(staffView.Request.Messages, m => m.IsInternal);

        // Moderator cannot resolve with money-impacting code
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => modStatus.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Resolve",
            ResolutionCode = SupportResolutionCode.TransferMatched,
            Reason = "Matched"
        }, CancellationToken.None));

        // Admin1 cannot escalate Mod's ticket; Mod releases -> Admin1 claims & escalates -> Admin1 cannot self-approve -> Admin2 approves cleanly
        var admin1Status = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(admin1Id, "Admin", "a1@test.com", "Admin1"), emailMock.Object, clock);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            admin1Status.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Escalate", Reason = "Take over" }, CancellationToken.None));

        await modStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Release", Reason = "Handoff" }, CancellationToken.None);
        await admin1Status.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);
        await admin1Status.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Escalate", Reason = "Needs transfer match" }, CancellationToken.None);

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => admin1Status.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Resolve",
            ResolutionCode = SupportResolutionCode.TransferMatched,
            Reason = "Self approve attempt"
        }, CancellationToken.None));

        var admin2Status = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(admin2Id, "Admin", "a2@test.com", "Admin2"), emailMock.Object, clock);
        var resolved = (await admin2Status.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Resolve",
            ResolutionCode = SupportResolutionCode.TransferMatched,
            Reason = "Verified SePay ledger and matched"
        }, CancellationToken.None)).Data!;

        Assert.Equal(SupportRequestStatus.Resolved, resolved.Status);
        Assert.Equal(SupportResolutionCode.TransferMatched, resolved.ResolutionCode);

        // Customer reopens twice within 7 days -> 3rd reopen rejected
        var custAction = new CustomerSupportActionCommandHandler(db, new StubUser(customerId, "User"), clock);
        await custAction.Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "Reopen", Reason = "Still checking" }, CancellationToken.None);
        await custAction.Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "Cancel", Reason = "OK" }, CancellationToken.None);
        await custAction.Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "Reopen", Reason = "Second reopen" }, CancellationToken.None);
        await custAction.Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "Cancel", Reason = "OK 2" }, CancellationToken.None);

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            custAction.Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "Reopen", Reason = "Third reopen" }, CancellationToken.None));
    }

    [Fact]
    public async Task ForceUnlockGuard_BlocksWhenEscrowActive_AndResendEmailEnforcesMax3Limit()
    {
        await using var db = CreateMemoryDb();
        var userId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        var escrowId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = userId, Email = "u@test.com", FullName = "U", IsActive = true },
            new ShadowUser { Id = staffId, Email = "mod@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true });
        db.EscrowTransactions.Add(new EscrowTransaction
        {
            Id = escrowId,
            ListingId = Guid.NewGuid(),
            BuyerId = Guid.NewGuid(),
            SellerId = userId,
            Status = EscrowStatus.Pending
        });
        var reqId = Guid.NewGuid();
        var verifId = Guid.NewGuid().ToString("D");
        var emailRecordId = Guid.NewGuid();
        db.EmailDeliveryRecords.Add(new EmailDeliveryRecord
        {
            Id = emailRecordId,
            RecipientEmail = "u@test.com",
            Subject = "Ticket",
            HtmlBody = "<p>QR</p>",
            Category = "BuyerTicketIssued",
            RelatedEntityId = escrowId,
            Status = EmailDeliveryStatus.Failed,
            AttemptCount = 1
        });
        var req = new SupportRequest
        {
            Id = reqId,
            Code = "SUP-20261211-AAAA",
            UserId = userId,
            Category = SupportRequestCategory.TicketLockedWhileListing,
            Status = SupportRequestStatus.InProgress,
            Subject = "Locked",
            Description = "Stuck",
            RelatedEscrowId = escrowId,
            RelatedVerificationId = verifId
        };
        db.SupportRequests.Add(req);
        await db.SaveChangesAsync();

        var verMock = new Mock<ITicketVerificationService>();
        verMock.Setup(v => v.GetActiveSessions(userId.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TicketShield.Application.Resale.ActiveVerificationSessionDto(
                    verifId, "TKT-LOCK", "Verified", null, null, null, null, null, null, null, null, null, null, null, DateTimeOffset.UtcNow.AddMinutes(-5))
            });
        var unlockHandler = new ForceReleaseSupportVerificationCommandHandler(db, verMock.Object, new StubUser(staffId, "Moderator"));

        // Blocked while escrow is Pending (double-sale protection)
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            unlockHandler.Handle(new ForceReleaseSupportVerificationCommand(req.Id, null, "Seller asked"), CancellationToken.None));

        // Resend email max 3 times -> 4th fails (advance clock past duplicate-click cooldown between successful resends)
        var resendClock = new MutableClock(new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero));
        var emailMock = new Mock<IEmailService>();
        emailMock.Setup(e => e.TrySendEmailAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TicketShield.Application.Common.Models.EmailSendResult(true));
        var resendHandler = new ResendSupportEmailCommandHandler(db, emailMock.Object, currentUser: new StubUser(staffId, "Moderator"), clock: resendClock);
        for (var i = 0; i < 3; i++)
        {
            resendClock.Current = resendClock.Current.AddSeconds(30);
            var resent = await resendHandler.Handle(
                new ResendSupportEmailCommand(req.Id, SupportEmailActionModes.ResendRecord, emailRecordId),
                CancellationToken.None);
            Assert.True(resent.Data!.Delivered);
        }
        resendClock.Current = resendClock.Current.AddSeconds(30);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            resendHandler.Handle(
                new ResendSupportEmailCommand(req.Id, SupportEmailActionModes.ResendRecord, emailRecordId),
                CancellationToken.None));
    }

    private static async Task<(EscrowTransaction Escrow, ShadowUser Buyer, ShadowUser Moderator)> SeedLockedSupportOrderAsync(TicketShieldDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event { Id = Guid.NewGuid(), OrganizerId = org.Id, Name = "Show", Venue = "V", EventStartAt = now.AddDays(3), EventEndAt = now.AddDays(3).AddHours(3), ResaleDeadline = now.AddDays(2), Organizer = org };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "VIP", OriginalPrice = 500_000m, Event = ev };
        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "s@test.com", FullName = "Seller", IsActive = true };
        var buyer = new ShadowUser { Id = Guid.NewGuid(), Email = "b@test.com", FullName = "Buyer", IsActive = true };
        var mod = new ShadowUser { Id = Guid.NewGuid(), Email = "m@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true };
        var ticket = new Ticket { Id = Guid.NewGuid(), TicketCode = "T1", EventId = ev.Id, TierId = tier.Id, CurrentOwnerId = buyer.Id, OriginalPrice = 500_000m, Status = TicketStatus.Valid };
        var listing = new ResaleListing { Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id, TicketId = ticket.Id, OriginalTicketCode = "T1", OriginalPrice = 500_000m, ResalePrice = 500_000m, ListingStatus = ListingStatus.Sold };
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = listing.Id, BuyerId = buyer.Id, SellerId = seller.Id,
            OriginalTicketPrice = 500_000m, BuyerFee = 25_000m, SellerFee = 15_000m, TotalBuyerPaid = 525_000m, NetSellerPayout = 485_000m,
            PaymentReference = "TS1234ABCD", Status = EscrowStatus.Locked, InSettlementBuffer = true, UnlockAt = now.AddHours(20), TransferredAt = now.AddHours(-4)
        };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(seller, buyer, mod);
        db.Tickets.Add(ticket);
        db.ResaleListings.Add(listing);
        db.EscrowTransactions.Add(escrow);
        await db.SaveChangesAsync();
        return (escrow, buyer, mod);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WebTransferReference_BuyerCanApproveAndStaffCanConvert(bool legacyRequest)
    {
        var (conn, db) = CreateSqliteDb();
        await using var connection = conn;
        await using var context = db;
        var (order, buyer, mod) = await SeedLockedSupportOrderAsync(db);
        var buyerSession = new StubUser(buyer.Id, "User");
        var created = (await new CreateSupportRequestCommandHandler(db, buyerSession).Handle(
            new CreateSupportRequestCommand { Subject = "Ticket issue", Description = "Please check", PaymentReference = " ts1234abcd " }, default)).Data!;
        Assert.Equal(order.Id, created.RelatedEscrowId);
        var stored = await db.SupportRequests.SingleAsync(r => r.Id == created.Id);
        Assert.Equal(order.Id, stored.RelatedEscrowId);
        if (legacyRequest)
        {
            stored.RelatedEscrowId = null;
            await db.SaveChangesAsync();
        }
        db.ChangeTracker.Clear();
        var customerView = (await new GetSupportRequestDetailQueryHandler(db, buyerSession)
            .Handle(new GetSupportRequestDetailQuery(created.Id), default)).Data!;
        Assert.Equal(order.Id, customerView.RelatedEscrowId);
        var staffDetail = new GetStaffSupportDetailQueryHandler(db);
        var detailQuery = new GetStaffSupportDetailQuery(created.Id);
        Assert.False((await staffDetail.Handle(detailQuery, default)).Data!.Context.Eligibility.CanConvertToDispute);
        await new CustomerSupportActionCommandHandler(db, buyerSession).Handle(
            new CustomerSupportActionCommand { RequestId = created.Id, Action = "ConfirmDisputeConvert" }, default);
        Assert.Equal(order.Id, await db.SupportRequests.AsNoTracking().Select(r => r.RelatedEscrowId).SingleAsync());
        Assert.True((await staffDetail.Handle(detailQuery, default)).Data!.Context.Eligibility.CanConvertToDispute);
        var convert = new ConvertSupportToDisputeCommandHandler(db, Mock.Of<IStorageService>(),
            Mock.Of<IDisputeEvidenceFileStore>(), new StubUser(mod.Id, "Moderator"));
        var result = (await convert.Handle(new ConvertSupportToDisputeCommand(created.Id, "Buyer approved"), default)).Data!;
        Assert.Equal(order.Id, (await db.Disputes.SingleAsync(d => d.Id == result.DisputeId)).EscrowId);
    }

    [Theory]
    [InlineData("TS1234ABCD")]
    [InlineData("TSUNKNOWN1")]
    public async Task WebTransferReference_UnmatchedBuyerCanReportButCannotApprove(string reference)
    {
        var (conn, db) = CreateSqliteDb();
        await using var connection = conn;
        await using var context = db;
        var (order, _, _) = await SeedLockedSupportOrderAsync(db);
        var otherUser = new StubUser(Guid.NewGuid(), "User");
        var created = (await new CreateSupportRequestCommandHandler(db, otherUser).Handle(
            new CreateSupportRequestCommand { Subject = "Check payment", Description = "Cannot find order", PaymentReference = reference }, default)).Data!;
        Assert.Null(created.RelatedEscrowId);
        var detail = (await new GetSupportRequestDetailQueryHandler(db, otherUser)
            .Handle(new GetSupportRequestDetailQuery(created.Id), default)).Data!;
        Assert.Null(detail.RelatedEscrowId);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() => new CustomerSupportActionCommandHandler(db, otherUser)
            .Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "ConfirmDisputeConvert" }, default));
        Assert.False(await db.SupportRequests.Select(r => r.BuyerConfirmedDisputeConvert).SingleAsync());
        Assert.Equal(EscrowStatus.Locked, await db.EscrowTransactions.Where(e => e.Id == order.Id).Select(e => e.Status).SingleAsync());
    }

    [Fact]
    public async Task ConvertToDispute_RequiresBuyerConfirmation_AndPerformsAtomicCasLockToDisputed()
    {
        var (conn, db) = CreateSqliteDb();
        await using var _c = conn;
        await using var _db = db;
        var (escrow, buyer, mod) = await SeedLockedSupportOrderAsync(db);
        var req = new SupportRequest
        {
            Id = Guid.NewGuid(), Code = "SUP-20261211-CONV", UserId = buyer.Id,
            Category = SupportRequestCategory.Other, Status = SupportRequestStatus.InProgress,
            Subject = "Ticket invalid", Description = "Cannot enter", RelatedEscrowId = escrow.Id
        };
        db.SupportRequests.Add(req);
        await db.SaveChangesAsync();

        var moderator = new StubUser(mod.Id, "Moderator");
        var folder = Directory.CreateTempSubdirectory("ticketshield-convert-");
        try
        {
            var evidenceStore = new DisputeEvidenceFileStore(folder.FullName);
            const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aWioAAAAASUVORK5CYII=";
            const string inlineImage = "data:image/png;base64," + png;
            const string receipt = "https://res.cloudinary.com/demo/image/upload/v123/ticketshield/support-receipts/support-0123456789abcdef0123456789abcdef.png";
            var bytes = Convert.FromBase64String(png);
            var transport = new Mock<HttpMessageHandler>(MockBehavior.Strict);
            transport.Protected().Setup<Task<HttpResponseMessage>>("SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.AbsoluteUri == receipt), ItExpr.IsAny<CancellationToken>())
                .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("image/png") } }
                });
            var clients = new Mock<IHttpClientFactory>();
            clients.Setup(x => x.CreateClient(CloudinaryStorageService.SupportImageClientName))
                .Returns(() => new HttpClient(transport.Object, disposeHandler: false));
            var storage = new CloudinaryStorageService(new CloudinaryOptions { CloudName = "demo" },
                clients.Object, NullLogger<CloudinaryStorageService>.Instance);
            var convertHandler = new ConvertSupportToDisputeCommandHandler(db, storage, evidenceStore, moderator);

            req.AttachmentUrl = inlineImage;
            var message = new SupportRequestMessage { SupportRequestId = req.Id, SenderId = buyer.Id,
                SenderRole = "Customer", AttachmentUrl = "https://example.org/unknown.png" };
            db.SupportRequestMessages.AddRange(message,
                new SupportRequestMessage { SupportRequestId = req.Id, SenderId = mod.Id, SenderRole = "Moderator", AttachmentUrl = "staff-public" },
                new SupportRequestMessage { SupportRequestId = req.Id, SenderId = mod.Id, SenderRole = "Moderator", IsInternal = true, AttachmentUrl = "staff-private" });
            await db.SaveChangesAsync();

            // Fails without buyer confirmation
            await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
                convertHandler.Handle(new ConvertSupportToDisputeCommand(req.Id, "Urgent before T+24h"), CancellationToken.None));

            // Buyer confirms -> Moderator converts atomically
            await new CustomerSupportActionCommandHandler(db, new StubUser(buyer.Id, "User"))
                .Handle(new CustomerSupportActionCommand { RequestId = req.Id, Action = "ConfirmDisputeConvert" }, CancellationToken.None);

            var command = new ConvertSupportToDisputeCommand(req.Id, "Buyer confirmed fake QR");
            await Assert.ThrowsAsync<BusinessRuleViolationException>(() => convertHandler.Handle(command, CancellationToken.None));
            Assert.Empty(folder.GetFiles());
            Assert.False(await db.Disputes.AnyAsync());
            Assert.False(await db.OutboxMessages.AnyAsync());
            Assert.Equal(EscrowStatus.Locked, await db.EscrowTransactions.Select(e => e.Status).SingleAsync());
            message.AttachmentUrl = JsonSerializer.Serialize(new[] { inlineImage, receipt });
            await db.SaveChangesAsync();

            var converted = (await convertHandler.Handle(command, CancellationToken.None)).Data!;

            var updatedEscrow = await db.EscrowTransactions.AsNoTracking().SingleAsync(e => e.Id == escrow.Id);
            var dispute = await db.Disputes.AsNoTracking().SingleAsync(d => d.Id == converted.DisputeId);
            var updatedReq = await db.SupportRequests.AsNoTracking().SingleAsync(r => r.Id == req.Id);

            Assert.Equal(EscrowStatus.Disputed, updatedEscrow.Status);
            Assert.False(updatedEscrow.InSettlementBuffer);
            Assert.True(dispute.OpenedOnBehalf);
            Assert.Equal(mod.Id, dispute.OpenedByStaffId);
            Assert.Equal(dispute.Id, updatedReq.RelatedDisputeId);
            Assert.Equal(SupportResolutionCode.ConvertedToDispute, updatedReq.ResolutionCode);
            await Assert.ThrowsAsync<BusinessRuleViolationException>(() => convertHandler.Handle(command, CancellationToken.None));
            var harvest = await db.OutboxMessages.SingleAsync();
            Assert.Equal(nameof(DisputeHarvestRequested), harvest.EventType);
            Assert.Equal(dispute.Id, JsonSerializer.Deserialize<DisputeHarvestRequested>(harvest.Payload)!.DisputeId);
            Assert.Null(harvest.ProcessedAt);
            var evidence = await db.DisputeEvidences.AsNoTracking().Where(e => e.DisputeId == dispute.Id).ToListAsync();
            Assert.Equal(2, evidence.Count);
            var reader = new GetDisputeEvidenceFileQueryHandler(db, evidenceStore, moderator);
            foreach (var image in evidence)
            {
                Assert.Equal(buyer.Id, image.UploaderId);
                var file = await reader.Handle(new GetDisputeEvidenceFileQuery { DisputeId = dispute.Id, EvidenceId = image.Id }, CancellationToken.None);
                Assert.Equal("image/png", file.ContentType);
                Assert.Equal(bytes, file.Content);
            }
        }
        finally
        {
            foreach (var file in folder.GetFiles()) file.Delete();
            folder.Delete();
        }
    }

    [Fact]
    public void CopilotSupportIntent_NormalizesVietnameseWithoutDiacritics_AndDoesNotBlockTicketSearch()
    {
        var payment = CopilotSupportIntent.TryMatch("ck xong roi ma chua thay ve", isVietnamese: true);
        Assert.NotNull(payment);
        Assert.Equal(SupportRequestCategory.PaymentNotReflected, payment!.Category);
        Assert.True(payment.IsPureSupportIntent);

        var locked = CopilotSupportIntent.TryMatch("ve bi ket khoa luc dang ban", isVietnamese: true);
        Assert.NotNull(locked);
        Assert.Equal(SupportRequestCategory.TicketLockedWhileListing, locked!.Category);
        Assert.True(locked.IsPureSupportIntent);

        var searchWithKeyword = CopilotSupportIntent.TryMatch("tim ve concert khong bi khoa", isVietnamese: true);
        Assert.True(searchWithKeyword is null || !searchWithKeyword.IsPureSupportIntent);
    }

    [Fact]
    public async Task ForceUnlock_RejectsAmbiguousMultiSession_AndUnlocksExactRequestedSession()
    {
        await using var db = CreateMemoryDb();
        var userId = Guid.NewGuid();
        var staffId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = userId, Email = "u@test.com", FullName = "U", IsActive = true },
            new ShadowUser { Id = staffId, Email = "mod@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true });
        var req = new SupportRequest
        {
            Id = Guid.NewGuid(),
            Code = "SUP-20261212-MULT",
            UserId = userId,
            Category = SupportRequestCategory.TicketLockedWhileListing,
            Status = SupportRequestStatus.InProgress,
            Subject = "Two stuck tickets",
            Description = "Unlock TKT-B only"
        };
        db.SupportRequests.Add(req);
        await db.SaveChangesAsync();

        var verMock = new Mock<ITicketVerificationService>();
        verMock.Setup(v => v.GetActiveSessions(userId.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new TicketShield.Application.Resale.ActiveVerificationSessionDto(
                    "verif-a", "TKT-A", "Verified", null, null, null, null, null, null, null, null, null, null, null, DateTimeOffset.UtcNow.AddMinutes(-5)),
                new TicketShield.Application.Resale.ActiveVerificationSessionDto(
                    "verif-b", "TKT-B", "Verified", null, null, null, null, null, null, null, null, null, null, null, DateTimeOffset.UtcNow.AddMinutes(-2))
            });

        var handler = new ForceReleaseSupportVerificationCommandHandler(db, verMock.Object, new StubUser(staffId, "Moderator"));

        // Must refuse when multiple active sessions exist and no explicit VerificationId is provided
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ForceReleaseSupportVerificationCommand(req.Id, null, "Unlock stuck ticket"), CancellationToken.None));
        verMock.Verify(v => v.ForceCloseByStaffAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Must unlock exact requested session when specified
        var res = await handler.Handle(new ForceReleaseSupportVerificationCommand(req.Id, "verif-b", "Unlock TKT-B"), CancellationToken.None);
        Assert.Equal("verif-b", res.Data);
        verMock.Verify(v => v.ForceCloseByStaffAsync("verif-b", staffId.ToString("D"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResendSupportEmail_ReportsTrueSmtpOutcome_PreservesFailedStatusWithoutDuplicateRow()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 12, 4, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var userId = Guid.NewGuid();
        var staffId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = userId, Email = "buyer@test.com", FullName = "Buyer", IsActive = true },
            new ShadowUser { Id = staffId, Email = "mod@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true });

        var reqId = Guid.NewGuid();
        var record = new EmailDeliveryRecord
        {
            Id = Guid.NewGuid(),
            RecipientEmail = "buyer@test.com",
            Subject = "Ticket Confirmation",
            HtmlBody = "<p>QR</p>",
            Category = "SupportUpdate",
            RelatedEntityId = reqId,
            Status = EmailDeliveryStatus.Exhausted,
            AttemptCount = 5,
            MaxAttempts = 5,
            LastError = "Previous SMTP timeout",
            CreatedAt = now.AddHours(-1),
            UpdatedAt = now.AddMinutes(-10)
        };
        db.EmailDeliveryRecords.Add(record);

        var req = new SupportRequest
        {
            Id = reqId,
            Code = "SUP-20261212-MAIL",
            UserId = userId,
            Category = SupportRequestCategory.EmailNotReceived,
            Status = SupportRequestStatus.InProgress,
            Subject = "No email",
            Description = "Missing ticket email"
        };
        db.SupportRequests.Add(req);
        await db.SaveChangesAsync();

        var smtpSender = new Mock<ISmtpMailSender>();
        smtpSender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SMTP 535 auth failed"));

        var smtpOptions = Microsoft.Extensions.Options.Options.Create(new TicketShield.Application.Common.Configurations.SmtpSettings
        {
            Host = "smtp.test.local",
            Port = 587
        });
        var smtpService = new TicketShield.Infrastructure.Services.SmtpEmailService(
            smtpOptions,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TicketShield.Infrastructure.Services.SmtpEmailService>.Instance,
            scopeFactory: null,
            clock: clock,
            mailSender: smtpSender.Object);

        var handler = new ResendSupportEmailCommandHandler(db, smtpService, currentUser: new StubUser(staffId, "Moderator"), clock: clock);

        // 1. When SMTP fails: must NOT mark Sent, must NOT create duplicate record, must report QueuedForRetry
        var failedRes = await handler.Handle(
            new ResendSupportEmailCommand(req.Id, SupportEmailActionModes.ResendRecord, record.Id),
            CancellationToken.None);
        Assert.False(failedRes.Data!.Delivered);
        Assert.True(failedRes.Data.QueuedForRetry);
        Assert.Contains("SMTP 535", failedRes.Data.ErrorMessage);

        var allRecords = await db.EmailDeliveryRecords.AsNoTracking().ToListAsync();
        Assert.Single(allRecords);
        Assert.Equal(EmailDeliveryStatus.Failed, allRecords[0].Status);
        Assert.Equal(6, allRecords[0].AttemptCount);
        Assert.NotNull(allRecords[0].NextRetryAt);
        Assert.Contains("SMTP 535", allRecords[0].LastError);

        // 2. When SMTP recovers: marks Sent and reports Delivered
        smtpSender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var okRes = await handler.Handle(
            new ResendSupportEmailCommand(req.Id, SupportEmailActionModes.ResendRecord, record.Id),
            CancellationToken.None);
        Assert.True(okRes.Data!.Delivered);
        Assert.False(okRes.Data.QueuedForRetry);
        Assert.Null(okRes.Data.ErrorMessage);

        var updated = await db.EmailDeliveryRecords.AsNoTracking().SingleAsync();
        Assert.Equal(EmailDeliveryStatus.Sent, updated.Status);
        Assert.NotNull(updated.SentAt);
        Assert.Null(updated.NextRetryAt);
        Assert.Null(updated.LastError);
    }

    [Fact]
    public async Task Release_ThrowsForbidden_ForAdminAndOtherModerator_AndSucceedsForOwnerOnly()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var customerId = Guid.NewGuid();
        var mod1Id = Guid.NewGuid();
        var mod2Id = Guid.NewGuid();
        var adminId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = customerId, Email = "c@test.com", FullName = "Customer", IsActive = true },
            new ShadowUser { Id = mod1Id, Email = "m1@test.com", FullName = "Mod1", Role = UserRole.Moderator, IsActive = true },
            new ShadowUser { Id = mod2Id, Email = "m2@test.com", FullName = "Mod2", Role = UserRole.Moderator, IsActive = true },
            new ShadowUser { Id = adminId, Email = "a@test.com", FullName = "Admin", Role = UserRole.Admin, IsActive = true });
        await db.SaveChangesAsync();

        var created = (await new CreateSupportRequestCommandHandler(db, new StubUser(customerId, "User", "c@test.com", "Customer"), clock)
            .Handle(new CreateSupportRequestCommand { Category = SupportRequestCategory.Other, Subject = "Need help", Description = "Details" }, CancellationToken.None)).Data!;

        var mod1Handler = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(mod1Id, "Moderator", "m1@test.com", "Mod1"), clock: clock);
        var mod2Handler = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(mod2Id, "Moderator", "m2@test.com", "Mod2"), clock: clock);
        var adminHandler = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(adminId, "Admin", "a@test.com", "Admin"), clock: clock);

        await mod1Handler.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);

        // Neither another Moderator nor Admin can release Mod1's ticket
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            mod2Handler.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Release" }, CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            adminHandler.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Release" }, CancellationToken.None));

        // Another staff cannot silently claim an InProgress ticket
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            mod2Handler.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None));

        // RequestUserInfo action is removed
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            mod1Handler.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "RequestUserInfo" }, CancellationToken.None));

        // Owner can release back to Open
        var released = (await mod1Handler.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Release",
            Reason = "Shift ended"
        }, CancellationToken.None)).Data!;

        Assert.Equal(SupportRequestStatus.Open, released.Status);
        Assert.Null(released.AssignedStaffId);
    }

    [Fact]
    public async Task CustomerView_HidesSystemLogsAndInternalMetadata_WhileResolvePublishesCustomerReply()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var customerId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var adminId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = customerId, Email = "c@test.com", FullName = "Customer", IsActive = true },
            new ShadowUser { Id = modId, Email = "m@test.com", FullName = "Linh", Role = UserRole.Moderator, IsActive = true },
            new ShadowUser { Id = adminId, Email = "a@test.com", FullName = "Admin", Role = UserRole.Admin, IsActive = true });
        await db.SaveChangesAsync();

        var notifierMock = new Mock<ISupportRealtimeNotifier>();

        var created = (await new CreateSupportRequestCommandHandler(
                db, new StubUser(customerId, "User", "c@test.com", "Customer"), clock, notifierMock.Object)
            .Handle(new CreateSupportRequestCommand { Category = SupportRequestCategory.PaymentNotReflected, Subject = "No ticket", Description = "Transferred" }, CancellationToken.None)).Data!;

        // Simulate a legacy System message with IsInternal = false already in DB
        db.SupportRequestMessages.Add(new SupportRequestMessage
        {
            Id = Guid.NewGuid(),
            SupportRequestId = created.Id,
            SenderId = modId,
            SenderRole = "System",
            Content = "Legacy escalated log",
            IsInternal = false,
            CreatedAt = now.AddMinutes(1),
            UpdatedAt = now.AddMinutes(1)
        });
        await db.SaveChangesAsync();

        var modStatus = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(modId, "Moderator", "m@test.com", "Linh"), clock: clock, realtimeNotifier: notifierMock.Object);
        var adminStatus = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(adminId, "Admin", "a@test.com", "Admin"), clock: clock, realtimeNotifier: notifierMock.Object);
        var modReply = new ReplySupportRequestCommandHandler(db, new StubUser(modId, "Moderator", "m@test.com", "Linh"), clock: clock, realtimeNotifier: notifierMock.Object);

        await modStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);
        await modReply.Handle(new ReplySupportRequestCommand { RequestId = created.Id, Content = "Internal check", AsStaff = true, IsInternal = true }, CancellationToken.None);
        await modStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Escalate", Reason = "Need admin verify" }, CancellationToken.None);
        await adminStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "ReturnFromEscalation", Reason = "Verified, inform buyer" }, CancellationToken.None);

        // Internal actions & internal notes must NOT notify the customer
        notifierMock.Verify(n => n.NotifyMessageAddedAsync(created.Id, customerId, true, It.IsAny<CancellationToken>()), Times.Once);
        notifierMock.Verify(n => n.NotifyRequestUpdatedAsync(created.Id, customerId, true, It.IsAny<CancellationToken>()), Times.Never);

        // Resolve publishes customer-visible reply message + internal audit log + notifies customer
        var resolveTime = now.AddMinutes(10);
        clock.Current = resolveTime;
        await modStatus.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Resolve",
            ResolutionCode = SupportResolutionCode.InformationProvided,
            Reason = "We verified your transfer and issued the ticket."
        }, CancellationToken.None);

        notifierMock.Verify(n => n.NotifyRequestUpdatedAsync(created.Id, customerId, true, It.IsAny<CancellationToken>()), Times.Once);

        var customerView = (await new GetSupportRequestDetailQueryHandler(db, new StubUser(customerId, "User"), clock)
            .Handle(new GetSupportRequestDetailQuery(created.Id), CancellationToken.None)).Data!;

        // Customer sees zero System logs, zero internal notes, and no auto-injected chat bubble on Resolve
        Assert.Empty(customerView.Messages);
        Assert.Equal("We verified your transfer and issued the ticket.", customerView.ResolutionSummary);
        Assert.DoesNotContain(customerView.Messages, m => m.SenderRole == "System" || m.IsInternal);
        Assert.Null(customerView.AssignedStaffId);
        Assert.Null(customerView.AssignedStaffName);
        Assert.False(customerView.EscalatedToAdmin);
        Assert.Null(customerView.EscalatedByStaffId);
        Assert.Null(customerView.ResolutionCode);
        Assert.Null(customerView.ClosedReason);
        Assert.Equal(resolveTime.AddHours(72), customerView.AutoCloseAt);
        Assert.True(customerView.CanReopen);

        // Staff view still sees full System audit logs & internal notes
        var staffView = (await new GetStaffSupportDetailQueryHandler(db, clock: clock)
            .Handle(new GetStaffSupportDetailQuery(created.Id), CancellationToken.None)).Data!;
        Assert.Contains(staffView.Request.Messages, m => m.SenderRole == "System");
        Assert.Contains(staffView.Request.Messages, m => m.IsInternal && m.Content == "Internal check");
        Assert.Equal(SupportResolutionCode.InformationProvided, staffView.Request.ResolutionCode);
    }

    [Fact]
    public async Task CustomerActions_GuardConfirmClosedAndResolvedReply_AndClearTimestampsOnReopen()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var customerId = Guid.NewGuid();
        var modId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = customerId, Email = "c@test.com", FullName = "Customer", IsActive = true },
            new ShadowUser { Id = modId, Email = "m@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true });
        await db.SaveChangesAsync();

        var created = (await new CreateSupportRequestCommandHandler(db, new StubUser(customerId, "User", "c@test.com", "Customer"), clock)
            .Handle(new CreateSupportRequestCommand { Category = SupportRequestCategory.Other, Subject = "Q", Description = "Help" }, CancellationToken.None)).Data!;

        var custAction = new CustomerSupportActionCommandHandler(db, new StubUser(customerId, "User"), clock);
        var custReply = new ReplySupportRequestCommandHandler(db, new StubUser(customerId, "User"), clock: clock);
        var modStatus = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(modId, "Moderator", "m@test.com", "Mod"), clock: clock);

        // Cannot ConfirmClosed while still Open or InProgress
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            custAction.Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "ConfirmClosed" }, CancellationToken.None));

        await modStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            custAction.Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "ConfirmClosed" }, CancellationToken.None));

        // Resolve -> customer cannot post reply directly (must Reopen first)
        await modStatus.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Resolve",
            ResolutionCode = SupportResolutionCode.InformationProvided,
            Reason = "Answered"
        }, CancellationToken.None);

        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            custReply.Handle(new ReplySupportRequestCommand { RequestId = created.Id, Content = "Still broken", AsStaff = false }, CancellationToken.None));

        // Reopen clears ResolvedAt/ClosedAt and restores ability to reply
        var reopened = (await custAction.Handle(new CustomerSupportActionCommand
        {
            RequestId = created.Id,
            Action = "Reopen",
            Reason = "Still need help"
        }, CancellationToken.None)).Data!;

        Assert.Equal(SupportRequestStatus.Open, reopened.Status);
        Assert.Null(reopened.ResolvedAt);
        Assert.Null(reopened.ClosedAt);
        Assert.Null(reopened.AutoCloseAt);

        var replyRes = await custReply.Handle(new ReplySupportRequestCommand { RequestId = created.Id, Content = "More details", AsStaff = false }, CancellationToken.None);
        Assert.True(replyRes.Success);

        // Claim -> Resolve -> ConfirmClosed succeeds
        await modStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);
        await modStatus.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Resolve",
            ResolutionCode = SupportResolutionCode.InformationProvided,
            Reason = "Fixed"
        }, CancellationToken.None);

        var confirmed = (await custAction.Handle(new CustomerSupportActionCommand
        {
            RequestId = created.Id,
            Action = "ConfirmClosed"
        }, CancellationToken.None)).Data!;

        Assert.Equal(SupportRequestStatus.Closed, confirmed.Status);
        Assert.NotNull(confirmed.ClosedAt);
    }
}
