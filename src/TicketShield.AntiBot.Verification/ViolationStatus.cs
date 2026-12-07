namespace TicketShield.AntiBot.Verification;

/// <summary>
/// Trạng thái vi phạm và thời gian phạt Cooldown của người dùng / bot (SCRUM-403).
/// </summary>
public record ViolationStatus
{
    public int Score { get; init; }
    public int CooldownSeconds { get; init; }
    public bool IsHardCutoff { get; init; }
    public long RetryAfterSeconds { get; init; }
}
