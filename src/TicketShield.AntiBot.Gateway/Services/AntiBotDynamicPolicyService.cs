using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace TicketShield.AntiBot.Gateway.Services;

/// <summary>
/// Triển khai đọc chính sách động từ Redis ts:antibot:policy:config cho Gateway (Bước 4).
/// Kẹp biên cứng [5s, 30s], bộ đệm RAM cục bộ 5s tránh nghẽn I/O, và fail-safe fallback 15s.
/// </summary>
public class AntiBotDynamicPolicyService : IAntiBotDynamicPolicyService
{
    public const string PolicyRedisKey = "ts:antibot:policy:config";
    public const int MinClockSkewSeconds = 5;
    public const int MaxClockSkewSeconds = 30;
    public const int DefaultClockSkewSeconds = 15;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _clock;
    private readonly ILogger<AntiBotDynamicPolicyService> _logger;

    private int _cachedSkew = DefaultClockSkewSeconds;
    private long _cacheExpiresAtMs = 0;
    private readonly object _lock = new();

    public AntiBotDynamicPolicyService(
        IConnectionMultiplexer? redis = null,
        TimeProvider? clock = null,
        ILogger<AntiBotDynamicPolicyService>? logger = null)
    {
        _redis = redis;
        _clock = clock ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AntiBotDynamicPolicyService>.Instance;
    }

    public async Task<int> GetMaxClockSkewSecondsAsync(CancellationToken ct = default)
    {
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_lock)
        {
            if (nowMs < _cacheExpiresAtMs)
            {
                return _cachedSkew;
            }
        }

        if (_redis == null || !_redis.IsConnected)
        {
            return UpdateCache(DefaultClockSkewSeconds, nowMs);
        }

        try
        {
            var db = _redis.GetDatabase();
            var val = await db.StringGetAsync(PolicyRedisKey);
            if (!val.HasValue || val.IsNullOrEmpty)
            {
                return UpdateCache(DefaultClockSkewSeconds, nowMs);
            }

            var raw = (string)val!;
            int skew = DefaultClockSkewSeconds;

            if (int.TryParse(raw, out var parsedInt))
            {
                skew = parsedInt;
            }
            else
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("MaxClockSkewSeconds", out var p) ||
                    doc.RootElement.TryGetProperty("maxClockSkewSeconds", out p))
                {
                    if (p.TryGetInt32(out var jsonInt))
                    {
                        skew = jsonInt;
                    }
                }
            }

            // Kẹp biên cứng [5, 30] giây
            var clamped = Math.Clamp(skew, MinClockSkewSeconds, MaxClockSkewSeconds);
            return UpdateCache(clamped, nowMs);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "AntiBot Gateway: Failed to read dynamic policy from Redis. Falling back to default {Default}s.", DefaultClockSkewSeconds);
            return UpdateCache(DefaultClockSkewSeconds, nowMs);
        }
    }

    private int UpdateCache(int value, long nowMs)
    {
        lock (_lock)
        {
            _cachedSkew = value;
            _cacheExpiresAtMs = nowMs + (long)CacheTtl.TotalMilliseconds;
            return _cachedSkew;
        }
    }
}
