using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using StackExchange.Redis;

namespace TicketShield.AntiBot.Verification;

public sealed class ChallengeVerificationService(
    IHttpClientFactory clients,
    IConfiguration config,
    IHostEnvironment environment,
    IMemoryCache cache,
    IConnectionMultiplexer? redis = null)
{
    private readonly object _lock = new();

    public async Task<string?> VerifyAsync(string token, string? provider, CancellationToken ct)
    {
        var turnstile = provider == "turnstile";
        if (!turnstile && provider is not (null or "recaptcha" or "sequential"))
            return "ChallengeTokenInvalid";

        // Chỉ cho phép simulated_ token trong môi trường Development
        if (token.StartsWith("simulated_", StringComparison.OrdinalIgnoreCase))
        {
            if (!environment.IsDevelopment())
            {
                return "ChallengeTokenInvalid";
            }
        }

        var secret = config[turnstile ? "AntiBotScoring:TurnstileSecretKey" : "AntiBotScoring:RecaptchaSecretKey"];
        if (secret is null && environment.IsDevelopment())
            secret = turnstile ? "1x0000000000000000000000000000000AA" : "6LeIxAcTAAAAAGG-vFI1TnRWxMZNFuojJ4WifJWe";
        if (string.IsNullOrWhiteSpace(secret)) return "ChallengeVerificationUnavailable";

        var rawKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var redisKey = $"ts:challenge:{rawKey}";

        // 1. Claim nguyên tử trước (SET NX EX 10min) để chống race-condition 2 request đồng thời
        var claimResult = await TryClaimUpfrontAsync(redisKey, rawKey);
        if (claimResult == ClaimStatus.Replayed)
            return "ChallengeTokenReplayed";
        if (claimResult == ClaimStatus.StoreUnavailable)
            return "ChallengeVerificationUnavailable";

        // Simulated token trong dev vượt qua sau khi claim thành công
        if (token.StartsWith("simulated_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var endpoint = turnstile ? "https://challenges.cloudflare.com/turnstile/v0/siteverify"
                                 : "https://www.google.com/recaptcha/api/siteverify";
        try
        {
            using var client = clients.CreateClient("captcha");
            using var form = new FormUrlEncodedContent(new Dictionary<string, string> {
                ["secret"] = secret, ["response"] = token
            });
            using var response = await client.PostAsync(endpoint, form, ct);
            if (!response.IsSuccessStatusCode)
            {
                // Lỗi mạng từ bên thứ 3 -> Rollback claim để người dùng không bị đốt oan token hợp lệ
                await RollbackClaimAsync(redisKey, rawKey);
                return "ChallengeVerificationUnavailable";
            }

            var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (!result.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.True)
            {
                // Token không hợp lệ -> Giữ nguyên key để không bị brute-force/replay
                return "ChallengeTokenInvalid";
            }

            // Xác thực thành công: Token đã được tiêu thụ hoàn toàn
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Lỗi mạng hoặc hạ tầng -> Rollback claim để người dùng có thể gửi lại token hợp lệ
            await RollbackClaimAsync(redisKey, rawKey);
            return "ChallengeVerificationUnavailable";
        }
    }

    private enum ClaimStatus { Success, Replayed, StoreUnavailable }

    private async Task<ClaimStatus> TryClaimUpfrontAsync(string redisKey, string rawKey)
    {
        if (redis != null)
        {
            if (!redis.IsConnected)
            {
                return ClaimStatus.StoreUnavailable;
            }

            try
            {
                var db = redis.GetDatabase();
                bool wasSet = await db.StringSetAsync(redisKey, "1", TimeSpan.FromMinutes(10), When.NotExists);
                return wasSet ? ClaimStatus.Success : ClaimStatus.Replayed;
            }
            catch
            {
                return ClaimStatus.StoreUnavailable;
            }
        }

        // In-memory fallback khi redis không cấu hình (local dev/test)
        lock (_lock)
        {
            if (cache.TryGetValue(rawKey, out _)) return ClaimStatus.Replayed;
            cache.Set(rawKey, true, TimeSpan.FromMinutes(10));
            return ClaimStatus.Success;
        }
    }

    private async Task RollbackClaimAsync(string redisKey, string rawKey)
    {
        if (redis != null && redis.IsConnected)
        {
            try
            {
                var db = redis.GetDatabase();
                await db.KeyDeleteAsync(redisKey);
                return;
            }
            catch { }
        }

        lock (_lock)
        {
            cache.Remove(rawKey);
        }
    }
}
