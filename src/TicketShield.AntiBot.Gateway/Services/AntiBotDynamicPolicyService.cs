using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TicketShield.AntiBot.Gateway.Models;

namespace TicketShield.AntiBot.Gateway.Services;

/// <summary>
/// Triển khai đọc chính sách động đầy đủ (AllowThreshold, BlockThreshold, ChallengeMode, MaxClockSkewSeconds)
/// từ Redis ts:antibot:policy:config cho Gateway.
/// Kẹp biên cứng ClockSkew [5s, 30s], kiểm tra miền giá trị ngưỡng, bộ đệm RAM cục bộ 5s và fail-safe fallback.
/// </summary>
public class AntiBotDynamicPolicyService : IAntiBotDynamicPolicyService
{
    public const string PolicyRedisKey = "ts:antibot:policy:config";
    public const int MinClockSkewSeconds = 5;
    public const int MaxClockSkewSeconds = 30;
    public const int DefaultClockSkewSeconds = 15;
    public const string DefaultChallengeMode = "recaptcha";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _clock;
    private readonly ILogger<AntiBotDynamicPolicyService> _logger;
    private readonly AntiBotDynamicPolicy _defaultPolicy;

    private AntiBotDynamicPolicy _cachedPolicy;
    private long _cacheExpiresAtMs = 0;
    private readonly object _lock = new();

    public AntiBotDynamicPolicyService(
        IConnectionMultiplexer? redis = null,
        TimeProvider? clock = null,
        ILogger<AntiBotDynamicPolicyService>? logger = null,
        IOptions<AntiBotScoringOptions>? options = null)
    {
        _redis = redis;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AntiBotDynamicPolicyService>.Instance;

        var defaultAllow = options?.Value.AllowThreshold ?? 0.35f;
        var defaultBlock = options?.Value.BlockThreshold ?? 0.75f;
        _defaultPolicy = new AntiBotDynamicPolicy(
            AllowThreshold: defaultAllow,
            BlockThreshold: defaultBlock,
            ChallengeMode: DefaultChallengeMode,
            MaxClockSkewSeconds: DefaultClockSkewSeconds);
        _cachedPolicy = _defaultPolicy;
    }

    public async Task<AntiBotDynamicPolicy> GetPolicyAsync(CancellationToken ct = default)
    {
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_lock)
        {
            if (nowMs < _cacheExpiresAtMs)
            {
                return _cachedPolicy;
            }
        }

        if (_redis == null || !_redis.IsConnected)
        {
            return UpdateCache(_defaultPolicy, nowMs);
        }

        try
        {
            var db = _redis.GetDatabase();
            var val = await db.StringGetAsync(PolicyRedisKey);
            if (!val.HasValue || val.IsNullOrEmpty)
            {
                return UpdateCache(_defaultPolicy, nowMs);
            }

            var raw = (string)val!;
            float allow = _defaultPolicy.AllowThreshold;
            float block = _defaultPolicy.BlockThreshold;
            string challengeMode = _defaultPolicy.ChallengeMode;
            int skew = _defaultPolicy.MaxClockSkewSeconds;

            if (int.TryParse(raw, out var parsedInt))
            {
                skew = parsedInt;
            }
            else
            {
                using var doc = JsonDocument.Parse(raw);
                var root = doc.RootElement;

                if ((root.TryGetProperty("MaxClockSkewSeconds", out var pSkew) ||
                     root.TryGetProperty("maxClockSkewSeconds", out pSkew)) &&
                    pSkew.TryGetInt32(out var jsonInt))
                {
                    skew = jsonInt;
                }

                float? parsedAllow = null;
                if ((root.TryGetProperty("AllowThreshold", out var pAllow) ||
                     root.TryGetProperty("allowThreshold", out pAllow)) &&
                    pAllow.TryGetSingle(out var jsonAllow))
                {
                    parsedAllow = jsonAllow;
                }

                float? parsedBlock = null;
                if ((root.TryGetProperty("BlockThreshold", out var pBlock) ||
                     root.TryGetProperty("blockThreshold", out pBlock)) &&
                    pBlock.TryGetSingle(out var jsonBlock))
                {
                    parsedBlock = jsonBlock;
                }

                if (parsedAllow.HasValue && parsedBlock.HasValue &&
                    parsedAllow.Value >= 0.01f && parsedAllow.Value <= 0.95f &&
                    parsedBlock.Value >= 0.05f && parsedBlock.Value <= 0.99f &&
                    parsedAllow.Value < parsedBlock.Value)
                {
                    allow = parsedAllow.Value;
                    block = parsedBlock.Value;
                }

                if (root.TryGetProperty("ChallengeMode", out var pMode) ||
                    root.TryGetProperty("challengeMode", out pMode))
                {
                    var modeStr = pMode.GetString()?.Trim().ToLowerInvariant();
                    challengeMode = modeStr switch
                    {
                        "turnstile" => "turnstile",
                        "sequential" => "sequential",
                        "recaptcha" => "recaptcha",
                        _ => DefaultChallengeMode
                    };
                }
            }

            // Kẹp biên cứng [5, 30] giây cho Clock Skew
            var clampedSkew = Math.Clamp(skew, MinClockSkewSeconds, MaxClockSkewSeconds);
            var resolved = new AntiBotDynamicPolicy(
                AllowThreshold: (float)Math.Round(allow, 4),
                BlockThreshold: (float)Math.Round(block, 4),
                ChallengeMode: challengeMode,
                MaxClockSkewSeconds: clampedSkew);

            return UpdateCache(resolved, nowMs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AntiBot Gateway: Failed to read dynamic policy from Redis. Falling back to defaults.");
            return UpdateCache(_defaultPolicy, nowMs);
        }
    }

    public async Task<int> GetMaxClockSkewSecondsAsync(CancellationToken ct = default)
    {
        var policy = await GetPolicyAsync(ct);
        return policy.MaxClockSkewSeconds;
    }

    private AntiBotDynamicPolicy UpdateCache(AntiBotDynamicPolicy value, long nowMs)
    {
        lock (_lock)
        {
            _cachedPolicy = value;
            _cacheExpiresAtMs = nowMs + (long)CacheTtl.TotalMilliseconds;
            return _cachedPolicy;
        }
    }
}
