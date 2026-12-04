namespace TicketShield.AntiBot.Gateway.Services;

/// <summary>
/// Chính sách Anti-Bot động được đồng bộ từ Organizer Portal qua Redis (ts:antibot:policy:config).
/// </summary>
public sealed record AntiBotDynamicPolicy(
    float AllowThreshold,
    float BlockThreshold,
    string ChallengeMode,
    int MaxClockSkewSeconds);

/// <summary>
/// Cung cấp chính sách ngưỡng động cho Gateway Anti-Bot.
/// Đọc từ Redis ts:antibot:policy:config kèm validation, cache RAM 5s và fallback an toàn.
/// </summary>
public interface IAntiBotDynamicPolicyService
{
    Task<AntiBotDynamicPolicy> GetPolicyAsync(CancellationToken ct = default);
    Task<int> GetMaxClockSkewSecondsAsync(CancellationToken ct = default);
}
