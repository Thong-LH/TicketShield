using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Infrastructure.Services;

namespace TicketShield.Infrastructure.Workers;

/// <summary>
/// BR-E06 / BR-G07: a failed payout is asked for again about once an hour (Payouts:RetryIntervalMinutes),
/// forever, until the bank accepts it. A bank account change retries at once (UserBankAccountLinkedConsumer).
/// </summary>
public class PayoutRetryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PayoutRetryWorker> _logger;
    private readonly TimeSpan _checkInterval;

    public PayoutRetryWorker(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<PayoutRetryWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _checkInterval = PayoutRetrySettings.CheckInterval(configuration);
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
                    await RetryDueAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "Payout retry cycle failed.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    public async Task<int> RetryDueAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var lockKey = BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("ts:worker:" + nameof(PayoutRetryWorker))), 0);
        await using var workerLock = await db.TryAcquireWorkerLockAsync(lockKey, ct);
        if (workerLock == null)
        {
            return 0;
        }

        return await scope.ServiceProvider.GetRequiredService<IPayoutRetryService>()
            .RetryFailedPayoutsAsync(sellerId: null, dueOnly: true, ct);
    }
}
