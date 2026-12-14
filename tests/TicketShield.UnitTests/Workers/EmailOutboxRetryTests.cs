using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TicketShield.Application.Common.Configurations;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.Attention;
using TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Services;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.UnitTests.Workers;

public class EmailOutboxRetryTests
{
    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private static (ServiceProvider provider, TicketShieldDbContext db) BuildServices(
        ISmtpMailSender sender,
        TimeProvider clock,
        bool configureSmtpHost = true)
    {
        var dbName = Guid.NewGuid().ToString("D");
        var services = new ServiceCollection();
        services.AddDbContext<TicketShieldDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<ITicketShieldDbContext>(p => p.GetRequiredService<TicketShieldDbContext>());
        services.AddSingleton(sender);
        services.AddSingleton(clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(Options.Create(new SmtpSettings
        {
            Host = configureSmtpHost ? "smtp.test.local" : string.Empty,
            Port = 587,
            SenderEmail = "noreply@ticketshield.vn",
            SenderName = "TicketShield"
        }));

        var provider = services.BuildServiceProvider();
        var db = provider.GetRequiredService<TicketShieldDbContext>();
        return (provider, db);
    }

    [Fact]
    public async Task SendEmailAsync_WhenSmtpFails_PersistsFailedOutboxRecord_InsteadOfSilentlyDropping()
    {
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var sender = new Mock<ISmtpMailSender>();
        sender.Setup(s => s.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SmtpException("SMTP timeout"));

        var setup = BuildServices(sender.Object, clock);
        using var _ = setup.provider;
        var scopeFactory = setup.provider.GetRequiredService<IServiceScopeFactory>();
        var emailService = new SmtpEmailService(
            Options.Create(new SmtpSettings { Host = "smtp.test.local", Port = 587, SenderEmail = "noreply@ticketshield.vn" }),
            NullLogger<SmtpEmailService>.Instance,
            scopeFactory,
            clock,
            sender.Object);

        await emailService.SendEmailAsync("buyer@test.com", "Ticket Issued", "<p>QR</p>", CancellationToken.None);

        var record = await setup.db.EmailDeliveryRecords.AsNoTracking().SingleAsync();
        Assert.Equal("buyer@test.com", record.RecipientEmail);
        Assert.Equal("Ticket Issued", record.Subject);
        Assert.Equal(EmailDeliveryStatus.Failed, record.Status);
        Assert.Equal(1, record.AttemptCount);
        Assert.Equal(5, record.MaxAttempts);
        Assert.Contains("SMTP timeout", record.LastError);
        Assert.Equal(now.AddSeconds(30), record.NextRetryAt);
    }

    [Fact]
    public async Task EmailRetryWorker_MarksSentWhenRetrySucceeds_AndMarksExhaustedAtMaxAttempts()
    {
        var now = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var sender = new Mock<ISmtpMailSender>();
        sender.Setup(s => s.SendAsync("ok@test.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        sender.Setup(s => s.SendAsync("bad@test.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SmtpException("Mailbox unavailable"));

        var setup = BuildServices(sender.Object, clock);
        using var _ = setup.provider;
        setup.db.EmailDeliveryRecords.AddRange(
            new EmailDeliveryRecord
            {
                Id = Guid.NewGuid(),
                RecipientEmail = "ok@test.com",
                Subject = "Retry OK",
                HtmlBody = "<p>ok</p>",
                Status = EmailDeliveryStatus.Failed,
                AttemptCount = 1,
                MaxAttempts = 5,
                NextRetryAt = now.AddSeconds(-5)
            },
            new EmailDeliveryRecord
            {
                Id = Guid.NewGuid(),
                RecipientEmail = "bad@test.com",
                Subject = "Retry Final Fail",
                HtmlBody = "<p>bad</p>",
                Status = EmailDeliveryStatus.Failed,
                AttemptCount = 4,
                MaxAttempts = 5,
                NextRetryAt = now.AddSeconds(-1)
            });
        await setup.db.SaveChangesAsync();

        var worker = new EmailRetryWorker(
            setup.provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<EmailRetryWorker>.Instance,
            clock);

        var processed = await worker.ProcessDueRetriesAsync(CancellationToken.None);

        Assert.Equal(2, processed);

        await using var verifyDb = setup.provider.CreateAsyncScope().ServiceProvider.GetRequiredService<TicketShieldDbContext>();
        var okRecord = await verifyDb.EmailDeliveryRecords.SingleAsync(r => r.RecipientEmail == "ok@test.com");
        var badRecord = await verifyDb.EmailDeliveryRecords.SingleAsync(r => r.RecipientEmail == "bad@test.com");

        Assert.Equal(EmailDeliveryStatus.Sent, okRecord.Status);
        Assert.Equal(now, okRecord.SentAt);
        Assert.Null(okRecord.NextRetryAt);
        Assert.Null(okRecord.LastError);

        Assert.Equal(EmailDeliveryStatus.Exhausted, badRecord.Status);
        Assert.Equal(5, badRecord.AttemptCount);
        Assert.Null(badRecord.NextRetryAt);
    }

    [Fact]
    public async Task GetAdminAttentionQuery_CountsFailedAndExhaustedEmails()
    {
        var now = DateTimeOffset.UtcNow;
        var setup = BuildServices(Mock.Of<ISmtpMailSender>(), new MutableTimeProvider(now));
        using var _ = setup.provider;
        setup.db.EmailDeliveryRecords.AddRange(
            new EmailDeliveryRecord
            {
                RecipientEmail = "a@test.com",
                Subject = "S1",
                HtmlBody = "B1",
                Status = EmailDeliveryStatus.Failed,
                AttemptCount = 2
            },
            new EmailDeliveryRecord
            {
                RecipientEmail = "b@test.com",
                Subject = "S2",
                HtmlBody = "B2",
                Status = EmailDeliveryStatus.Exhausted,
                AttemptCount = 5
            },
            new EmailDeliveryRecord
            {
                RecipientEmail = "c@test.com",
                Subject = "S3",
                HtmlBody = "B3",
                Status = EmailDeliveryStatus.Sent,
                AttemptCount = 1,
                SentAt = now
            });
        await setup.db.SaveChangesAsync();

        var handler = new GetAdminAttentionQueryHandler(setup.db);
        var result = await handler.Handle(new GetAdminAttentionQuery(), CancellationToken.None);

        var item = Assert.Single(result.Data!.Items, i => i.Key == "failedEmails");
        Assert.Equal(2, item.Count);
    }

    [Fact]
    public async Task InterruptedManualResend_RecoversPendingEmailAfterGracePeriod()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var smtp = new Mock<ISmtpMailSender>();
        var (provider, db) = BuildServices(smtp.Object, clock);
        using var services = provider;
        var worker = new EmailRetryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), NullLogger<EmailRetryWorker>.Instance, clock);
        var staffId = Guid.NewGuid();
        var buyer = new ShadowUser { Email = "buyer@test.com", FullName = "Buyer" };
        var ticket = new SupportRequest
        {
            UserId = buyer.Id,
            User = buyer,
            Code = "SUP-RECOVERY",
            Status = SupportRequestStatus.InProgress,
            AssignedStaffId = staffId
        };
        var email = new EmailDeliveryRecord
        {
            RecipientEmail = buyer.Email, Subject = "Ticket", HtmlBody = "<p>Ticket</p>",
            RelatedEntityId = ticket.Id, Status = EmailDeliveryStatus.Failed
        };
        db.AddRange(ticket, email);
        await db.SaveChangesAsync();
        var staff = new Mock<ICurrentUserService>();
        staff.SetupGet(s => s.UserId).Returns(staffId);
        staff.SetupGet(s => s.Role).Returns("Moderator");
        var interrupted = new Mock<IEmailService>();
        async Task<EmailSendResult> StopDuringSend()
        {
            clock.Current = clock.Current.AddMinutes(1);
            Assert.Equal(0, await worker.ProcessDueRetriesAsync());
            throw new OperationCanceledException("Sender stopped before recording SMTP outcome.");
        }
        interrupted.Setup(s => s.TrySendEmailAsync(buyer.Email, email.Subject, email.HtmlBody, false, It.IsAny<CancellationToken>()))
            .Returns(StopDuringSend);
        var handler = new ResendSupportEmailCommandHandler(db, interrupted.Object, currentUser: staff.Object, clock: clock);
        await Assert.ThrowsAsync<OperationCanceledException>(() => handler.Handle(
            new ResendSupportEmailCommand(ticket.Id, SupportEmailActionModes.ResendRecord, email.Id), default));
        var pending = await db.EmailDeliveryRecords.AsNoTracking().SingleAsync();
        Assert.Equal(EmailDeliveryStatus.Pending, pending.Status);
        Assert.Null(pending.NextRetryAt);

        clock.Current = clock.Current.AddMinutes(4);
        Assert.Equal(1, await worker.ProcessDueRetriesAsync());
        Assert.Equal(0, await worker.ProcessDueRetriesAsync());
        Assert.Equal(EmailDeliveryStatus.Sent, (await db.EmailDeliveryRecords.AsNoTracking().SingleAsync()).Status);
        smtp.Verify(s => s.SendAsync(buyer.Email, email.Subject, email.HtmlBody, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SendTrackedEmailAsync_PersistsBothSentAndFailedWithEntityLink_AndRetryWorkerSkipsPendingHold()
    {
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var sender = new Mock<ISmtpMailSender>();
        sender.Setup(s => s.SendAsync("sent@test.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        sender.Setup(s => s.SendAsync("fail@test.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SmtpException("Temporary reject"));

        var setup = BuildServices(sender.Object, clock);
        using var _ = setup.provider;
        var scopeFactory = setup.provider.GetRequiredService<IServiceScopeFactory>();
        var emailService = new SmtpEmailService(
            Options.Create(new SmtpSettings { Host = "smtp.test.local", Port = 587, SenderEmail = "noreply@ticketshield.vn" }),
            NullLogger<SmtpEmailService>.Instance,
            scopeFactory,
            clock,
            sender.Object);

        var escrowA = Guid.NewGuid();
        var escrowB = Guid.NewGuid();

        await emailService.SendTrackedEmailAsync("sent@test.com", "Ticket A", "<p>A</p>", "BuyerTicketIssued", escrowA, CancellationToken.None);
        await emailService.SendTrackedEmailAsync("fail@test.com", "Ticket B", "<p>B</p>", "BuyerTicketIssued", escrowB, CancellationToken.None);

        // Also seed a Pending row with null NextRetryAt (as coordinated during manual staff resend).
        setup.db.EmailDeliveryRecords.Add(new EmailDeliveryRecord
        {
            Id = Guid.NewGuid(),
            RecipientEmail = "held@test.com",
            UpdatedAt = now,
            Subject = "Staff Resending",
            HtmlBody = "<p>hold</p>",
            Category = "BuyerTicketIssued",
            RelatedEntityId = escrowA,
            Status = EmailDeliveryStatus.Pending,
            AttemptCount = 1,
            MaxAttempts = 5,
            NextRetryAt = null
        });
        await setup.db.SaveChangesAsync();

        var records = await setup.db.EmailDeliveryRecords.AsNoTracking().ToListAsync();
        var sent = Assert.Single(records, r => r.RecipientEmail == "sent@test.com");
        Assert.Equal(EmailDeliveryStatus.Sent, sent.Status);
        Assert.Equal("BuyerTicketIssued", sent.Category);
        Assert.Equal(escrowA, sent.RelatedEntityId);
        Assert.Equal(now, sent.SentAt);
        Assert.Null(sent.NextRetryAt);
        Assert.Null(sent.LastError);

        var failed = Assert.Single(records, r => r.RecipientEmail == "fail@test.com");
        Assert.Equal(EmailDeliveryStatus.Failed, failed.Status);
        Assert.Equal("BuyerTicketIssued", failed.Category);
        Assert.Equal(escrowB, failed.RelatedEntityId);
        Assert.Null(failed.SentAt);
        Assert.Equal(now.AddSeconds(30), failed.NextRetryAt);
        Assert.Contains("Temporary reject", failed.LastError);

        // Advance clock past 30s: worker retries only the Failed row and does not touch the Pending row.
        clock.Current = now.AddSeconds(35);
        var worker = new EmailRetryWorker(
            setup.provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<EmailRetryWorker>.Instance,
            clock);

        var processed = await worker.ProcessDueRetriesAsync(CancellationToken.None);
        Assert.Equal(1, processed);
        sender.Verify(s => s.SendAsync("held@test.com", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
