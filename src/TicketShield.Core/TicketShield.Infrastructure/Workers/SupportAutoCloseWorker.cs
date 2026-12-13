using TicketShield.Domain.Entities;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Support;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

/// <summary>
/// Automatically closes SupportRequests that remain inactive past the configured inactivity window
/// (default 72 hours) calculated by the shared ISupportAutoClosePolicy (respecting the fixed UTC rollout anchor).
/// Config: Support:AutoCloseWorkerEnabled (default true), Support:AutoCloseCheckSeconds (default 600),
/// Support:AutoCloseAfterHours (default 72), Support:AutoCloseRolloutUtc (fixed UTC ISO-8601 anchor).
/// </summary>
public sealed class SupportAutoCloseWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SupportAutoCloseWorker> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _interval;
    private readonly ISupportAutoClosePolicy _policy;

    public SupportAutoCloseWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<SupportAutoCloseWorker> logger,
        IConfiguration? configuration = null,
        TimeProvider? clock = null,
        ISupportAutoClosePolicy? policy = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _interval = TimeSpan.FromSeconds(Math.Max(5,
            configuration?.GetValue<double?>("Support:AutoCloseCheckSeconds") ?? 600));
        _policy = policy ?? new SupportAutoClosePolicy(configuration);
    }

    public static bool Enabled(IConfiguration configuration)
        => configuration.GetValue<bool?>("Support:AutoCloseWorkerEnabled") ?? true;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_interval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Support auto-close cycle failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    /// <summary>Runs one sweep cycle. Returns the number of support requests auto-closed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        var now = _clock.GetUtcNow();
        // No ticket (legacy or new) can expire before RolloutActivatedAtUtc + InactivityWindow.
        if (now < _policy.RolloutActivatedAtUtc.Add(_policy.InactivityWindow))
        {
            return 0;
        }

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var lockKey = BitConverter.ToInt64(
            SHA256.HashData(Encoding.UTF8.GetBytes("ts:worker:" + nameof(SupportAutoCloseWorker))), 0);

        await using var workerLock = await db.TryAcquireWorkerLockAsync(lockKey, ct);
        if (workerLock is null)
        {
            return 0;
        }

        var cutoff = now - _policy.InactivityWindow;
        var candidates = await db.SupportRequests.AsNoTracking()
            .Where(r => r.Status != SupportRequestStatus.Closed && r.UpdatedAt <= cutoff)
            .OrderBy(r => r.UpdatedAt).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.Version })
            .Take(50)
            .ToListAsync(ct);

        var closedCount = 0;
        foreach (var candidate in candidates)
        {
            try
            {
                using var itemScope = _scopeFactory.CreateScope();
                var itemDb = itemScope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
                SupportRequest? entity;
                await using (var requestLock = await itemDb.TryAcquireResourceLockAsync(SupportRequestMutation.Resource(candidate.Id), ct))
                {
                    if (requestLock is null)
                    {
                        continue;
                    }

                    entity = await itemDb.SupportRequests
                        .FirstOrDefaultAsync(r => r.Id == candidate.Id, ct);

                    if (entity is null
                        || entity.Version != candidate.Version
                        || !_policy.IsDueForAutoClose(entity, now))
                    {
                        continue;
                    }

                    var audit = entity.AutoClose(now, _policy.BuildClosedReason());
                    itemDb.SupportRequestMessages.Add(audit);
                    await itemDb.SaveChangesAsync(ct);
                }

                closedCount++;

                var notifier = itemScope.ServiceProvider.GetService<ISupportRealtimeNotifier>();
                if (notifier is not null)
                {
                    await notifier.NotifyRequestUpdatedAsync(entity.Id, entity.UserId, notifyCustomer: true, ct);
                }

                _logger.LogInformation("Support request {Code} auto-closed after {Window} of inactivity.",
                    entity.Code, _policy.FormatWindowLabel());
            }
            catch (DbUpdateConcurrencyException ex)
            {
                _logger.LogInformation(ex, "Skipped auto-close for support request {RequestId} due to concurrent update.", candidate.Id);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to auto-close support request {RequestId}.", candidate.Id);
            }
        }

        return closedCount;
    }
}
