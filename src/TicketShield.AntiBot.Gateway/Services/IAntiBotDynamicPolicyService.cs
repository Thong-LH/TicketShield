namespace TicketShield.AntiBot.Gateway.Services;

/// <summary>
/// Cung cấp chính sách ngưỡng động cho Gateway Anti-Bot (Bước 4).
/// Đọc từ Redis ts:antibot:policy:config kèm kẹp biên cứng [5s, 30s] và fallback an toàn 15s.
/// </summary>
public interface IAntiBotDynamicPolicyService
{
    Task<int> GetMaxClockSkewSecondsAsync(CancellationToken ct = default);
}
