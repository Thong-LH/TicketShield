using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Infrastructure.Services;

namespace TicketShield.Infrastructure.Workers;

/// <summary>
/// BR-E08 / BR-G07: asks the organizer again about every order in TransferNeedsReview about once a minute
/// (TransferReview:RecheckIntervalSeconds) and decides it, at the latest TransferReview:DecisionMinutes (30)
/// after it entered review. Also retries revokes the organizer has not confirmed yet.
/// </summary>
public class TransferReviewWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TransferReviewWorker> _logger;
    private readonly TimeSpan _interval;

    public TransferReviewWorker(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<TransferReviewWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _interval = TransferReviewSettings.RecheckInterval(configuration);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_interval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ReviewDueAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Transfer review cycle failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    public async Task<int> ReviewDueAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var lockKey = BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("ts:worker:" + nameof(TransferReviewWorker))), 0);
        await using var workerLock = await db.TryAcquireWorkerLockAsync(lockKey, ct);
        if (workerLock == null)
        {
            return 0;
        }

        return await scope.ServiceProvider.GetRequiredService<ITransferReviewService>().ReviewDueAsync(ct);
    }
}
