using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support;
using TicketShield.Application.Features.Support.Commands.CreateSupportRequest;
using TicketShield.Application.Features.Support.Commands.CustomerSupportAction;
using TicketShield.Application.Features.Support.Commands.ReplySupportRequest;
using TicketShield.Application.Features.Support.Queries.GetMySupportRequests;
using TicketShield.Application.Features.Support.Queries.GetSupportRequestDetail;
using TicketShield.Application.Features.Support.Staff.Commands.ForceReleaseSupportVerification;
using TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;
using TicketShield.Application.Features.Support.Staff.Commands.UpdateStaffSupportStatus;
using TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportDetail;
using TicketShield.Application.Resale;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.UnitTests.Features.Support;

public class SupportWorkflowFollowupTests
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
    public async Task CustomerApis_HideInternalReasonEscalationStatusAndAssignment_AndInternalNotesDoNotBumpUnread()
    {
        const string secretCanary = "INTERNAL_CANARY_DO_NOT_LEAK_991";
        await using var db = CreateMemoryDb();
        var t0 = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(t0);

        var customerId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        db.ShadowUsers.AddRange(
            new ShadowUser { Id = customerId, Email = "buyer@test.com", FullName = "Buyer", IsActive = true },
            new ShadowUser { Id = modId, Email = "mod@test.com", FullName = "Linh Staff", Role = UserRole.Moderator, IsActive = true },
            new ShadowUser { Id = adminId, Email = "admin@test.com", FullName = "Boss Admin", Role = UserRole.Admin, IsActive = true });
        await db.SaveChangesAsync();

        var notifierMock = new Mock<ISupportRealtimeNotifier>();
        var emailMock = new Mock<IEmailService>();
        var customerUser = new StubUser(customerId, "User", "buyer@test.com", "Buyer");
        var modUser = new StubUser(modId, "Moderator", "mod@test.com", "Linh Staff");
        var adminUser = new StubUser(adminId, "Admin", "admin@test.com", "Boss Admin");

        var created = (await new CreateSupportRequestCommandHandler(db, customerUser, clock, notifierMock.Object)
            .Handle(new CreateSupportRequestCommand
            {
                Category = SupportRequestCategory.PaymentNotReflected,
                Subject = "Missing ticket",
                Description = "Paid already"
            }, CancellationToken.None)).Data!;

        // Claim -> Internal note -> Escalate with canary reason -> Admin return with canary guidance
        var modStatus = new UpdateStaffSupportStatusCommandHandler(db, modUser, emailMock.Object, clock, notifierMock.Object);
        var adminStatus = new UpdateStaffSupportStatusCommandHandler(db, adminUser, emailMock.Object, clock, notifierMock.Object);
        var modReply = new ReplySupportRequestCommandHandler(db, modUser, emailMock.Object, clock, notifierMock.Object);

        clock.Current = t0.AddMinutes(5);
        await modStatus.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);

        clock.Current = t0.AddMinutes(10);
        await modReply.Handle(new ReplySupportRequestCommand
        {
            RequestId = created.Id,
            Content = $"Internal note: {secretCanary}",
            AsStaff = true,
            IsInternal = true
        }, CancellationToken.None);
        var claimed = await db.SupportRequests.SingleAsync(r => r.Id == created.Id);
        Assert.Equal(t0.AddMinutes(5).AddHours(72), SupportAutoClosePolicy.Default.ComputeAutoCloseAt(claimed));
        clock.Current = t0.AddMinutes(15);
        await modStatus.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Escalate",
            Reason = $"Escalate: {secretCanary}"
        }, CancellationToken.None);

        // Customer list & detail while EscalatedToAdmin:
        // - Status projected as InProgress
        // - AssignedStaff hidden
        // - Internal canary absent from serialized JSON
        // - Internal note does NOT bump customer UpdatedAt or LastPublicStaffActivityAt (no unread badge!)
        var myList = (await new GetMySupportRequestsQueryHandler(db, customerUser)
            .Handle(new GetMySupportRequestsQuery(), CancellationToken.None)).Data!;
        var summary = Assert.Single(myList);
        Assert.Equal(SupportRequestStatus.InProgress, summary.Status);
        Assert.Null(summary.AssignedStaffId);
        Assert.Null(summary.AssignedStaffName);
        Assert.False(summary.EscalatedToAdmin);
        Assert.Equal(t0, summary.UpdatedAt);
        Assert.Null(summary.LastPublicStaffActivityAt);
        Assert.DoesNotContain(secretCanary, JsonSerializer.Serialize(summary));

        var detailWhileEscalated = (await new GetSupportRequestDetailQueryHandler(db, customerUser, clock)
            .Handle(new GetSupportRequestDetailQuery(created.Id), CancellationToken.None)).Data!;
        Assert.Equal(SupportRequestStatus.InProgress, detailWhileEscalated.Status);
        Assert.Null(detailWhileEscalated.AssignedStaffId);
        Assert.Null(detailWhileEscalated.AssignedStaffName);
        Assert.Empty(detailWhileEscalated.Messages);
        Assert.DoesNotContain(secretCanary, JsonSerializer.Serialize(detailWhileEscalated));

        // Legacy converted dispute with internal reason stored in ResolutionSummary must STILL be sanitized for customer
        var legacyDisputeReq = new SupportRequest
        {
            Id = Guid.NewGuid(),
            Code = "SUP-LEGACY-CONV",
            UserId = customerId,
            Category = SupportRequestCategory.Other,
            Status = SupportRequestStatus.Resolved,
            Subject = "Old convert",
            Description = "Old issue",
            RelatedDisputeId = Guid.NewGuid(),
            ResolutionCode = SupportResolutionCode.ConvertedToDispute,
            ResolutionSummary = $"Converted to Dispute DP-99887766: {secretCanary}",
            ResolvedAt = t0.AddMinutes(20),
            CreatedAt = t0,
            UpdatedAt = t0.AddMinutes(20)
        };
        db.SupportRequests.Add(legacyDisputeReq);
        await db.SaveChangesAsync();

        var legacyCustomerDetail = (await new GetSupportRequestDetailQueryHandler(db, customerUser, clock)
            .Handle(new GetSupportRequestDetailQuery(legacyDisputeReq.Id), CancellationToken.None)).Data!;
        Assert.Equal("Converted to Dispute DP-99887766.", legacyCustomerDetail.ResolutionSummary);
        Assert.DoesNotContain(secretCanary, JsonSerializer.Serialize(legacyCustomerDetail));

        // Staff detail DOES see the canary audit history
        var staffDetail = (await new GetStaffSupportDetailQueryHandler(db, clock: clock)
            .Handle(new GetStaffSupportDetailQuery(created.Id), CancellationToken.None)).Data!;
        Assert.Contains(secretCanary, JsonSerializer.Serialize(staffDetail.Request.Messages));

        // Claim and escalation refresh the public deadline. An internal note never broadcasts.
        notifierMock.Verify(n => n.NotifyRequestUpdatedAsync(created.Id, customerId, true, It.IsAny<CancellationToken>()), Times.Exactly(2));
        notifierMock.Verify(n => n.NotifyMessageAddedAsync(created.Id, customerId, false, It.IsAny<CancellationToken>()), Times.Never);
        clock.Current = t0.AddHours(1);
        var adminReply = new ReplySupportRequestCommandHandler(db, adminUser, emailMock.Object, clock, notifierMock.Object);
        await adminReply.Handle(new ReplySupportRequestCommand
        {
            RequestId = created.Id, Content = "Checking your ticket", AsStaff = true
        }, CancellationToken.None);
        Assert.Equal(clock.Current.AddHours(72), SupportAutoClosePolicy.Default.ComputeAutoCloseAt(claimed));

    }

    [Fact]
    public async Task AutoClosePolicy_LegacyResolvedGetsFullWindowAfterRollout_Respects24hConfig_AndHandlesConcurrency()
    {
        var rolloutAnchor = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var config24h = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Support:AutoCloseAfterHours"] = "24",
                ["Support:AutoCloseRolloutUtc"] = rolloutAnchor.ToString("O")
            })
            .Build();
        var policy24h = new SupportAutoClosePolicy(config24h);

        var dbName = Guid.NewGuid().ToString("D");
        var services = new ServiceCollection();
        services.AddDbContext<TicketShieldDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<ITicketShieldDbContext>(sp => sp.GetRequiredService<TicketShieldDbContext>());
        await using var provider = services.BuildServiceProvider();

        var customerId = Guid.NewGuid();
        var legacyResolvedAt = rolloutAnchor.AddDays(-10); // Resolved 10 days before rollout
        var legacyId = Guid.NewGuid();
        var reopenedId = Guid.NewGuid();
        var openId = Guid.NewGuid();

        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            db.ShadowUsers.Add(new ShadowUser { Id = customerId, Email = "c@test.com", FullName = "Cust", IsActive = true });
            db.SupportRequests.AddRange(
                new SupportRequest
                {
                    Id = legacyId,
                    Code = "SUP-LEGACY-RES",
                    UserId = customerId,
                    Category = SupportRequestCategory.Other,
                    Status = SupportRequestStatus.Resolved,
                    Subject = "Legacy resolved",
                    Description = "Desc",
                    ResolvedAt = legacyResolvedAt,
                    CreatedAt = legacyResolvedAt.AddHours(-2),
                    UpdatedAt = legacyResolvedAt
                },
                new SupportRequest
                {
                    Id = reopenedId,
                    Code = "SUP-REOPEN-RACE",
                    UserId = customerId,
                    Category = SupportRequestCategory.Other,
                    Status = SupportRequestStatus.Resolved,
                    Subject = "About to reopen",
                    Description = "Desc",
                    ResolvedAt = rolloutAnchor.AddHours(1),
                    CreatedAt = rolloutAnchor,
                    UpdatedAt = rolloutAnchor.AddHours(1)
                },
                new SupportRequest
                {
                    Id = openId,
                    Code = "SUP-OPEN-OLD",
                    UserId = customerId,
                    Category = SupportRequestCategory.Other,
                    Status = SupportRequestStatus.Open,
                    Subject = "Old open",
                    Description = "Desc",
                    CreatedAt = rolloutAnchor.AddDays(-20),
                    UpdatedAt = rolloutAnchor.AddDays(-20)
                });
            await db.SaveChangesAsync();
        }

        // At rollout + 23h: DTO shows AutoCloseAt = rollout + 24h (using 24h config), legacy NOT closed yet, real ResolvedAt preserved
        var clock = new MutableClock(rolloutAnchor.AddHours(23));
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            var detail = (await new GetSupportRequestDetailQueryHandler(db, new StubUser(customerId, "User"), clock, policy24h)
                .Handle(new GetSupportRequestDetailQuery(legacyId), CancellationToken.None)).Data!;
            Assert.Equal(rolloutAnchor.AddHours(24), detail.AutoCloseAt);
            Assert.Equal(legacyResolvedAt, detail.ResolvedAt);
        }

        var worker = new SupportAutoCloseWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SupportAutoCloseWorker>.Instance,
            config24h,
            clock,
            policy24h);
        Assert.Equal(0, await worker.RunOnceAsync());

        // Customer reopens reopenedId right before sweep
        clock.Current = rolloutAnchor.AddHours(25);
        using (var reopenScope = provider.CreateScope())
        {
            var db = reopenScope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            await new CustomerSupportActionCommandHandler(db, new StubUser(customerId, "User"), clock, autoClosePolicy: policy24h)
                .Handle(new CustomerSupportActionCommand { RequestId = reopenedId, Action = "Reopen", Reason = "Still broken" }, CancellationToken.None);
        }

        // Two workers run at rollout + 25h -> stale requests close once while reopened stays Open
        var worker2 = new SupportAutoCloseWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<SupportAutoCloseWorker>.Instance,
            config24h,
            clock,
            policy24h);
        var closed1 = await worker.RunOnceAsync();
        var closed2 = await worker2.RunOnceAsync();
        Assert.Equal(2, closed1 + closed2);

        using (var verifyScope = provider.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TicketShieldDbContext>();
            var legacy = await db.SupportRequests.Include(r => r.Messages).SingleAsync(r => r.Id == legacyId);
            var reopened = await db.SupportRequests.SingleAsync(r => r.Id == reopenedId);
            var open = await db.SupportRequests.SingleAsync(r => r.Id == openId);

            Assert.Equal(SupportRequestStatus.Closed, legacy.Status);
            Assert.Equal(legacyResolvedAt, legacy.ResolvedAt); // Real ResolvedAt preserved
            Assert.Contains("24 hours", legacy.ClosedReason);
            Assert.Single(legacy.Messages, m => m.SenderRole == "System" && m.IsInternal);

            Assert.Equal(SupportRequestStatus.Open, reopened.Status);
            Assert.Equal(SupportRequestStatus.Closed, open.Status);
        }
    }

    [Fact]
    public async Task InProgressPermissions_EnforceOwnerOnlyForReleaseEscalateResolve_AndRemoveStaffCloseShortcut()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 13, 11, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);

        var custId = Guid.NewGuid();
        var modAId = Guid.NewGuid();
        var modBId = Guid.NewGuid();
        var adminId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = custId, Email = "c@test.com", FullName = "Customer", IsActive = true },
            new ShadowUser { Id = modAId, Email = "ma@test.com", FullName = "Mod A", Role = UserRole.Moderator, IsActive = true },
            new ShadowUser { Id = modBId, Email = "mb@test.com", FullName = "Mod B", Role = UserRole.Moderator, IsActive = true },
            new ShadowUser { Id = adminId, Email = "ad@test.com", FullName = "Admin", Role = UserRole.Admin, IsActive = true });
        await db.SaveChangesAsync();

        var created = (await new CreateSupportRequestCommandHandler(db, new StubUser(custId, "User"), clock)
            .Handle(new CreateSupportRequestCommand { Category = SupportRequestCategory.Other, Subject = "Issue", Description = "Help" }, CancellationToken.None)).Data!;

        var modA = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(modAId, "Moderator", "ma@test.com", "Mod A"), clock: clock);
        var modB = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(modBId, "Moderator", "mb@test.com", "Mod B"), clock: clock);
        var admin = new UpdateStaffSupportStatusCommandHandler(db, new StubUser(adminId, "Admin", "ad@test.com", "Admin"), clock: clock);

        var reply = new ReplySupportRequestCommand { RequestId = created.Id, AsStaff = true, Content = "Public reply" };
        var ownerUser = new StubUser(modAId, "Moderator");
        var otherUser = new StubUser(modBId, "Moderator");
        var adminUser = new StubUser(adminId, "Admin");
        var ownerReply = new ReplySupportRequestCommandHandler(db, ownerUser, clock: clock);
        var otherReply = new ReplySupportRequestCommandHandler(db, otherUser, clock: clock);
        var adminReply = new ReplySupportRequestCommandHandler(db, adminUser, clock: clock);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => ownerReply.Handle(reply, default));

        // Mod A claims Open ticket
        await modA.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);

        var detailQuery = new GetStaffSupportDetailQuery(created.Id);
        var otherDetail = (await new GetStaffSupportDetailQueryHandler(db, currentUser: otherUser)
            .Handle(detailQuery, default)).Data!.Context.Eligibility;
        Assert.False(otherDetail.CanReplyPublic);
        Assert.False(otherDetail.CanResendEmail);
        Assert.False(otherDetail.CanUnlockTicket);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => otherReply.Handle(reply, default));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => adminReply.Handle(reply, default));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            new ResendSupportEmailCommandHandler(db, Mock.Of<IEmailService>(), currentUser: otherUser)
                .Handle(new ResendSupportEmailCommand(created.Id, Mode: "ResendRecord"), default));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            new ForceReleaseSupportVerificationCommandHandler(db, Mock.Of<ITicketVerificationService>(), otherUser)
                .Handle(new ForceReleaseSupportVerificationCommand(created.Id, null, "Check"), default));
        Assert.True((await ownerReply.Handle(reply, default)).Success);
        Assert.True((await otherReply.Handle(new ReplySupportRequestCommand
        {
            RequestId = created.Id, AsStaff = true, IsInternal = true, Content = "Staff note"
        }, default)).Success);

        // Mod B & Admin BOTH get 403 for Release, Escalate, and Resolve while Mod A owns InProgress ticket
        foreach (var nonOwner in new[] { modB, admin })
        {
            await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
                nonOwner.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Release" }, CancellationToken.None));
            await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
                nonOwner.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Escalate", Reason = "Test" }, CancellationToken.None));
            await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
                nonOwner.Handle(new UpdateStaffSupportStatusCommand
                {
                    RequestId = created.Id,
                    Action = "Resolve",
                    ResolutionCode = SupportResolutionCode.InformationProvided,
                    Reason = "Trying to resolve another owner's ticket"
                }, CancellationToken.None));
        }

        // Staff Close shortcut is removed
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            admin.Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Close", Reason = "Shortcut" }, CancellationToken.None));

        // Mod A escalates -> AssignedStaff stays Mod A -> Admin returns -> back to InProgress owned by Mod A
        var escalated = (await modA.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "Escalate",
            Reason = "Need admin verification"
        }, CancellationToken.None)).Data!;
        Assert.Equal(SupportRequestStatus.EscalatedToAdmin, escalated.Status);
        Assert.Equal(modAId, escalated.AssignedStaffId);
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => ownerReply.Handle(reply, default));
        var adminDetail = (await new GetStaffSupportDetailQueryHandler(db, currentUser: adminUser)
            .Handle(detailQuery, default)).Data!.Context.Eligibility;
        Assert.True(adminDetail.CanReplyPublic);
        Assert.True((await adminReply.Handle(reply, default)).Success);

        var returned = (await admin.Handle(new UpdateStaffSupportStatusCommand
        {
            RequestId = created.Id,
            Action = "ReturnFromEscalation",
            Reason = "Checked ledger, reply to buyer"
        }, CancellationToken.None)).Data!;
        Assert.Equal(SupportRequestStatus.InProgress, returned.Status);
        Assert.Equal(modAId, returned.AssignedStaffId);
    }

    [Fact]
    public async Task IncrementalCursor_WithAfterAndAfterId_DoesNotDropSameTimestampMessages()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var customerId = Guid.NewGuid();
        var modId = Guid.NewGuid();
        var reqId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = customerId, Email = "c@test.com", FullName = "Cust", IsActive = true },
            new ShadowUser { Id = modId, Email = "m@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true });

        var id1 = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var id2 = Guid.Parse("00000000-0000-0000-0000-000000000002");

        var req = new SupportRequest
        {
            Id = reqId,
            Code = "SUP-SAME-TS",
            UserId = customerId,
            Category = SupportRequestCategory.Other,
            Status = SupportRequestStatus.InProgress,
            Subject = "Same ts",
            Description = "Desc",
            CreatedAt = now.AddMinutes(-5),
            UpdatedAt = now
        };
        db.SupportRequests.Add(req);
        db.SupportRequestMessages.AddRange(
            new SupportRequestMessage { Id = id1, SupportRequestId = reqId, SenderId = modId, SenderRole = "Moderator", Content = "First", IsInternal = false, CreatedAt = now, UpdatedAt = now },
            new SupportRequestMessage { Id = id2, SupportRequestId = reqId, SenderId = modId, SenderRole = "Moderator", Content = "Second", IsInternal = false, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        var incremental = (await new GetSupportRequestDetailQueryHandler(db, new StubUser(customerId, "User"))
            .Handle(new GetSupportRequestDetailQuery(reqId, After: now, AfterId: id1), CancellationToken.None)).Data!;

        var msg = Assert.Single(incremental.Messages);
        Assert.Equal(id2, msg.Id);
        Assert.Equal("Second", msg.Content);
    }

    [Fact]
    public async Task ResendEmail_EnforcesOrderLinkRecipientModeCapAndDuplicateClickProtection()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 13, 13, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);

        var buyerId = Guid.NewGuid();
        var otherBuyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var modId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = buyerId, Email = "buyer@test.com", FullName = "Buyer", IsActive = true },
            new ShadowUser { Id = otherBuyerId, Email = "other@test.com", FullName = "Other", IsActive = true },
            new ShadowUser { Id = sellerId, Email = "seller@test.com", FullName = "Seller", IsActive = true },
            new ShadowUser { Id = modId, Email = "mod@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true });

        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event
        {
            Id = Guid.NewGuid(), OrganizerId = org.Id, Name = "Concert A", Venue = "V",
            EventStartAt = now.AddDays(3), EventEndAt = now.AddDays(3).AddHours(3), ResaleDeadline = now.AddDays(2), Organizer = org
        };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "VIP", OriginalPrice = 500_000m, Event = ev };
        var listingA = new ResaleListing { Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = sellerId, OriginalTicketCode = "TKT-A", OriginalPrice = 500_000m, ResalePrice = 500_000m, ListingStatus = ListingStatus.Sold };
        var listingB = new ResaleListing { Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = sellerId, OriginalTicketCode = "TKT-B", OriginalPrice = 500_000m, ResalePrice = 500_000m, ListingStatus = ListingStatus.Sold };
        var listingC = new ResaleListing { Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = sellerId, OriginalTicketCode = "TKT-C", OriginalPrice = 500_000m, ResalePrice = 500_000m, ListingStatus = ListingStatus.Sold };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ResaleListings.AddRange(listingA, listingB, listingC);

        var orderA = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = listingA.Id, BuyerId = buyerId, SellerId = sellerId,
            PaymentReference = "TSORDERA", Status = EscrowStatus.Locked, NewTicketCode = "TKT-NEW-A",
            CreatedAt = now.AddHours(-3), UpdatedAt = now.AddHours(-3)
        };
        var orderB = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = listingB.Id, BuyerId = buyerId, SellerId = sellerId,
            PaymentReference = "TSORDERB", Status = EscrowStatus.Locked, NewTicketCode = "TKT-NEW-B",
            CreatedAt = now.AddHours(-2), UpdatedAt = now.AddHours(-2)
        };
        var orderC = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = listingC.Id, BuyerId = buyerId, SellerId = sellerId,
            PaymentReference = "TSORDERC", Status = EscrowStatus.Released,
            CreatedAt = now.AddHours(-1), UpdatedAt = now.AddHours(-1)
        };
        db.EscrowTransactions.AddRange(orderA, orderB, orderC);

        var emailA = new EmailDeliveryRecord
        {
            Id = Guid.NewGuid(), RecipientEmail = "buyer@test.com", Subject = "Ticket A", HtmlBody = "<p>A</p>",
            Category = "BuyerTicketIssued", RelatedEntityId = orderA.Id, Status = EmailDeliveryStatus.Failed,
            AttemptCount = 1, CreatedAt = now.AddMinutes(-30), UpdatedAt = now.AddMinutes(-30)
        };
        var emailBNewerFailed = new EmailDeliveryRecord
        {
            Id = Guid.NewGuid(), RecipientEmail = "buyer@test.com", Subject = "Ticket B", HtmlBody = "<p>B</p>",
            Category = "BuyerTicketIssued", RelatedEntityId = orderB.Id, Status = EmailDeliveryStatus.Failed,
            AttemptCount = 1, CreatedAt = now.AddMinutes(-5), UpdatedAt = now.AddMinutes(-5)
        };
        var legacyUnlinked = new EmailDeliveryRecord
        {
            Id = Guid.NewGuid(), RecipientEmail = "buyer@test.com", Subject = "Legacy", HtmlBody = "<p>L</p>",
            Category = "Transactional", RelatedEntityId = null, Status = EmailDeliveryStatus.Failed,
            AttemptCount = 1, CreatedAt = now.AddMinutes(-40), UpdatedAt = now.AddMinutes(-40)
        };
        var otherCustomerEmail = new EmailDeliveryRecord
        {
            Id = Guid.NewGuid(), RecipientEmail = "other@test.com", Subject = "Other", HtmlBody = "<p>O</p>",
            Category = "BuyerTicketIssued", RelatedEntityId = orderA.Id, Status = EmailDeliveryStatus.Failed,
            AttemptCount = 1, CreatedAt = now.AddMinutes(-10), UpdatedAt = now.AddMinutes(-10)
        };
        db.EmailDeliveryRecords.AddRange(emailA, emailBNewerFailed, legacyUnlinked, otherCustomerEmail);

        var reqA = new SupportRequest
        {
            Id = Guid.NewGuid(), Code = "SUP-ORDER-A", UserId = buyerId, Category = SupportRequestCategory.EmailNotReceived,
            Status = SupportRequestStatus.InProgress, AssignedStaffId = modId, Subject = "No email A", Description = "Missing A", RelatedEscrowId = orderA.Id
        };
        var reqUnlinked = new SupportRequest
        {
            Id = Guid.NewGuid(), Code = "SUP-UNLINKED", UserId = buyerId, Category = SupportRequestCategory.EmailNotReceived,
            Status = SupportRequestStatus.InProgress, AssignedStaffId = modId, Subject = "No order", Description = "Where is email"
        };
        db.SupportRequests.AddRange(reqA, reqUnlinked);
        await db.SaveChangesAsync();

        // Two-screenshot scenario: customer has 3 orders, unlinked ticket must NOT auto-pick any order
        var unlinkedContext = (await new GetStaffSupportDetailQueryHandler(db, clock: clock, currentUser: new StubUser(modId, "Moderator"))
            .Handle(new GetStaffSupportDetailQuery(reqUnlinked.Id), CancellationToken.None)).Data!.Context;
        Assert.Null(unlinkedContext.Escrow);
        Assert.False(unlinkedContext.Eligibility.CanResendEmail);
        Assert.False(unlinkedContext.Eligibility.CanSendIssuedTicketEmail);
        Assert.Equal("No order linked to this request.", unlinkedContext.Eligibility.SendIssuedTicketEmailDisabledReason);
        Assert.All(unlinkedContext.RecentEmails, e => Assert.False(e.CanResend)); // only legacy view-only

        // Request A context sees emailA as resendable, legacy as view-only, and does NOT include orderB's email
        var ctxA = (await new GetStaffSupportDetailQueryHandler(db, clock: clock, currentUser: new StubUser(modId, "Moderator"))
            .Handle(new GetStaffSupportDetailQuery(reqA.Id), CancellationToken.None)).Data!.Context;
        Assert.Contains(ctxA.RecentEmails, e => e.Id == emailA.Id && e.CanResend);
        Assert.Contains(ctxA.RecentEmails, e => e.Id == legacyUnlinked.Id && !e.CanResend && !e.IsLinked);
        Assert.DoesNotContain(ctxA.RecentEmails, e => e.Id == emailBNewerFailed.Id);
        Assert.True(ctxA.Eligibility.CanSendIssuedTicketEmail);

        var emailMock = new Mock<IEmailService>();
        emailMock.Setup(e => e.TrySendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EmailSendResult(true));
        var handler = new ResendSupportEmailCommandHandler(db, emailMock.Object, currentUser: new StubUser(modId, "Moderator"), clock: clock);

        // Missing emailRecordId rejected (no auto-pick)
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.ResendRecord, null), CancellationToken.None));

        // Order B email rejected from Request A
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.ResendRecord, emailBNewerFailed.Id), CancellationToken.None));

        // Other customer's email rejected
        await Assert.ThrowsAsync<ForbiddenAccessException>(() =>
            handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.ResendRecord, otherCustomerEmail.Id), CancellationToken.None));

        // Legacy unlinked email rejected (view-only)
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.ResendRecord, legacyUnlinked.Id), CancellationToken.None));

        // Explicit Order A email succeeds (#1/3)
        var ok1 = await handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.ResendRecord, emailA.Id), CancellationToken.None);
        Assert.True(ok1.Data!.Delivered);

        // Immediate duplicate click (<15s) rejected
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.ResendRecord, emailA.Id), CancellationToken.None));

        // Advance past cooldown -> SendIssuedTicket (#2/3) & ResendRecord (#3/3) share cap of 3 -> 4th rejected
        clock.Current = clock.Current.AddSeconds(20);
        var ok2 = await handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.SendIssuedTicket, EscrowId: orderA.Id), CancellationToken.None);
        Assert.True(ok2.Data!.Delivered);

        clock.Current = clock.Current.AddSeconds(20);
        var ok3 = await handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.ResendRecord, emailA.Id), CancellationToken.None);
        Assert.True(ok3.Data!.Delivered);

        clock.Current = clock.Current.AddSeconds(20);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ResendSupportEmailCommand(reqA.Id, SupportEmailActionModes.SendIssuedTicket, EscrowId: orderA.Id), CancellationToken.None));
    }

    [Fact]
    public async Task ForceUnlock_VerifiesSessionOwnershipStateAndPerTicketBlocking_AndSurfacesServiceOutage()
    {
        await using var db = CreateMemoryDb();
        var now = new DateTimeOffset(2026, 12, 13, 14, 0, 0, TimeSpan.Zero);
        var sellerId = Guid.NewGuid();
        var modId = Guid.NewGuid();

        db.ShadowUsers.AddRange(
            new ShadowUser { Id = sellerId, Email = "s@test.com", FullName = "Seller", IsActive = true },
            new ShadowUser { Id = modId, Email = "m@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true });

        var busyListing = new ResaleListing
        {
            Id = Guid.NewGuid(), EventId = Guid.NewGuid(), TierId = Guid.NewGuid(), SellerId = sellerId,
            OriginalTicketCode = "TKT-BUSY", OriginalPrice = 100_000m, ResalePrice = 100_000m,
            ListingStatus = ListingStatus.Transacting
        };
        db.ResaleListings.Add(busyListing);

        var req = new SupportRequest
        {
            Id = Guid.NewGuid(), Code = "SUP-UNLOCK-2", UserId = sellerId,
            Category = SupportRequestCategory.TicketLockedWhileListing, Status = SupportRequestStatus.InProgress,
            AssignedStaffId = modId,
            Subject = "Stuck lock", Description = "Help unlock"
        };
        db.SupportRequests.Add(req);
        await db.SaveChangesAsync();

        var verMock = new Mock<ITicketVerificationService>();
        verMock.Setup(v => v.GetActiveSessions(sellerId.ToString("D"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[]
            {
                new ActiveVerificationSessionDto("verif-safe", "TKT-SAFE", "Verified", null, null, null, null, null, null, null, null, null, null, null, now.AddMinutes(-5)),
                new ActiveVerificationSessionDto("verif-busy", "TKT-BUSY", "Verified", null, null, null, null, null, null, null, null, null, null, null, now.AddMinutes(-3)),
                new ActiveVerificationSessionDto("verif-closed", "TKT-DONE", "Closed", null, null, null, null, null, null, null, null, null, null, null, now.AddMinutes(-1))
            });

        var handler = new ForceReleaseSupportVerificationCommandHandler(db, verMock.Object, new StubUser(modId, "Moderator"));

        // Rejects another user's / unknown verificationId even when explicitly supplied
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ForceReleaseSupportVerificationCommand(req.Id, "verif-other-user", "Unlock"), CancellationToken.None));

        // Rejects already-Closed session
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ForceReleaseSupportVerificationCommand(req.Id, "verif-closed", "Unlock"), CancellationToken.None));

        // Rejects TKT-BUSY because its listing is Transacting
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            handler.Handle(new ForceReleaseSupportVerificationCommand(req.Id, "verif-busy", "Unlock"), CancellationToken.None));

        verMock.Verify(v => v.ForceCloseByStaffAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Unlocks TKT-SAFE cleanly & logs reason internally
        var unlocked = await handler.Handle(new ForceReleaseSupportVerificationCommand(req.Id, "verif-safe", "Stuck after browser crash"), CancellationToken.None);
        Assert.Equal("verif-safe", unlocked.Data);
        verMock.Verify(v => v.ForceCloseByStaffAsync("verif-safe", modId.ToString("D"), It.IsAny<CancellationToken>()), Times.Once);

        var audit = await db.SupportRequestMessages.SingleAsync(m => m.SupportRequestId == req.Id);
        Assert.True(audit.IsInternal);
        Assert.Contains("Stuck after browser crash", audit.Content);

        // Service outage is surfaced in 360 context instead of silently ignored
        verMock.Setup(v => v.GetActiveSessions(sellerId.ToString("D"), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("gRPC unavailable"));
        var detailOutage = (await new GetStaffSupportDetailQueryHandler(db, verMock.Object, currentUser: new StubUser(modId, "Moderator"))
            .Handle(new GetStaffSupportDetailQuery(req.Id), CancellationToken.None)).Data!.Context;
        Assert.True(detailOutage.Eligibility.VerificationServiceUnavailable);
        Assert.False(detailOutage.Eligibility.CanUnlockTicket);
        Assert.Contains("unavailable", detailOutage.Eligibility.UnlockTicketDisabledReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Escalation_RejectsRetiredDisputeAction_AndLeavesPaymentLocked()
    {
        var (conn, db) = CreateSqliteDb();
        await using var _c = conn;
        await using var _db = db;

        var now = DateTimeOffset.UtcNow;
        var org = new Organizer { Id = Guid.NewGuid(), Name = "Org", OfficialEmail = "org@test.com" };
        var ev = new Event { Id = Guid.NewGuid(), OrganizerId = org.Id, Name = "Show", Venue = "V", EventStartAt = now.AddDays(3), EventEndAt = now.AddDays(3).AddHours(3), ResaleDeadline = now.AddDays(2), Organizer = org };
        var tier = new TicketTier { Id = Guid.NewGuid(), EventId = ev.Id, TierName = "VIP", OriginalPrice = 500_000m, Event = ev };
        var seller = new ShadowUser { Id = Guid.NewGuid(), Email = "s@test.com", FullName = "Seller", IsActive = true };
        var buyer = new ShadowUser { Id = Guid.NewGuid(), Email = "b@test.com", FullName = "Buyer", IsActive = true };
        var mod = new ShadowUser { Id = Guid.NewGuid(), Email = "m@test.com", FullName = "Mod", Role = UserRole.Moderator, IsActive = true };
        var admin = new ShadowUser { Id = Guid.NewGuid(), Email = "a@test.com", FullName = "Admin", Role = UserRole.Admin, IsActive = true };
        var ticket = new Ticket { Id = Guid.NewGuid(), TicketCode = "T1", EventId = ev.Id, TierId = tier.Id, CurrentOwnerId = buyer.Id, OriginalPrice = 500_000m, Status = TicketStatus.Valid };
        var listing = new ResaleListing { Id = Guid.NewGuid(), EventId = ev.Id, TierId = tier.Id, SellerId = seller.Id, TicketId = ticket.Id, OriginalTicketCode = "T1", OriginalPrice = 500_000m, ResalePrice = 500_000m, ListingStatus = ListingStatus.Sold };
        var escrow = new EscrowTransaction
        {
            Id = Guid.NewGuid(), ListingId = listing.Id, BuyerId = buyer.Id, SellerId = seller.Id,
            OriginalTicketPrice = 500_000m, BuyerFee = 25_000m, SellerFee = 15_000m, TotalBuyerPaid = 525_000m, NetSellerPayout = 485_000m,
            PaymentReference = "TSLOCK99", Status = EscrowStatus.Locked, InSettlementBuffer = true, UnlockAt = now.AddHours(20), TransferredAt = now.AddHours(-2)
        };
        db.Organizers.Add(org);
        db.Events.Add(ev);
        db.TicketTiers.Add(tier);
        db.ShadowUsers.AddRange(seller, buyer, mod, admin);
        db.Tickets.Add(ticket);
        db.ResaleListings.Add(listing);
        db.EscrowTransactions.Add(escrow);
        await db.SaveChangesAsync();

        var buyerUser = new StubUser(buyer.Id, "User", "b@test.com", "Buyer");
        var modUser = new StubUser(mod.Id, "Moderator", "m@test.com", "Mod");

        var created = (await new CreateSupportRequestCommandHandler(db, buyerUser)
            .Handle(new CreateSupportRequestCommand { Subject = "Bad QR", Description = "Cannot scan", PaymentReference = "TSLOCK99" }, CancellationToken.None)).Data!;
        await new UpdateStaffSupportStatusCommandHandler(db, modUser)
            .Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Claim" }, CancellationToken.None);
        await new UpdateStaffSupportStatusCommandHandler(db, modUser)
            .Handle(new UpdateStaffSupportStatusCommand { RequestId = created.Id, Action = "Escalate", Reason = "Check" }, CancellationToken.None);

        var buyerWhileEsc = (await new GetSupportRequestDetailQueryHandler(db, buyerUser)
            .Handle(new GetSupportRequestDetailQuery(created.Id), CancellationToken.None)).Data!;
        Assert.Null(buyerWhileEsc.RelatedDisputeId);
        await Assert.ThrowsAsync<BusinessRuleViolationException>(() =>
            new CustomerSupportActionCommandHandler(db, buyerUser)
                .Handle(new CustomerSupportActionCommand { RequestId = created.Id, Action = "ConfirmDisputeConvert" }, CancellationToken.None));

        Assert.False(await db.Disputes.AnyAsync());
        Assert.Equal(EscrowStatus.Locked, (await db.EscrowTransactions.SingleAsync()).Status);
    }
}
