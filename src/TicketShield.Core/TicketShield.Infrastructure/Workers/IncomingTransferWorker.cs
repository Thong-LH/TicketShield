using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.IncomingTransfers;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

/// <summary>
/// BR-E07 / BR-G07 for money that is not an order's: an unmatched transfer nobody matched within 72 hours is
/// returned to the sender by its bank reference (simulated by SimulatedRefundWorker). Also asks SePay again
/// about transfers whose check failed (D15). IncomingTransfers:WorkerEnabled (default true),
/// IncomingTransfers:CheckSeconds (default 60).
/// </summary>
public class IncomingTransferWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<IncomingTransferWorker> _logger;
    private readonly TimeSpan _interval;

    public IncomingTransferWorker(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<IncomingTransferWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _interval = TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue<double?>("IncomingTransfers:CheckSeconds") ?? 60));
    }

    public static bool Enabled(IConfiguration configuration)
        => configuration.GetValue<bool?>("IncomingTransfers:WorkerEnabled") ?? true;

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
                    _logger.LogError(ex, "Incoming transfer cycle failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var lockKey = BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("ts:worker:" + nameof(IncomingTransferWorker))), 0);
        await using var workerLock = await db.TryAcquireWorkerLockAsync(lockKey, ct);
        if (workerLock == null)
        {
            return 0;
        }

        var returned = await ReturnUnmatchedAsync(db, ct);
        var rechecked = await RetryVerificationAsync(db, scope.ServiceProvider.GetRequiredService<ISender>(), _logger, ct);
        return returned + rechecked;
    }

    /// <summary>
    /// D15: transfers SePay could not confirm yet are applied again once their wait is over. The replay goes
    /// through the normal webhook path (same ledger row), so the bank's time still decides whether it was late.
    /// </summary>
    public static async Task<int> RetryVerificationAsync(ITicketShieldDbContext db, ISender sender, ILogger? logger = null, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await db.IncomingTransfers.AsNoTracking()
            .Where(t => t.MatchStatus == IncomingTransferStatus.PendingVerification &&
                        (t.NextVerificationAt == null || t.NextVerificationAt <= now))
            .OrderBy(t => t.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
        var done = 0;
        foreach (var transfer in due)
        {
            try
            {
                var payload = JsonSerializer.Deserialize<SePayWebhookRequest>(transfer.RawPayload) ?? new SePayWebhookRequest();
                payload.TransferType = "in";
                payload.TransferAmount = transfer.Amount;
                payload.ReferenceCode = transfer.BankReference;
                await sender.Send(new ProcessSePayWebhookCommand(payload)
                {
                    IncomingTransferId = transfer.Id,
                    MatchedBy = transfer.MatchedBy,
                    IsSimulated = transfer.IsSimulated
                }, ct);
                done++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogError(ex, "Re-checking incoming transfer {TransferId} failed.", transfer.Id);
            }
        }

        return done;
    }

    /// <summary>Unmatched for 72 hours: queue the return of the whole amount to the sender.</summary>
    public static async Task<int> ReturnUnmatchedAsync(ITicketShieldDbContext db, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now - IncomingTransferRules.UnmatchedReturnAfter;
        var due = await db.IncomingTransfers
            .Where(t => t.MatchStatus == IncomingTransferStatus.Unmatched &&
                        t.RefundStatus == IncomingRefundStatus.None &&
                        t.CreatedAt <= cutoff)
            .ToListAsync(ct);
        foreach (var transfer in due)
        {
            transfer.RefundAmount = transfer.Amount;
            transfer.RefundStatus = IncomingRefundStatus.Queued;
            transfer.RefundQueuedAt = now;
            transfer.Resolution = $"Nobody matched it to an order within {IncomingTransferRules.UnmatchedReturnAfter.TotalHours:0} hours: returned to the sender by bank reference {transfer.BankReference}.";
            transfer.UpdatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        return due.Count;
    }
}
