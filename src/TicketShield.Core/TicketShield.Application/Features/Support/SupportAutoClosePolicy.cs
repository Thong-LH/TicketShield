using System.Globalization;
using Microsoft.Extensions.Configuration;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support;

public sealed class SupportAutoClosePolicy : ISupportAutoClosePolicy
{
    /// <summary>
    /// Fixed UTC rollout anchor shared across all Core pods and preserved across restarts.
    /// Legacy Resolved tickets prior to this anchor receive the full inactivity window starting from this anchor.
    /// </summary>
    public static readonly DateTimeOffset DefaultRolloutActivatedAtUtc = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

    public static SupportAutoClosePolicy Default { get; } =
        new(SupportRequest.AutoCloseAfterResolution, DefaultRolloutActivatedAtUtc);

    public TimeSpan InactivityWindow { get; }
    public DateTimeOffset RolloutActivatedAtUtc { get; }

    public SupportAutoClosePolicy(IConfiguration? configuration)
    {
        var configuredHours = configuration?.GetValue<double?>("Support:AutoCloseAfterHours");
        InactivityWindow = configuredHours.HasValue && configuredHours.Value >= 1
            ? TimeSpan.FromHours(configuredHours.Value)
            : SupportRequest.AutoCloseAfterResolution;

        var rawAnchor = configuration?["Support:AutoCloseRolloutUtc"];
        if (!string.IsNullOrWhiteSpace(rawAnchor) && DateTimeOffset.TryParse(
                rawAnchor.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsedAnchor))
        {
            RolloutActivatedAtUtc = parsedAnchor;
        }
        else
        {
            RolloutActivatedAtUtc = DefaultRolloutActivatedAtUtc;
        }
    }

    public SupportAutoClosePolicy(TimeSpan inactivityWindow, DateTimeOffset rolloutActivatedAtUtc)
    {
        InactivityWindow = inactivityWindow >= TimeSpan.FromHours(1)
            ? inactivityWindow
            : SupportRequest.AutoCloseAfterResolution;
        RolloutActivatedAtUtc = rolloutActivatedAtUtc.ToUniversalTime();
    }

    public DateTimeOffset? ComputeAutoCloseAt(SupportRequest request)
    {
        if (request.Status != SupportRequestStatus.Resolved || !request.ResolvedAt.HasValue)
        {
            return null;
        }

        var effectiveAnchor = request.ResolvedAt.Value > RolloutActivatedAtUtc
            ? request.ResolvedAt.Value
            : RolloutActivatedAtUtc;
        return effectiveAnchor.Add(InactivityWindow);
    }

    public bool IsDueForAutoClose(SupportRequest request, DateTimeOffset now)
    {
        var dueAt = ComputeAutoCloseAt(request);
        return dueAt.HasValue && dueAt.Value <= now;
    }

    public string BuildClosedReason()
        => $"Auto-closed after {FormatWindowLabel()} without customer response";

    public string FormatWindowLabel()
    {
        var hours = InactivityWindow.TotalHours;
        var rounded = Math.Round(hours);
        return Math.Abs(hours - rounded) < 0.001
            ? $"{(int)rounded} {((int)rounded == 1 ? "hour" : "hours")}"
            : $"{hours:0.#} hours";
    }
}
