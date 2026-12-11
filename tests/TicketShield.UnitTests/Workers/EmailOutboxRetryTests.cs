using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TicketShield.Application.Common.Configurations;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Admin.Attention;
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
}
