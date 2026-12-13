using TicketShield.Domain.Entities;

namespace TicketShield.Application.Common.Interfaces;

public interface ISupportAutoClosePolicy
{
    TimeSpan InactivityWindow { get; }
    DateTimeOffset RolloutActivatedAtUtc { get; }
    DateTimeOffset? ComputeAutoCloseAt(SupportRequest request);
    bool IsDueForAutoClose(SupportRequest request, DateTimeOffset now);
    string BuildClosedReason();
    string FormatWindowLabel();
}
