using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TicketShield.Application.Common.Configurations;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

public class SmtpEmailService : IEmailService, ITrackedEmailService
{
    private readonly SmtpSettings _settings;
    private readonly ILogger<SmtpEmailService> _logger;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ISmtpMailSender _mailSender;

    public SmtpEmailService(
        IOptions<SmtpSettings> options,
        ILogger<SmtpEmailService> logger,
        IServiceScopeFactory? scopeFactory = null,
        TimeProvider? clock = null,
        ISmtpMailSender? mailSender = null)
    {
        _settings = options.Value;
        _logger = logger;
        _scopeFactory = scopeFactory;
        _clock = clock ?? TimeProvider.System;
        _mailSender = mailSender ?? new SmtpClientMailSender(options);
    }

    public async Task SendEmailAsync(string toEmail, string subject, string htmlBody, CancellationToken cancellationToken = default)
    {
        await TrySendEmailAsync(toEmail, subject, htmlBody, persistFailureToOutbox: true, cancellationToken);
    }

    public async Task SendTrackedEmailAsync(
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid? relatedEntityId,
        CancellationToken cancellationToken = default)
    {
        await TrySendTrackedEmailAsync(
            toEmail,
            subject,
            htmlBody,
            category,
            relatedEntityId,
            persistOutcomeToOutbox: true,
            cancellationToken);
    }

    public Task<EmailSendResult> TrySendEmailAsync(
        string toEmail,
        string subject,
        string htmlBody,
        bool persistFailureToOutbox = true,
        CancellationToken cancellationToken = default)
        => SendCoreAsync(
            toEmail,
            subject,
            htmlBody,
            category: "Transactional",
            relatedEntityId: null,
            persistSuccess: false,
            persistFailure: persistFailureToOutbox,
            cancellationToken);

    public Task<EmailSendResult> TrySendTrackedEmailAsync(
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid? relatedEntityId,
        bool persistOutcomeToOutbox = true,
        CancellationToken cancellationToken = default)
        => SendCoreAsync(
            toEmail,
            subject,
            htmlBody,
            category: string.IsNullOrWhiteSpace(category) ? "Transactional" : category.Trim(),
            relatedEntityId: relatedEntityId,
            persistSuccess: persistOutcomeToOutbox,
            persistFailure: persistOutcomeToOutbox,
            cancellationToken);

    private async Task<EmailSendResult> SendCoreAsync(
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid? relatedEntityId,
        bool persistSuccess,
        bool persistFailure,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_settings.Host))
        {
            _logger.LogInformation("================== [CORE SMTP FALLBACK] ==================");
            _logger.LogInformation("TO: {ToEmail}", toEmail);
            _logger.LogInformation("SUBJECT: {Subject}", subject);
            _logger.LogInformation("BODY:\n{HtmlBody}", htmlBody);
            _logger.LogInformation("==========================================================");
            if (persistSuccess)
            {
                await PersistDeliveryRecordAsync(
                    toEmail, subject, htmlBody, category, relatedEntityId,
                    succeeded: true, errorMessage: null, cancellationToken);
            }
            return new EmailSendResult(true);
        }

        try
        {
            await _mailSender.SendAsync(toEmail, subject, htmlBody, cancellationToken);
            _logger.LogInformation("[SMTP] Sent email to {Email} via {Host}:{Port}", toEmail, _settings.Host, _settings.Port);
            if (persistSuccess)
            {
                await PersistDeliveryRecordAsync(
                    toEmail, subject, htmlBody, category, relatedEntityId,
                    succeeded: true, errorMessage: null, cancellationToken);
            }
            return new EmailSendResult(true);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[SMTP] Failed to send email to {Email}.", toEmail);
            var message = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
            var truncated = message.Length > 2000 ? message[..2000] : message;
            if (persistFailure)
            {
                await PersistDeliveryRecordAsync(
                    toEmail, subject, htmlBody, category, relatedEntityId,
                    succeeded: false, errorMessage: truncated, cancellationToken);
            }

            return new EmailSendResult(false, truncated);
        }
    }

    private async Task PersistDeliveryRecordAsync(
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid? relatedEntityId,
        bool succeeded,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        if (_scopeFactory is null)
        {
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetService<ITicketShieldDbContext>();
            if (db is null)
            {
                return;
            }

            var now = _clock.GetUtcNow();
            db.EmailDeliveryRecords.Add(new EmailDeliveryRecord
            {
                RecipientEmail = toEmail.Length > 320 ? toEmail[..320] : toEmail,
                Subject = subject.Length > 500 ? subject[..500] : subject,
                HtmlBody = htmlBody,
                Category = category.Length > 100 ? category[..100] : category,
                RelatedEntityId = relatedEntityId,
                Status = succeeded ? EmailDeliveryStatus.Sent : EmailDeliveryStatus.Failed,
                AttemptCount = 1,
                MaxAttempts = 5,
                LastError = succeeded ? null : errorMessage,
                NextRetryAt = succeeded ? null : now.AddSeconds(30),
                SentAt = succeeded ? now : null,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception persistEx)
        {
            _logger.LogError(persistEx, "[SMTP] Failed to persist email delivery record for {Email}.", toEmail);
        }
    }
}
