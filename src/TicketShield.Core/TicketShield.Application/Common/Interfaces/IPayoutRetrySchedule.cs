namespace TicketShield.Application.Common.Interfaces;

/// <summary>
/// How long a failed payout waits before it is asked for again (BR-E06, Payouts:RetryIntervalMinutes).
/// The admin pages read it to show when the next try happens.
/// </summary>
public interface IPayoutRetrySchedule
{
    TimeSpan RetryInterval { get; }
}

/// <summary>The default when no configuration is wired (tests): once an hour.</summary>
public sealed class DefaultPayoutRetrySchedule : IPayoutRetrySchedule
{
    public TimeSpan RetryInterval => TimeSpan.FromHours(1);
}
