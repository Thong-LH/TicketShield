using Microsoft.Extensions.Configuration;

namespace TicketShield.Infrastructure.Services;

/// <summary>
/// BR-E08 timing. TransferReview:RecheckIntervalSeconds (default 60): how often the organizer is asked again
/// about an order in TransferNeedsReview, and how often a pending revoke is retried.
/// TransferReview:DecisionMinutes (default 30): after this long without a clear answer the buyer is refunded
/// in full and the organizer is asked to revoke. TransferReview:WorkerEnabled (default true): tests that
/// drive the review by hand turn the worker off.
/// </summary>
public static class TransferReviewSettings
{
    public static TimeSpan RecheckInterval(IConfiguration configuration)
        => TimeSpan.FromSeconds(Math.Max(5, configuration.GetValue<double?>("TransferReview:RecheckIntervalSeconds") ?? 60));

    public static TimeSpan DecisionWindow(IConfiguration configuration)
        => TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue<double?>("TransferReview:DecisionMinutes") ?? 30));

    public static bool WorkerEnabled(IConfiguration configuration)
        => configuration.GetValue<bool?>("TransferReview:WorkerEnabled") ?? true;
}
