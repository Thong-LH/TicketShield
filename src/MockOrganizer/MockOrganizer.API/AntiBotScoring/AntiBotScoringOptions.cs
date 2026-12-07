namespace MockOrganizer.API.AntiBotScoring;

/// <summary>
/// Cấu hình cho Anti-Bot Scoring Service.
/// </summary>
public class AntiBotScoringOptions
{
    public const string SectionName = "AntiBotScoring";

    /// <summary>
    /// Ngưỡng xác suất cho phép giao dịch vượt qua mà không cần thử thách (mặc định &lt; 0.35).
    /// </summary>
    public float AllowThreshold { get; set; } = 0.35f;

    /// <summary>
    /// Ngưỡng xác suất chặn giao dịch bot ngay lập tức (mặc định &gt;= 0.75).
    /// </summary>
    public float BlockThreshold { get; set; } = 0.75f;

    /// <summary>
    /// Bắt buộc mọi request checkout phải đi qua AntiBot Gateway (header X-AntiBot-Verified: True).
    /// </summary>
    public bool RequireGatewayVerification { get; set; } = true;
}
