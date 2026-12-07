namespace TicketShield.AntiBot.Verification;

/// <summary>
/// Giao diện theo dõi bộ đếm vi phạm thống nhất trên Redis (Unified Risk-Weighted Violation Counter).
/// </summary>
public interface IAntiBotViolationTracker
{
    Task<ViolationStatus> GetViolationStatusAsync(
        string? sessionToken,
        string? deviceFingerprint,
        string? clientIp,
        CancellationToken ct = default);

    Task<ViolationStatus> RecordViolationAsync(
        string? sessionToken,
        string? deviceFingerprint,
        string? clientIp,
        int points,
        CancellationToken ct = default);

    Task ResetViolationAsync(
        string? sessionToken,
        string? deviceFingerprint,
        string? clientIp,
        CancellationToken ct = default);
}
