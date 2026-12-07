using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace MockOrganizer.API.AntiBotScoring;

/// <summary>
/// Quản lý chính sách ngưỡng động cho phân hệ Anti-Bot (US-8.4, SCRUM-260).
/// Thread-safe Singleton hỗ trợ cập nhật cấu hình tức thì không cần restart tiến trình.
/// </summary>
public class AntiBotPolicyManager : IAntiBotPolicyManager
{
    private readonly ConcurrentDictionary<string, AntiBotPolicyConfig> _policies = new();
    private readonly AntiBotPolicyConfig _defaultPolicy;
    private readonly ILogger<AntiBotPolicyManager> _logger;
    private readonly StackExchange.Redis.IConnectionMultiplexer? _redis;

    public const string PolicyRedisKey = "ts:antibot:policy:config";

    public AntiBotPolicyManager(
        IOptions<AntiBotScoringOptions>? options,
        ILogger<AntiBotPolicyManager> logger,
        StackExchange.Redis.IConnectionMultiplexer? redis = null)
    {
        _logger = logger;
        _redis = redis;

        float defaultAllow = options?.Value.AllowThreshold ?? 0.35f;
        float defaultBlock = options?.Value.BlockThreshold ?? 0.75f;

        _defaultPolicy = new AntiBotPolicyConfig
        {
            AllowThreshold = defaultAllow,
            BlockThreshold = defaultBlock,
            ChallengeMode = "recaptcha",
            MaxClockSkewSeconds = 15,
            LastUpdatedAtUtc = DateTime.UtcNow,
            UpdatedBy = "InitialConfig"
        };

        _policies[string.Empty] = _defaultPolicy;

        // Nạp lại chính sách toàn cục từ Redis nếu đã lưu trước đó (tránh lệch giữa Portal và Gateway sau khi restart)
        if (_redis != null && _redis.IsConnected)
        {
            try
            {
                var raw = _redis.GetDatabase().StringGet(PolicyRedisKey);
                if (raw.HasValue && !raw.IsNullOrEmpty)
                {
                    var saved = System.Text.Json.JsonSerializer.Deserialize<AntiBotPolicyConfig>(
                        (string)raw!,
                        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                    if (saved != null &&
                        saved.AllowThreshold >= 0.01f && saved.AllowThreshold <= 0.95f &&
                        saved.BlockThreshold >= 0.05f && saved.BlockThreshold <= 0.99f &&
                        saved.AllowThreshold < saved.BlockThreshold)
                    {
                        var hydrated = new AntiBotPolicyConfig
                        {
                            AllowThreshold = (float)Math.Round(saved.AllowThreshold, 4),
                            BlockThreshold = (float)Math.Round(saved.BlockThreshold, 4),
                            ChallengeMode = saved.ChallengeMode?.Trim().ToLowerInvariant() switch
                            {
                                "turnstile" => "turnstile",
                                "sequential" => "sequential",
                                _ => "recaptcha"
                            },
                            MaxClockSkewSeconds = Math.Clamp(saved.MaxClockSkewSeconds, 5, 30),
                            LastUpdatedAtUtc = saved.LastUpdatedAtUtc == default ? DateTime.UtcNow : saved.LastUpdatedAtUtc,
                            UpdatedBy = string.IsNullOrWhiteSpace(saved.UpdatedBy) ? "RedisSync" : saved.UpdatedBy
                        };
                        _policies[string.Empty] = hydrated;
                        _logger.LogInformation(
                            "Loaded AntiBot Policy from Redis: Allow={Allow}, Block={Block}, Mode={Mode}, ClockSkew={Skew}s",
                            hydrated.AllowThreshold, hydrated.BlockThreshold, hydrated.ChallengeMode, hydrated.MaxClockSkewSeconds);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to load persisted AntiBot policy from Redis {Key}; using defaults.", PolicyRedisKey);
            }
        }
    }

    public AntiBotPolicyConfig GetPolicy(string? eventId = null)
    {
        if (!string.IsNullOrWhiteSpace(eventId) && _policies.TryGetValue(eventId, out var eventPolicy))
        {
            return eventPolicy;
        }

        return _policies.TryGetValue(string.Empty, out var globalPolicy) ? globalPolicy : _defaultPolicy;
    }

    public bool TryUpdatePolicy(
        float allowThreshold,
        float blockThreshold,
        out string? errorMessage,
        string? eventId = null,
        string? updatedBy = null,
        string? challengeMode = null,
        int? maxClockSkewSeconds = null)
    {
        // 1. Kiểm tra miền giá trị hợp lệ
        if (allowThreshold < 0.01f || allowThreshold > 0.95f)
        {
            errorMessage = "Ngưỡng Cho phép (Allow) phải nằm trong khoảng từ 0.01 đến 0.95.";
            return false;
        }

        if (blockThreshold < 0.05f || blockThreshold > 0.99f)
        {
            errorMessage = "Ngưỡng Chặn (Block) phải nằm trong khoảng từ 0.05 đến 0.99.";
            return false;
        }

        if (allowThreshold >= blockThreshold)
        {
            errorMessage = $"Ngưỡng Cho phép ({allowThreshold:F2}) phải nhỏ hơn Ngưỡng Chặn ({blockThreshold:F2}).";
            return false;
        }

                int effectiveSkew = maxClockSkewSeconds ?? GetPolicy(eventId).MaxClockSkewSeconds;
        if (effectiveSkew < 5 || effectiveSkew > 30)
        {
            errorMessage = "Dung sai lệch đồng hồ (Clock Skew) phải nằm trong khoảng từ 5 đến 30 giây.";
            return false;
        }

        string normalizedMode = challengeMode?.Trim().ToLowerInvariant() switch
        {
            "turnstile" => "turnstile",
            "sequential" => "sequential",
            _ => "recaptcha"
        };

        // 2. Cập nhật chính sách
        string key = string.IsNullOrWhiteSpace(eventId) ? string.Empty : eventId.Trim();
        var newPolicy = new AntiBotPolicyConfig
        {
            AllowThreshold = (float)Math.Round(allowThreshold, 4),
            BlockThreshold = (float)Math.Round(blockThreshold, 4),
            ChallengeMode = normalizedMode,
            MaxClockSkewSeconds = effectiveSkew,
            LastUpdatedAtUtc = DateTime.UtcNow,
            UpdatedBy = string.IsNullOrWhiteSpace(updatedBy) ? "Admin" : updatedBy.Trim()
        };

        _policies[key] = newPolicy;

        _logger.LogWarning(
            "AntiBot Policy Updated [{Scope}]: AllowThreshold={Allow}, BlockThreshold={Block}, ChallengeMode={Mode}, MaxClockSkew={Skew}s by {User} at {TimeUtc}",
            string.IsNullOrEmpty(key) ? "Global" : $"Event: {key}",
            newPolicy.AllowThreshold, newPolicy.BlockThreshold, newPolicy.ChallengeMode, newPolicy.MaxClockSkewSeconds, newPolicy.UpdatedBy, newPolicy.LastUpdatedAtUtc);

        // Đồng bộ chính sách toàn cục vào Redis ts:antibot:policy:config cho Gateway (Bước 4)
        if (string.IsNullOrEmpty(key) && _redis != null && _redis.IsConnected)
        {
            try
            {
                var db = _redis.GetDatabase();
                var json = System.Text.Json.JsonSerializer.Serialize(newPolicy);
                _ = db.StringSetAsync(PolicyRedisKey, json, TimeSpan.FromDays(7));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to publish updated policy to Redis {Key}", PolicyRedisKey);
            }
        }

        errorMessage = null;
        return true;
    }

    public void ResetToDefault(string? eventId = null)
    {
        string key = string.IsNullOrWhiteSpace(eventId) ? string.Empty : eventId.Trim();
        if (string.IsNullOrEmpty(key))
        {
            _policies[string.Empty] = _defaultPolicy;
        }
        else
        {
            _policies.TryRemove(key, out _);
        }

        if (string.IsNullOrEmpty(key) && _redis != null && _redis.IsConnected)
        {
            try
            {
                var db = _redis.GetDatabase();
                _ = db.KeyDeleteAsync(PolicyRedisKey);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete Redis policy key {Key}", PolicyRedisKey);
            }
        }

        _logger.LogInformation("AntiBot Policy reset to default [{Scope}]",
            string.IsNullOrEmpty(key) ? "Global" : $"Event: {key}");
    }
}
