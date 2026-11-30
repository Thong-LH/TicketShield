using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MockOrganizer.API.Controllers;
using StackExchange.Redis;

namespace MockOrganizer.API.Services;

/// <summary>
/// Chặn Replay Attack tại MockOrganizer (US-13.2.3, SCRUM-247):
/// Kiểm tra chữ ký SessionToken, khớp TierId, độ lệch giờ ClientTimestamp,
/// và tiêu thụ Nonce nguyên tử qua Redis chung (All-or-Nothing).
/// </summary>
public sealed class ReplayGuardService : IReplayGuardService
{
    private const int MemorySweepThreshold = 10_000;
    private const int MaxNonceLength = 64;
    private static readonly TimeSpan NonceTtl = TimeSpan.FromMinutes(10);

    private const string MultiClaimLuaScript = @"
for i = 1, #KEYS do
    local val = redis.call('GET', KEYS[i])
    if val then
        return 1
    end
end
for i = 1, #KEYS do
    redis.call('SET', KEYS[i], 'consumed', 'EX', ARGV[1])
end
return 0
";

    private readonly ISessionTokenService _sessionTokens;
    private readonly MockOrganizer.API.AntiBotScoring.IAntiBotPolicyManager? _policyManager;
    private readonly IConnectionMultiplexer? _redis;
    private readonly TimeProvider _clock;
    private readonly ILogger<ReplayGuardService>? _logger;
    private readonly string _prefix;
    private readonly bool _allowInMemoryFallback;
    private readonly object _memLock = new();

    // In-Memory Fallback Store: nonce key -> thời điểm hết hạn (epoch ms)
    private readonly ConcurrentDictionary<string, long> _memoryNonces = new();

    public ReplayGuardService(
        ISessionTokenService sessionTokens,
        IConnectionMultiplexer? redis = null,
        IConfiguration? config = null,
        TimeProvider? clock = null,
        ILogger<ReplayGuardService>? logger = null,
        MockOrganizer.API.AntiBotScoring.IAntiBotPolicyManager? policyManager = null)
    {
        _sessionTokens = sessionTokens;
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
        _policyManager = policyManager;
        _redis = redis;
        _prefix = config?.GetValue<string>("Redis:InstanceName") ?? "ts:";
        _allowInMemoryFallback = config == null || config.GetValue<bool>("AntiBot:AllowInMemoryFallback");
    }

    public async Task<ReplayGuardResult> ValidateAsync(CheckoutRequest request, CancellationToken ct = default)
    {
        // 1. Token hợp lệ phải được cấp cho đúng hạng vé đang checkout.
        // Token thiếu hoặc sai chữ ký giữ nguyên luật Spec 08 (time_to_checkout = -1, vẫn chấm điểm).
        var (isTokenValid, _, tokenTierId) = _sessionTokens.ValidateSessionToken(request.SessionToken);
        if (isTokenValid && tokenTierId != request.TierId)
        {
            return ReplayGuardResult.Reject(
                ReplayRejectionCodes.TierMismatch,
                "Session token was issued for a different ticket tier.");
        }

        // 2. Client cũ hoặc bot gọi thẳng API không gửi nonce -> để mô hình chấm điểm như trước.
        var nonce = request.Telemetry?.Nonce;
        if (nonce is null)
            return ReplayGuardResult.Allowed;

        // 3. Nonce rỗng hoặc quá dài không thể là nonce hợp lệ của Client SDK.
        if (string.IsNullOrWhiteSpace(nonce) || nonce.Length > MaxNonceLength)
            return ReplayGuardResult.Reject(ReplayRejectionCodes.Replay, "Invalid request nonce.");

        // 4. Giờ gửi lệch giờ server quá MaxClockSkewSeconds theo cả hai chiều.
        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var clientTimestamp = request.Telemetry?.ClientTimestamp;
        if (clientTimestamp is null)
            return ReplayGuardResult.Reject(ReplayRejectionCodes.ClockSkew, "Missing client timestamp.");

        var maxSkewSeconds = _policyManager?.GetPolicy().MaxClockSkewSeconds ?? 15;
        var maxClockSkewMs = (long)TimeSpan.FromSeconds(maxSkewSeconds).TotalMilliseconds;

        var skewMs = nowMs - clientTimestamp.Value;
        if (skewMs > maxClockSkewMs || skewMs < -maxClockSkewMs)
            return ReplayGuardResult.Reject(ReplayRejectionCodes.ClockSkew, "Client timestamp is outside the allowed window.");

        // 5. Tiêu thụ nonce nguyên tử
        return await ClaimNoncesAsync(new[] { nonce }, ct);
    }

    public async Task<ReplayGuardResult> ClaimNoncesAsync(IEnumerable<string> nonces, CancellationToken ct = default)
    {
        var nonceList = nonces.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
        if (nonceList.Count == 0)
            return ReplayGuardResult.Allowed;

        var nowMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();

        // 1. Xác thực qua Redis chung (nếu Redis được cấu hình)
        if (_redis != null)
        {
            if (!IsRedisReady())
            {
                if (!_allowInMemoryFallback)
                {
                    _logger?.LogError("ReplayGuard: Redis is disconnected and AllowInMemoryFallback is false. Failing closed.");
                    return ReplayGuardResult.Reject(ReplayRejectionCodes.ServiceUnavailable, "Verification store is temporarily disconnected.");
                }

                _logger?.LogWarning("ReplayGuard: Redis disconnected. Using in-memory fallback.");
            }
            else
            {
                try
                {
                    var db = _redis.GetDatabase();
                    bool wasSet;

                    if (nonceList.Count == 1)
                    {
                        var key = (RedisKey)BuildKey(nonceList[0]);
                        wasSet = await db.StringSetAsync(key, (RedisValue)"1", NonceTtl, When.NotExists, CommandFlags.None);
                    }
                    else
                    {
                        var keys = nonceList.Select(n => (RedisKey)BuildKey(n)).ToArray();
                        var ttlSec = (int)NonceTtl.TotalSeconds;

                        var result = (int)await db.ScriptEvaluateAsync(
                            MultiClaimLuaScript,
                            keys,
                            new RedisValue[] { ttlSec });

                        wasSet = result == 0;
                    }

                    return wasSet
                        ? ReplayGuardResult.Allowed
                        : ReplayGuardResult.Reject(ReplayRejectionCodes.Replay, "One or more ticket nonces have already been consumed.");
                }
                catch (Exception ex)
                {
                    if (!_allowInMemoryFallback)
                    {
                        _logger?.LogError(ex, "ReplayGuard: Redis error claiming nonces. Returning ServiceUnavailable.");
                        return ReplayGuardResult.Reject(ReplayRejectionCodes.ServiceUnavailable, "Verification store error.");
                    }

                    _logger?.LogWarning(ex, "Failed to claim nonce in Redis. Using in-memory fallback.");
                }
            }
        }

        // 2. In-Memory Fallback khi Redis hoàn toàn không cấu hình hoặc trong dev/test có cờ
        if (!_allowInMemoryFallback)
        {
            _logger?.LogError("ReplayGuard: Redis connection is missing and AllowInMemoryFallback is false. Failing closed.");
            return ReplayGuardResult.Reject(ReplayRejectionCodes.ServiceUnavailable, "Verification store is not configured.");
        }

        lock (_memLock)
        {
            if (_memoryNonces.Count > MemorySweepThreshold)
                SweepExpiredNonces(nowMs);

            var expireAtMs = nowMs + (long)NonceTtl.TotalMilliseconds;

            // Kiểm tra All-or-Nothing
            foreach (var n in nonceList)
            {
                var k = BuildKey(n);
                if (_memoryNonces.TryGetValue(k, out var exp) && exp > nowMs)
                {
                    return ReplayGuardResult.Reject(ReplayRejectionCodes.Replay, "One or more ticket nonces have already been consumed.");
                }
            }

            // Ghi nhận tất cả
            foreach (var n in nonceList)
            {
                var k = BuildKey(n);
                _memoryNonces[k] = expireAtMs;
            }

            return ReplayGuardResult.Allowed;
        }
    }

    private string BuildKey(string nonce) => $"{_prefix}nonce:{nonce}";

    private bool IsRedisReady() => _redis != null && _redis.IsConnected;

    private void SweepExpiredNonces(long nowMs)
    {
        foreach (var (key, expireAtMs) in _memoryNonces)
        {
            if (expireAtMs <= nowMs)
                _memoryNonces.TryRemove(new KeyValuePair<string, long>(key, expireAtMs));
        }
    }
}
