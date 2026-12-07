using MockOrganizer.API.Controllers;

namespace MockOrganizer.API.Services;

/// <summary>
/// Mã lỗi trả về trong body HTTP 409 khi checkout bị chặn replay (SCRUM-247).
/// </summary>
public static class ReplayRejectionCodes
{
    public const string TierMismatch = "TIER_MISMATCH";
    public const string ClockSkew = "CLOCK_SKEW";
    public const string Replay = "REPLAY";
    public const string DuplicateNonce = "DUPLICATE_NONCE";
    public const string ServiceUnavailable = "SERVICE_UNAVAILABLE";
}

public sealed record ReplayGuardResult(bool IsAllowed, string? Code = null, string? Message = null)
{
    public static readonly ReplayGuardResult Allowed = new(true);

    public static ReplayGuardResult Reject(string code, string message) => new(false, code, message);
}

public interface IReplayGuardService
{
    /// <summary>
    /// Kiểm tra checkout trước Anti-Bot Guard: token khớp hạng vé, giờ gửi lệch tối đa MaxClockSkewSeconds,
    /// nonce chưa dùng trong 10 phút.
    /// </summary>
    Task<ReplayGuardResult> ValidateAsync(CheckoutRequest request, CancellationToken ct = default);

    /// <summary>
    /// Tiêu thụ nguyên tử tập hợp các nonce (All-or-Nothing). Trả về Allowed nếu tất cả đều mới,
    /// trả về Reject(Replay) nếu bất kỳ nonce nào đã bị dùng.
    /// </summary>
    Task<ReplayGuardResult> ClaimNoncesAsync(IEnumerable<string> nonces, CancellationToken ct = default);
}
