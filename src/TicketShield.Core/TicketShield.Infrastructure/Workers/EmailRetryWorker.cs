using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

public class EmailRetryWorker : BackgroundService
{
    private const int BatchSize = 50;
    private static readonly TimeSpan PendingRecoveryDelay = TimeSpan.FromMinutes(5);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EmailRetryWorker> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _checkInterval;

    public EmailRetryWorker(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<EmailRetryWorker> logger,
        TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        var intervalSeconds = Math.Clamp(configuration.GetValue<int?>("EmailRetry:CheckIntervalSeconds") ?? 30, 5, 3600);
        _checkInterval = TimeSpan.FromSeconds(intervalSeconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_checkInterval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ProcessDueRetriesAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Email outbox retry cycle failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    public async Task<int> ProcessDueRetriesAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var mailSender = scope.ServiceProvider.GetService<ISmtpMailSender>();
        if (mailSender is null)
        {
            return 0;
        }

        var lockKey = BitConverter.ToInt64(SHA256.HashData(
            Encoding.UTF8.GetBytes("ts:worker:" + nameof(EmailRetryWorker))), 0);
        await using var workerLock = await db.TryAcquireWorkerLockAsync(lockKey, ct);
        if (workerLock is null)
        {
            return 0;
        }

        var now = _clock.GetUtcNow();
        var staleBefore = now - PendingRecoveryDelay;
        var dueRecords = db.EmailDeliveryRecords.Where(r =>
            ((r.Status == EmailDeliveryStatus.Failed || r.Status == EmailDeliveryStatus.Pending)
                && r.NextRetryAt <= now)
            || (r.Status == EmailDeliveryStatus.Pending && r.NextRetryAt == null && r.UpdatedAt <= staleBefore));
        var dueRecordIds = await dueRecords.AsNoTracking()
            .OrderBy(r => r.NextRetryAt ?? r.UpdatedAt)
            .Select(r => r.Id)
            .Take(BatchSize)
            .ToListAsync(ct);

        if (dueRecordIds.Count == 0)
        {
            return 0;
        }

        var processed = 0;
        foreach (var recordId in dueRecordIds)
        {
            await using var recordLock = await db.AcquireResourceLockAsync($"email-record:{recordId:D}", ct);
            // A live manual resend holds this same lock until its outcome is saved.
            var record = await dueRecords.FirstOrDefaultAsync(r => r.Id == recordId, ct);
            if (record is null)
            {
                continue;
            }

            try
            {
                await mailSender.SendAsync(record.RecipientEmail, record.Subject, record.HtmlBody, ct);
                record.Status = EmailDeliveryStatus.Sent;
                record.SentAt = now;
                record.NextRetryAt = null;
                record.LastError = null;
                record.UpdatedAt = now;
            }
            catch (Exception ex)
            {
                record.AttemptCount++;
                record.LastError = ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message;
                record.UpdatedAt = now;

                if (record.AttemptCount >= record.MaxAttempts)
                {
                    record.Status = EmailDeliveryStatus.Exhausted;
                    record.NextRetryAt = null;
                }
                else
                {
                    record.Status = EmailDeliveryStatus.Failed;
                    record.NextRetryAt = now.Add(BackoffForAttempt(record.AttemptCount));
                }
            }

            await db.SaveChangesAsync(ct);
            processed++;
        }

        return processed;
    }

    public static TimeSpan BackoffForAttempt(int attemptCount) => attemptCount switch
    {
        <= 1 => TimeSpan.FromSeconds(30),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(5),
        4 => TimeSpan.FromMinutes(15),
        _ => TimeSpan.FromMinutes(30)
    };
}
