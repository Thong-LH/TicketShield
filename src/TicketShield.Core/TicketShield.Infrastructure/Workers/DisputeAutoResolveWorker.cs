using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Disputes;
using TicketShield.Application.Features.Disputes.Commands.ResolveDispute;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

/// <summary>
/// BR-D06 (amended): warns admins once about disputes open for 48 hours, and decides disputes open for
/// 72 hours from the gate-log recommendation through the normal ResolveDispute path (recorded as the
/// system's decision). A decision that cannot be applied (for example the buyer has no bank account)
/// is retried every cycle; admins are told the first time. Disputes:AutoResolveWorkerEnabled (default true),
/// Disputes:AutoResolveCheckSeconds (default 600).
/// </summary>
public class DisputeAutoResolveWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DisputeAutoResolveWorker> _logger;
    private readonly TimeSpan _interval;

    public DisputeAutoResolveWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<DisputeAutoResolveWorker> logger,
        IConfiguration? configuration = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _interval = TimeSpan.FromSeconds(Math.Max(5,
            configuration?.GetValue<double?>("Disputes:AutoResolveCheckSeconds") ?? 600));
    }

    public static bool Enabled(IConfiguration configuration)
        => configuration.GetValue<bool?>("Disputes:AutoResolveWorkerEnabled") ?? true;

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
                    _logger.LogError(ex, "Dispute auto-resolution cycle failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    /// <summary>One cycle. Returns the number of disputes the system decided.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var lockKey = BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("ts:worker:" + nameof(DisputeAutoResolveWorker))), 0);
        await using var workerLock = await db.TryAcquireWorkerLockAsync(lockKey, ct);
        if (workerLock == null)
        {
            return 0;
        }

        var alerts = scope.ServiceProvider.GetService<IAdminAlertService>();
        await EscalateAsync(db, alerts, ct);

        var decideBefore = DateTimeOffset.UtcNow - DisputeAutoResolution.DecideAfter;
        var due = await db.Disputes.AsNoTracking()
            .Where(d => d.Status == DisputeStatus.Open && d.CreatedAt <= decideBefore)
            .OrderBy(d => d.CreatedAt)
            .Select(d => new { d.Id, d.DisputeCode, d.Recommendation, d.AutoResolveFailedAt })
            .Take(50)
            .ToListAsync(ct);

        var decided = 0;
        foreach (var dispute in due)
        {
            var decision = DisputeAutoResolution.Decide(dispute.Recommendation);
            string? error = null;
            try
            {
                // A fresh scope per dispute: a failed decision must not leave half-made changes behind.
                using var decisionScope = _scopeFactory.CreateScope();
                var handler = new ResolveDisputeCommandHandler(
                    decisionScope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>(),
                    currentUser: null,
                    organizerGateway: decisionScope.ServiceProvider.GetService<IOrganizerGateway>());
                var result = await handler.ResolveAsSystemAsync(
                    dispute.Id, decision, DisputeAutoResolution.Reason(dispute.Recommendation), ct);
                if (result.Success)
                {
                    decided++;
                    _logger.LogInformation("Dispute {DisputeCode} decided automatically after 72 hours: {Decision}.",
                        dispute.DisputeCode, decision);
                    continue;
                }

                error = result.Message;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                error = ex.Message;
                _logger.LogWarning(ex, "Automatic decision of dispute {DisputeCode} failed.", dispute.DisputeCode);
            }

            await RecordFailureAsync(dispute.Id, dispute.DisputeCode, decision, error, dispute.AutoResolveFailedAt == null, ct);
        }

        return decided;
    }

    /// <summary>48 hours without a decision: one email to admins listing the disputes, marked so it is sent once.</summary>
    private static async Task EscalateAsync(ITicketShieldDbContext db, IAdminAlertService? alerts, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var escalateBefore = now - DisputeAutoResolution.EscalateAfter;
        var waiting = await db.Disputes
            .Where(d => d.Status == DisputeStatus.Open && d.EscalatedAt == null && d.CreatedAt <= escalateBefore)
            .OrderBy(d => d.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
        if (waiting.Count == 0)
        {
            return;
        }

        foreach (var dispute in waiting)
        {
            dispute.EscalatedAt = now;
        }
        await db.SaveChangesAsync(ct);

        if (alerts != null)
        {
            var rows = string.Join("", waiting.Select(d =>
                $"<li>{WebUtility.HtmlEncode(d.DisputeCode)} - opened {d.CreatedAt:yyyy-MM-dd HH:mm} UTC, decided automatically from {d.CreatedAt.Add(DisputeAutoResolution.DecideAfter):yyyy-MM-dd HH:mm} UTC</li>"));
            await alerts.NotifyAdminsAsync(
                $"[TicketShield] {waiting.Count} dispute(s) waiting more than 48 hours",
                "<p>These disputes have no decision after 48 hours. If nobody decides them within 72 hours, " +
                "the system decides from the gate log (entered the event: seller paid; otherwise: buyer refunded).</p>" +
                $"<ul>{rows}</ul>",
                ct);
        }
    }

    private async Task RecordFailureAsync(Guid disputeId, string disputeCode, DisputeDecision decision, string? error, bool firstFailure, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var dispute = await db.Disputes.FirstOrDefaultAsync(d => d.Id == disputeId, ct);
        if (dispute == null || dispute.Status != DisputeStatus.Open)
        {
            return;
        }

        var message = string.IsNullOrWhiteSpace(error) ? "Unknown error." : error.Trim();
        dispute.AutoResolveFailedAt = DateTimeOffset.UtcNow;
        dispute.AutoResolveError = message.Length > 500 ? message[..500] : message;
        await db.SaveChangesAsync(ct);

        if (firstFailure)
        {
            var alerts = scope.ServiceProvider.GetService<IAdminAlertService>();
            if (alerts != null)
            {
                await alerts.NotifyAdminsAsync(
                    $"[TicketShield] Dispute {disputeCode} could not be decided automatically",
                    $"<p>The 72-hour automatic decision ({decision}) of dispute {WebUtility.HtmlEncode(disputeCode)} failed: " +
                    $"{WebUtility.HtmlEncode(message)}</p><p>The system tries again every cycle. Please decide it by hand.</p>",
                    ct);
            }
        }
    }
}
