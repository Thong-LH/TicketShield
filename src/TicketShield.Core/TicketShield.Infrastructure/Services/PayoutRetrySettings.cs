using Microsoft.Extensions.Configuration;

namespace TicketShield.Infrastructure.Services;

/// <summary>
/// BR-E06 timing. Payouts:RetryIntervalMinutes (default 60): how long after a failed payout it is asked for
/// again. Payouts:RetryCheckSeconds (default 60): how often the worker looks for due retries.
/// Payouts:RetryWorkerEnabled (default true): tests that drive retries by hand turn the worker off.
/// </summary>
public static class PayoutRetrySettings
{
    public static TimeSpan RetryInterval(IConfiguration configuration)
        => TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue<double?>("Payouts:RetryIntervalMinutes") ?? 60));

    public static TimeSpan CheckInterval(IConfiguration configuration)
        => TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue<double?>("Payouts:RetryCheckSeconds") ?? 60));

    public static bool WorkerEnabled(IConfiguration configuration)
        => configuration.GetValue<bool?>("Payouts:RetryWorkerEnabled") ?? true;
}

/// <summary>The retry interval from configuration, for the admin pages (when the next try happens).</summary>
public sealed class ConfiguredPayoutRetrySchedule : TicketShield.Application.Common.Interfaces.IPayoutRetrySchedule
{
    public ConfiguredPayoutRetrySchedule(IConfiguration configuration)
    {
        RetryInterval = PayoutRetrySettings.RetryInterval(configuration);
    }

    public TimeSpan RetryInterval { get; }
}
