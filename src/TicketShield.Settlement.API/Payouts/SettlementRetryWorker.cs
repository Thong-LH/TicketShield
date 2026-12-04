using TicketShield.Settlement.API.Data;

namespace TicketShield.Settlement.API.Payouts;

/// <summary>
/// Retries bank timeouts and re-sends reports Core has not received. B7: an error in one cycle (Core down,
/// database blip) is logged and the loop goes on; a crash here would stop every payout until a restart.
/// </summary>
public class SettlementRetryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeSpan _interval;
    private readonly ILogger<SettlementRetryWorker>? _logger;

    public SettlementRetryWorker(IServiceScopeFactory scopeFactory, TimeSpan? interval = null, ILogger<SettlementRetryWorker>? logger = null)
    {
        _scopeFactory = scopeFactory;
        _interval = interval ?? TimeSpan.FromSeconds(15);
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(_interval);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    /// <summary>One cycle. Never throws except on shutdown.</summary>
    public async Task RunOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var payouts = scope.ServiceProvider.GetRequiredService<SettlementPayoutService>();
            await payouts.RetryDueAsync(DateTimeOffset.UtcNow, stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger?.LogError(ex, "Settlement retry cycle failed; trying again next cycle.");
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var payouts = scope.ServiceProvider.GetRequiredService<SettlementPayoutService>();
            await payouts.RedeliverReportsAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            _logger?.LogError(ex, "Settlement report redelivery failed; trying again next cycle.");
        }
    }
}
