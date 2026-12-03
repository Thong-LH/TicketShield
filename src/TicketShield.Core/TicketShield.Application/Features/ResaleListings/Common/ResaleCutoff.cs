using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Admin.EscrowBuffer.Models;

namespace TicketShield.Application.Features.ResaleListings.Common;

/// <summary>
/// BR-L04: the market for an event closes this long before it starts. Read from the admin Escrow Buffer
/// setting (CutoffSeconds, default 7200 = 2 hours) instead of a hard-coded 2 hours (D3).
/// </summary>
public static class ResaleCutoff
{
    public static readonly TimeSpan Default = TimeSpan.FromSeconds(EscrowBufferConfig.DefaultCutoffSeconds);

    public static async Task<TimeSpan> GetAsync(IEscrowBufferSettings? settings, CancellationToken cancellationToken = default)
    {
        if (settings == null)
        {
            return Default;
        }

        var config = await settings.GetAsync(cancellationToken);
        return config.CutoffSeconds > 0 ? TimeSpan.FromSeconds(config.CutoffSeconds) : Default;
    }

    /// <summary>"2 hours", "1 hour", "90 minutes".</summary>
    public static string Describe(TimeSpan cutoff)
        => cutoff.TotalMinutes % 60 == 0
            ? $"{cutoff.TotalHours:0} hour{(cutoff.TotalHours == 1 ? string.Empty : "s")}"
            : $"{cutoff.TotalMinutes:0} minutes";

    public static bool IsPast(DateTimeOffset? eventStartAt, TimeSpan cutoff, DateTimeOffset now)
        => eventStartAt.HasValue && eventStartAt.Value - cutoff <= now;
}
