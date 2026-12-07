using TicketShield.AntiBot.Verification;
using System.Text.Json;
using System.Text.Json.Serialization;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Models.Network;
using TicketShield.AntiBot.Gateway.Services;
using TicketShield.AntiBot.Gateway.Services.Network;

namespace TicketShield.AntiBot.Gateway.Middleware;

/// <summary>
/// DTO tối giản để trích xuất tín hiệu telemetry từ request body của checkout.
/// </summary>
public class CheckoutTelemetryPayload
{
    [JsonPropertyName("sessionToken")]
    public string? SessionToken { get; set; }

    [JsonPropertyName("buyerEmail")]
    public string? BuyerEmail { get; set; }

    [JsonPropertyName("tierId")]
    public Guid? TierId { get; set; }

    [JsonPropertyName("deviceFingerprint")]
    public string? DeviceFingerprint { get; set; }

    [JsonPropertyName("telemetry")]
    public ClientTelemetryDto? Telemetry { get; set; }

    [JsonPropertyName("challengeToken")]
    public string? ChallengeToken { get; set; }

    [JsonPropertyName("challengeProvider")]
    public string? ChallengeProvider { get; set; }
}

public class ClientTelemetryDto
{
    [JsonPropertyName("actionIntervalStdDev")]
    public float? ActionIntervalStdDev { get; set; }

    [JsonPropertyName("isWebdriver")]
    public float? IsWebdriver { get; set; }

    [JsonPropertyName("virtualGpuDetected")]
    public float? VirtualGpuDetected { get; set; }

    [JsonPropertyName("prototypeTampered")]
    public float? PrototypeTampered { get; set; }

    [JsonPropertyName("canvasHash")]
    public string? CanvasHash { get; set; }

    [JsonPropertyName("canvasTampered")]
    public float? CanvasTampered { get; set; }

    [JsonPropertyName("webglRenderer")]
    public string? WebglRenderer { get; set; }

    [JsonPropertyName("deviceFingerprint")]
    public string? DeviceFingerprint { get; set; }

    [JsonPropertyName("nonce")]
    public string? Nonce { get; set; }

    [JsonPropertyName("client_timestamp")]
    public long? ClientTimestampSnake { get; set; }

    [JsonPropertyName("clientTimestamp")]
    public long? ClientTimestampCamel { get; set; }

    public long? ClientTimestamp => ClientTimestampSnake ?? ClientTimestampCamel;

    [JsonPropertyName("client_user_agent")]
    public string? ClientUserAgentSnake { get; set; }

    [JsonPropertyName("clientUserAgent")]
    public string? ClientUserAgentCamel { get; set; }

    public string? ClientUserAgent => ClientUserAgentSnake ?? ClientUserAgentCamel;
}

/// <summary>
/// YARP Gateway Interceptor Middleware:
/// Đứng ở vòng ngoài cùng (Perimeter) chặn đứng bot traffic TRƯỚC KHI chạm tới hạ tầng Ban tổ chức.
/// </summary>
public class AntiBotCheckoutGuardMiddleware(
    RequestDelegate next,
    ILogger<AntiBotCheckoutGuardMiddleware> logger,
    IHostEnvironment? environment = null)
{
    private static bool TryGetProp(JsonElement obj, string name1, string name2, out JsonElement prop)
    {
        if (obj.TryGetProperty(name1, out prop) || obj.TryGetProperty(name2, out prop))
            return prop.ValueKind != JsonValueKind.Null && prop.ValueKind != JsonValueKind.Undefined;
        prop = default;
        return false;
    }

    private static string? GetStringProp(JsonElement obj, string name1, string name2) =>
        TryGetProp(obj, name1, name2, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool TryGetGuidProp(JsonElement obj, string name1, string name2, out Guid value)
    {
        if (TryGetProp(obj, name1, name2, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            if (prop.TryGetGuid(out value)) return true;
            if (Guid.TryParse(prop.GetString(), out value)) return true;
        }
        value = Guid.Empty;
        return false;
    }

    private static bool TryGetInt64Prop(JsonElement obj, string name1, string name2, out long value)
    {
        if (TryGetProp(obj, name1, name2, out var prop) && prop.ValueKind == JsonValueKind.Number)
            return prop.TryGetInt64(out value);
        value = 0;
        return false;
    }

    private static bool TryGetFloatProp(JsonElement obj, string name1, string name2, out float value)
    {
        if (TryGetProp(obj, name1, name2, out var prop) && prop.ValueKind == JsonValueKind.Number)
            return prop.TryGetSingle(out value);
        value = 0f;
        return false;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static Task WriteCooldownAsync(HttpContext context, ViolationStatus status, int statusCode, string code)
    {
        context.Response.StatusCode = statusCode;
        context.Response.Headers.RetryAfter = status.RetryAfterSeconds.ToString();
        return context.Response.WriteAsJsonAsync(new
        {
            code,
            decision = "Block",
            message = "Please wait before trying checkout again.",
            retryAfterSeconds = status.RetryAfterSeconds,
            isHardCutoff = status.IsHardCutoff
        });
    }

    public async Task InvokeAsync(
        HttpContext context,
        IAntiBotGuardService guardService,
        INetworkConsistencyService networkService,
        ISessionTokenService tokenService,
        INonceValidationService nonceService,
        IUserAgentCrossValidator uaValidator,
        ChallengeVerificationService? challengeVerifier = null,
        IHttpClientFactory? httpClientFactory = null,
        IAntiBotDynamicPolicyService? policyService = null,
        TimeProvider? clock = null,
        Microsoft.Extensions.Options.IOptions<AntiBotScoringOptions>? scoringOptions = null,
        IAntiBotViolationTracker? violationTracker = null)
    {
        var path = context.Request.Path.Value?.TrimEnd('/');
        var cartCheckout = string.Equals(path, "/api/organizer/orders/checkout/cart", StringComparison.OrdinalIgnoreCase);
        var method = context.Request.Method;

        // Chỉ chặn luồng checkout mua vé sơ cấp
        if (HttpMethods.IsPost(method) &&
            (cartCheckout || string.Equals(path, "/api/organizer/orders/checkout", StringComparison.OrdinalIgnoreCase)))
        {
            // Xóa sạch toàn bộ header tiền tố X-AntiBot-* từ client trước khi xử lý
            var untrustedHeaders = context.Request.Headers.Keys
                .Where(k => k.StartsWith("X-AntiBot-", StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var header in untrustedHeaders)
            {
                context.Request.Headers.Remove(header);
            }
            // 1. Đánh giá tính nhất quán mạng toàn diện (NET-13.1: TLS, HTTP/2, Client Hints, Subnet /24)
            var networkSummary = await networkService.EvaluateAsync(context, context.RequestAborted);
            context.Items["NetworkConsistencySummary"] = networkSummary;
            context.Items["TlsProfile"] = networkSummary.Tls;
            context.Items["Http2Profile"] = networkSummary.Http2;
            context.Items["ClientHintsProfile"] = networkSummary.ClientHints;
            context.Items["SubnetRateMetrics"] = networkSummary.Subnet;

            if (networkSummary.HasInconsistency)
            {
                logger.LogWarning(
                    "AntiBot Gateway: Flagged Network Inconsistency! Score={Score}, Reason={Reason}",
                    networkSummary.OverallInconsistencyScore, networkSummary.PrimaryReason);

                context.Request.Headers["X-Network-Inconsistency-Score"] = "1";
                context.Request.Headers["X-Network-Inconsistency-Reason"] = networkSummary.PrimaryReason ?? "Network Inconsistency";
            }

            context.Request.EnableBuffering();

            // Nhận diện chế độ Data Collection phục vụ huấn luyện mô hình v2.0 (US-13.3, ML-13.3.1)
            var isDataCollectionMode = environment?.IsDevelopment() == true &&
                context.Connection.RemoteIpAddress is { } peer && System.Net.IPAddress.IsLoopback(peer) &&
                context.Request.Headers.TryGetValue("X-Data-Collection-Mode", out var dcmVal) &&
                (string.Equals(dcmVal, "true", StringComparison.OrdinalIgnoreCase) || dcmVal == "1");

            int collectionStatusCode = StatusCodes.Status200OK;
            string? collectionErrorCode = null;
            string? collectionErrorMessage = null;

            string? sessionToken = null;
            string? buyerEmail = null;
            Guid? payloadTierId = null;
            string? deviceFingerprint = null;
            float? actionInterval = null;
            float? isWebdriver = null;
            float? virtualGpuDetected = null;
            float? prototypeTampered = null;
            float? canvasTampered = null;
            string? canvasHash = null;
            string? webglRenderer = null;
            string? webglVendor = null;
            string? clientNonce = null;
            long? clientTimestamp = null;
            string? clientUserAgent = null;
            string? challengeToken = null;
            string? challengeProvider = null;

            try
            {
                using var reader = new StreamReader(
                    context.Request.Body,
                    leaveOpen: true);

                var bodyText = await reader.ReadToEndAsync();
                context.Request.Body.Position = 0; // Rewind ngay lập tức cho YARP forward

                if (!string.IsNullOrWhiteSpace(bodyText))
                {
                    using var doc = JsonDocument.Parse(bodyText);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("sessionToken", out var st) || root.TryGetProperty("SessionToken", out st))
                        sessionToken = st.GetString();

                    if (root.TryGetProperty("buyerEmail", out var be) || root.TryGetProperty("BuyerEmail", out be))
                        buyerEmail = be.GetString();

                    if (TryGetGuidProp(root, "tierId", "TierId", out var parsedTierId))
                        payloadTierId = parsedTierId;

                    deviceFingerprint = GetStringProp(root, "deviceFingerprint", "device_fingerprint");

                    if (root.TryGetProperty("telemetry", out var te) && te.ValueKind == JsonValueKind.Object)
                    {
                        clientNonce = GetStringProp(te, "nonce", "Nonce");

                        if (TryGetInt64Prop(te, "client_timestamp", "clientTimestamp", out var tsVal))
                            clientTimestamp = tsVal;

                        if (TryGetFloatProp(te, "is_webdriver", "isWebdriver", out var iwVal))
                            isWebdriver = iwVal;

                        if (TryGetFloatProp(te, "action_interval_std_dev", "actionIntervalStdDev", out var aiVal))
                            actionInterval = aiVal;

                        clientUserAgent = GetStringProp(te, "client_user_agent", "clientUserAgent");

                        if (TryGetFloatProp(te, "virtual_gpu_detected", "virtualGpuDetected", out var vgdVal))
                            virtualGpuDetected = vgdVal;

                        if (TryGetFloatProp(te, "prototype_tampered", "prototypeTampered", out var ptVal))
                            prototypeTampered = ptVal;

                        if (TryGetFloatProp(te, "canvas_tampered", "canvasTampered", out var catVal))
                            canvasTampered = catVal;

                        canvasHash = GetStringProp(te, "canvas_hash", "canvasHash");
                        webglRenderer = GetStringProp(te, "webgl_renderer", "webglRenderer");
                        webglVendor = GetStringProp(te, "webgl_vendor", "webglVendor");

                        if (string.IsNullOrWhiteSpace(deviceFingerprint))
                            deviceFingerprint = GetStringProp(te, "device_fingerprint", "deviceFingerprint");
                    }

                    if (string.IsNullOrWhiteSpace(clientUserAgent))
                        clientUserAgent = GetStringProp(root, "client_user_agent", "clientUserAgent");

                    challengeToken = GetStringProp(root, "challengeToken", "ChallengeToken");
                    challengeProvider = GetStringProp(root, "challengeProvider", "ChallengeProvider");
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to inspect checkout request body. Falling back to headers.");
                context.Request.Body.Position = 0;
            }

            // Fallback sang headers nếu body không có
            sessionToken ??= context.Request.Headers["X-Session-Token"].FirstOrDefault();
            deviceFingerprint ??= context.Request.Headers["X-Device-Fingerprint"].FirstOrDefault();
            clientNonce ??= context.Request.Headers["X-AntiBot-Nonce"].FirstOrDefault();
            clientUserAgent ??= context.Request.Headers["X-Client-User-Agent"].FirstOrDefault();
            challengeToken ??= context.Request.Headers["X-Challenge-Token"].FirstOrDefault();
            challengeProvider ??= context.Request.Headers["X-Challenge-Provider"].FirstOrDefault();

            if (!isDataCollectionMode && string.IsNullOrWhiteSpace(deviceFingerprint))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new { code = "CheckoutContextMissing", message = "Please try checkout again." });
                return;
            }

            var clientIp = context.Request.Headers["X-Forwarded-For"].FirstOrDefault()
                ?? context.Connection.RemoteIpAddress?.ToString();
            if (violationTracker != null)
            {
                var status = await violationTracker.GetViolationStatusAsync(sessionToken, deviceFingerprint, clientIp, context.RequestAborted);
                if (status.RetryAfterSeconds > 0)
                {
                    await WriteCooldownAsync(context, status, StatusCodes.Status429TooManyRequests, "CheckoutCooldown");
                    return;
                }
            }

            // 2. Xác thực SessionToken v2 & Chống Replay Nonce (US-13.2.3, SCRUM-376)
            if (!string.IsNullOrWhiteSpace(sessionToken))
            {
                var tokenResult = tokenService.ValidateSessionTokenV2(sessionToken);
                if (!tokenResult.IsValid)
                {
                    logger.LogWarning("AntiBot Gateway: REJECTED invalid session token. Reason={Reason}", tokenResult.FailureReason);
                    if (!isDataCollectionMode)
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        context.Response.ContentType = "application/json";
                        await context.Response.WriteAsJsonAsync(new
                        {
                            message = $"Invalid session token: {tokenResult.FailureReason}",
                            code = "InvalidSessionToken"
                        });
                        return;
                    }
                    collectionStatusCode = StatusCodes.Status403Forbidden;
                    collectionErrorCode ??= "InvalidSessionToken";
                    collectionErrorMessage ??= $"Invalid session token: {tokenResult.FailureReason}";
                }
                else
                {
                    // Kiểm tra khớp hạng vé nếu request có truyền tierId
                    var requestTierId = payloadTierId ?? Guid.Empty;
                    if (requestTierId != Guid.Empty && tokenResult.TierId != Guid.Empty && tokenResult.TierId != requestTierId)
                    {
                        logger.LogWarning("AntiBot Gateway: REJECTED Tier Mismatch. Token Tier={TokenTier}, Request Tier={ReqTier}",
                            tokenResult.TierId, requestTierId);
                        if (!isDataCollectionMode)
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            context.Response.ContentType = "application/json";
                            await context.Response.WriteAsJsonAsync(new
                            {
                                message = "Session token was issued for a different ticket tier.",
                                code = "TierMismatch"
                            });
                            return;
                        }
                        collectionStatusCode = StatusCodes.Status403Forbidden;
                        collectionErrorCode ??= "TierMismatch";
                        collectionErrorMessage ??= "Session token was issued for a different ticket tier.";
                    }

                    // Nếu là Token v2 (có nhúng One-Time Nonce):
                    if (tokenResult.TokenVersion >= 2 && !string.IsNullOrWhiteSpace(tokenResult.Nonce))
                    {
                        // a) Đối chiếu Telemetry Nonce vs Token Nonce
                        if (!string.Equals(clientNonce, tokenResult.Nonce, StringComparison.Ordinal))
                        {
                            logger.LogWarning("AntiBot Gateway: REJECTED Nonce Mismatch! Token Nonce={TokenNonce}, Telemetry Nonce={TelemetryNonce}",
                                tokenResult.Nonce, clientNonce);
                            if (!isDataCollectionMode)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsJsonAsync(new
                                {
                                    message = "Cryptographic Nonce mismatch between Session Token and Telemetry payload.",
                                    code = "NonceMismatch"
                                });
                                return;
                            }
                            collectionStatusCode = StatusCodes.Status403Forbidden;
                            collectionErrorCode ??= "NonceMismatch";
                            collectionErrorMessage ??= "Cryptographic Nonce mismatch between Session Token and Telemetry payload.";
                        }

                        // b) Kiểm tra Clock Skew (chính sách động ts:antibot:policy:config, kẹp biên [5, 30]s, fallback ±15s)
                        if (clientTimestamp.HasValue)
                        {
                            var timeProvider = clock ?? TimeProvider.System;
                            var nowMs = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                            var skewMs = Math.Abs(nowMs - clientTimestamp.Value);
                            var effectiveSkewSec = policyService != null
                                ? await policyService.GetMaxClockSkewSecondsAsync(context.RequestAborted)
                                : 15;
                            var maxSkewMs = effectiveSkewSec * 1000L;

                            if (skewMs > maxSkewMs)
                            {
                                logger.LogWarning("AntiBot Gateway: REJECTED Clock Skew anomaly. Skew={SkewMs}ms (Allowed: ±{MaxSkewMs}ms)", skewMs, maxSkewMs);
                                if (!isDataCollectionMode)
                                {
                                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                    context.Response.ContentType = "application/json";
                                    await context.Response.WriteAsJsonAsync(new
                                    {
                                        message = $"Client timestamp is outside the allowed window (±{effectiveSkewSec}s).",
                                        code = "ClockSkew"
                                    });
                                    return;
                                }
                                collectionStatusCode = StatusCodes.Status403Forbidden;
                                collectionErrorCode ??= "ClockSkew";
                                collectionErrorMessage ??= $"Client timestamp is outside the allowed window (±{effectiveSkewSec}s).";
                            }
                        }

                        // c) Tiêu thụ Nonce nguyên tử chống Replay (Atomic Check-and-Consume)
                        var consumption = await nonceService.ValidateAndConsumeNonceAsync(tokenResult.Nonce, tokenResult.TierId, context.RequestAborted);
                        if (consumption.IsReplay)
                        {
                            logger.LogWarning("AntiBot Gateway: REPLAY ATTACK BLOCKED! Nonce {Nonce} already consumed.", tokenResult.Nonce);
                            if (!isDataCollectionMode)
                            {
                                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsJsonAsync(new
                                {
                                    message = "This checkout request has already been submitted (Replay Attack Blocked).",
                                    code = "ReplayBlocked",
                                    decision = "Block"
                                });
                                return;
                            }
                            collectionStatusCode = StatusCodes.Status429TooManyRequests;
                            collectionErrorCode ??= "ReplayBlocked";
                            collectionErrorMessage ??= "This checkout request has already been submitted (Replay Attack Blocked).";
                        }
                        else if (consumption.IsUnavailable)
                        {
                            logger.LogWarning("AntiBot Gateway: Verification store unavailable for {Nonce}. Returning HTTP 503.", tokenResult.Nonce);
                            if (!isDataCollectionMode)
                            {
                                var jitter = Random.Shared.Next(2, 6);
                                context.Response.Headers.RetryAfter = jitter.ToString();
                                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsJsonAsync(new
                                {
                                    message = $"Verification store is temporarily unavailable. Please retry in {jitter} seconds.",
                                    code = "ServiceUnavailable"
                                });
                                return;
                            }
                            collectionStatusCode = StatusCodes.Status503ServiceUnavailable;
                            collectionErrorCode ??= "ServiceUnavailable";
                            collectionErrorMessage ??= "Verification store is temporarily unavailable.";
                        }
                        else if (consumption.IsExpired)
                        {
                            logger.LogWarning("AntiBot Gateway: REJECTED Nonce Expired for {Nonce}.", tokenResult.Nonce);
                            if (!isDataCollectionMode)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsJsonAsync(new
                                {
                                    message = "One-time session nonce has expired or does not exist.",
                                    code = "NonceExpired"
                                });
                                return;
                            }
                            collectionStatusCode = StatusCodes.Status403Forbidden;
                            collectionErrorCode ??= "NonceExpired";
                            collectionErrorMessage ??= "One-time session nonce has expired or does not exist.";
                        }
                        else if (!consumption.IsSuccess)
                        {
                            logger.LogWarning("AntiBot Gateway: REJECTED Nonce validation failed: {Msg}", consumption.Message);
                            if (!isDataCollectionMode)
                            {
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                context.Response.ContentType = "application/json";
                                await context.Response.WriteAsJsonAsync(new
                                {
                                    message = consumption.Message,
                                    code = "NonceInvalid"
                                });
                                return;
                            }
                            collectionStatusCode = StatusCodes.Status403Forbidden;
                            collectionErrorCode ??= "NonceInvalid";
                            collectionErrorMessage ??= consumption.Message;
                        }
                        else
                        {
                            // Nonce hợp lệ và đã tiêu thụ thành công -> Gắn header chuyển tiếp sang MockOrganizer
                            context.Request.Headers["X-AntiBot-Nonce-Verified"] = "True";
                            context.Request.Headers["X-AntiBot-Nonce"] = tokenResult.Nonce;
                        }
                    }
                }
            }

            // Fallback sang headers nếu body không có
            sessionToken ??= context.Request.Headers["X-Session-Token"].FirstOrDefault();
            deviceFingerprint ??= context.Request.Headers["X-Device-Fingerprint"].FirstOrDefault();

            // 3. Đối soát chéo User-Agent Client vs HTTP Header (US-13.2.4, SCRUM-377)
            var headerUserAgent = context.Request.Headers.UserAgent.ToString();
            var uaResult = uaValidator.Validate(clientUserAgent, headerUserAgent);

            if (uaResult.IsBlatantMismatch)
            {
                logger.LogWarning(
                    "AntiBot Gateway: BLATANT UA MISMATCH BLOCKED! Reason={Reason}, ClientPlat={CP}, HeaderPlat={HP}, ClientBrowser={CB}, HeaderBrowser={HB}",
                    uaResult.Reason, uaResult.ClientPlatform, uaResult.HeaderPlatform, uaResult.ClientBrowser, uaResult.HeaderBrowser);

                if (!isDataCollectionMode)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsJsonAsync(new
                    {
                        message = $"User-Agent Impersonation detected: {uaResult.Reason}",
                        code = "UserAgentMismatch",
                        decision = "Block"
                    });
                    return;
                }
                collectionStatusCode = StatusCodes.Status403Forbidden;
                collectionErrorCode ??= "UserAgentMismatch";
                collectionErrorMessage ??= $"User-Agent Impersonation detected: {uaResult.Reason}";
                isWebdriver = 1.0f;
            }
            else if (!uaResult.IsConsistent)
            {
                logger.LogInformation(
                    "AntiBot Gateway: Flagged UA Mismatch anomaly. Reason={Reason}",
                    uaResult.Reason);

                context.Request.Headers["X-AntiBot-UA-Mismatch"] = "True";
                context.Request.Headers["X-AntiBot-UA-Mismatch-Reason"] = uaResult.Reason ?? "UA Mismatch";

                // Cầu nối ONNX 6D: Khi phát hiện lệch pha UA nhẹ (Minor/Fuzzy mismatch),
                // ép isWebdriver = 1.0f để mô hình AI đánh tụt điểm uy tín hoặc đưa vào Challenge
                isWebdriver = 1.0f;
            }
            else
            {
                context.Request.Headers["X-AntiBot-UA-Consistent"] = "True";
                if (!string.IsNullOrEmpty(uaResult.Reason))
                {
                    context.Request.Headers["X-AntiBot-UA-Note"] = uaResult.Reason;
                }
            }


            // 4. Nếu request mang challengeToken (cho cả đơn lẻ và /orders/checkout/cart),
            // xác thực CAPTCHA ngay tại Gateway TRƯỚC bước chấm điểm ONNX để:
            //   - Không bị khóa 429 oan hoặc timeout 0.0000 Fail-Open sau khi đã giải đúng CAPTCHA
            //   - Không ghi đẻ thêm dòng log Allow 0.0000 phía sau dòng Challenge
            if (!isDataCollectionMode && !string.IsNullOrWhiteSpace(challengeToken))
            {
                var error = challengeVerifier == null
                    ? "ChallengeVerificationUnavailable"
                    : await challengeVerifier.VerifyAsync(challengeToken, challengeProvider, context.RequestAborted);
                if (error != null)
                {
                    var unavailable = error == "ChallengeVerificationUnavailable";
                    if (!unavailable && violationTracker != null)
                    {
                        var status = await violationTracker.RecordViolationAsync(sessionToken, deviceFingerprint, clientIp, 1, context.RequestAborted);
                        await WriteCooldownAsync(context, status, StatusCodes.Status403Forbidden, error);
                        return;
                    }
                    if (unavailable)
                    {
                        var jitter = Random.Shared.Next(2, 6);
                        context.Response.Headers.RetryAfter = jitter.ToString();
                    }

                    context.Response.StatusCode = unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        code = error,
                        message = unavailable
                            ? "Verification service unavailable. Please retry."
                            : "Verification failed or expired. Please retry checkout."
                    });
                    return;
                }

                context.Request.Headers["X-AntiBot-Challenge-Verified"] = "True";
                context.Request.Headers["X-AntiBot-Verified"] = "True";
                context.Request.Headers["X-AntiBot-Decision"] = "Allow";
                context.Request.Headers["X-AntiBot-Execution-Mode"] = (scoringOptions?.Value.ExecutionMode ?? AntiBotExecutionMode.Enforce).ToString();
                await next(context);
                return;
            }

            // Cầu nối tín hiệu 3 tầng (Browser, Protocol, Behavioral) sang CheckoutTelemetryContext (ML-13.3.4.1)
            float uaMatchFloat = uaResult.MatchLevel switch
            {
                UserAgentMatchLevel.ExactMatch => 0.0f,
                UserAgentMatchLevel.CanonicalMatch => 0.0f,
                UserAgentMatchLevel.NotApplicable => 0.0f,
                UserAgentMatchLevel.MinorMismatch => 0.5f,
                UserAgentMatchLevel.BlatantMismatch => 1.0f,
                _ => 0.0f
            };

            var telemetryContext = new CheckoutTelemetryContext
            {
                IsWebDriver = isWebdriver ?? -1.0f,
                VirtualGpuDetected = virtualGpuDetected ?? -1.0f,
                PrototypeTampered = prototypeTampered ?? -1.0f,
                CanvasTampered = canvasTampered ?? -1.0f,
                ActionIntervalStdDev = actionInterval ?? -1.0f,
                UaMatchLevel = uaMatchFloat,
                NetworkInconsistencyScore = (float)networkSummary.OverallInconsistencyScore,
                ClientIp = clientIp,
                BuyerEmail = buyerEmail,
                SessionToken = sessionToken,
                DeviceFingerprint = deviceFingerprint,
                ClientNonce = clientNonce,
                ClientTimestamp = clientTimestamp,
                ClientUserAgent = clientUserAgent,
                HeaderUserAgent = headerUserAgent,
                CanvasHash = canvasHash,
                WebglRenderer = webglRenderer,
                WebglVendor = webglVendor,
                Ja4Fingerprint = networkSummary.Tls?.Ja4?.RawJa4,
                Http2Fingerprint = networkSummary.Http2?.Settings?.RawSettings ?? networkSummary.Http2?.PseudoHeaderOrder
            };

            // Chấm điểm qua AntiBotGuardService với SLA 20ms, Shadow/Enforce mode & Fail-Open
            var guardResult = await guardService.EvaluateCheckoutGuardAsync(
                telemetryContext,
                context.RequestAborted);

            // Gắn các response header audit phục vụ đo lường Shadow Mode & FPR (Jira SCRUM-382)
            if (!context.Response.HasStarted)
            {
                context.Response.Headers["X-AntiBot-Execution-Mode"] = guardResult.ExecutionMode.ToString();
                if (!string.IsNullOrEmpty(guardResult.ShadowCohort))
                {
                    context.Response.Headers["X-AntiBot-Shadow-Cohort"] = guardResult.ShadowCohort;
                }
                if (guardResult.ShadowRiskScore.HasValue)
                {
                    context.Response.Headers["X-AntiBot-V2-Score"] = guardResult.ShadowRiskScore.Value.ToString("F4");
                }
                if (!string.IsNullOrEmpty(guardResult.ShadowDecision))
                {
                    context.Response.Headers["X-AntiBot-V2-Decision"] = guardResult.ShadowDecision;
                }
            }

            // =========================================================================
            // CHẾ ĐỘ THU THẬP DỮ LIỆU ĐỐI KHÁNG (US-13.3, ML-13.3.1 DataCollectionMode)
            // =========================================================================
            if (isDataCollectionMode)
            {
                var effectiveStatusCode = collectionStatusCode != StatusCodes.Status200OK
                    ? collectionStatusCode
                    : guardResult.Decision switch
                    {
                        AntiBotDecision.Block => StatusCodes.Status429TooManyRequests,
                        AntiBotDecision.Challenge => StatusCodes.Status403Forbidden,
                        _ => StatusCodes.Status200OK
                    };

                var debugVector = new AntiBotDebugVectorDto
                {
                    TimeToCheckout = guardResult.Vector?.TimeToCheckout ?? -1.0f,
                    ActionIntervalStdDev = guardResult.Vector?.ActionIntervalStdDev ?? -1.0f,
                    BurstRate10s = guardResult.Vector?.BurstRate10s ?? 1.0f,
                    ConcurrentHold = guardResult.Vector?.ConcurrentHold ?? 0.0f,
                    IsWebDriver = guardResult.Vector?.IsWebDriver ?? -1.0f,
                    DeviceAccountOverlap = guardResult.Vector?.DeviceAccountOverlap ?? -1.0f,
                    VirtualGpuDetected = virtualGpuDetected,
                    PrototypeTampered = prototypeTampered,
                    CanvasTampered = canvasTampered,
                    CanvasHash = canvasHash,
                    WebglRenderer = webglRenderer,
                    WebglVendor = webglVendor,
                    ClientUserAgent = clientUserAgent,
                    HeaderUserAgent = headerUserAgent,
                    DeviceFingerprint = deviceFingerprint,
                    Nonce = clientNonce,
                    ClientTimestamp = clientTimestamp,
                    Ja4Fingerprint = networkSummary.Tls?.Ja4?.RawJa4,
                    Http2Fingerprint = networkSummary.Http2?.Settings?.RawSettings ?? networkSummary.Http2?.PseudoHeaderOrder,
                    UaMatchLevel = uaResult.MatchLevel.ToString(),
                    UaMismatchReason = uaResult.Reason,
                    NetworkInconsistencyScore = networkSummary.OverallInconsistencyScore,
                    NetworkInconsistencyReason = networkSummary.PrimaryReason,
                    RiskScore = guardResult.RiskScore,
                    Decision = guardResult.Decision.ToString(),
                    StatusCode = effectiveStatusCode,
                    Reason = collectionErrorMessage ?? guardResult.Reason,
                    ExecutionDurationMs = guardResult.ExecutionDurationMs,
                    IsDataCollectionMode = true
                };

                var debugJson = JsonSerializer.Serialize(debugVector, JsonOptions);
                context.Response.Headers["X-AntiBot-Debug-Vector"] = debugJson;

                if (effectiveStatusCode != StatusCodes.Status200OK)
                {
                    context.Response.StatusCode = effectiveStatusCode;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsJsonAsync(new
                    {
                        message = collectionErrorMessage ?? (guardResult.Decision == AntiBotDecision.Block
                            ? "Suspicious automated activity detected. Checkout blocked by TicketShield Perimeter Defense."
                            : "Verification challenge required."),
                        decision = guardResult.Decision.ToString(),
                        riskScore = guardResult.RiskScore,
                        code = collectionErrorCode ?? (guardResult.Decision == AntiBotDecision.Block ? "PerimeterDefenseBlocked" : "ChallengeRequired"),
                        debugVector
                    });
                    return;
                }

                context.Request.Headers["X-AntiBot-Verified"] = "True";
                context.Request.Headers["X-AntiBot-Score"] = guardResult.RiskScore.ToString("F4");
                await next(context);
                return;
            }

            // 1. Block -> Trả về HTTP 429 Too Many Requests ngay tại Gateway (Bảo vệ BTC)
            if (guardResult.Decision == AntiBotDecision.Block)
            {
                logger.LogWarning(
                    "AntiBot Gateway: BLOCKED checkout attack. Score={Score}, Latency={Latency}ms, Reason={Reason}",
                    guardResult.RiskScore, guardResult.ExecutionDurationMs, guardResult.Reason);

                ReportDecisionToOrganizer(httpClientFactory, logger, sessionToken, buyerEmail, guardResult, telemetryContext);

                if (violationTracker != null)
                {
                    var status = await violationTracker.RecordViolationAsync(sessionToken, deviceFingerprint, clientIp, 1, context.RequestAborted);
                    await WriteCooldownAsync(context, status, StatusCodes.Status429TooManyRequests, "PerimeterDefenseBlocked");
                    return;
                }
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new
                {
                    message = "Suspicious automated activity detected. Checkout blocked by TicketShield Perimeter Defense.",
                    decision = "Block",
                    riskScore = guardResult.RiskScore,
                    latencyMs = guardResult.ExecutionDurationMs
                });
                return;
            }

            // 2. Challenge -> Yêu cầu CAPTCHA theo ChallengeMode động (chỉ xảy ra khi chưa có challengeToken)
            if (guardResult.Decision == AntiBotDecision.Challenge)
            {
                ReportDecisionToOrganizer(httpClientFactory, logger, sessionToken, buyerEmail, guardResult, telemetryContext);

                var dynamicPolicy = policyService != null
                    ? await policyService.GetPolicyAsync(context.RequestAborted)
                    : null;
                var preferredChallengeMode = string.IsNullOrWhiteSpace(dynamicPolicy?.ChallengeMode)
                    ? "recaptcha"
                    : dynamicPolicy.ChallengeMode;

                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new {
                    message = "Verification challenge required.", decision = "Challenge",
                    riskScore = guardResult.RiskScore, challengeRequired = true,
                    challengeMode = preferredChallengeMode,
                    preferredProvider = preferredChallengeMode,
                    latencyMs = guardResult.ExecutionDurationMs
                });
                return;
            }

            // 3. Allow -> Ghi nhận 1 log Allow, gắn header xác thực và chuyển tiếp sang MockOrganizer
            ReportDecisionToOrganizer(httpClientFactory, logger, sessionToken, buyerEmail, guardResult, telemetryContext);

            context.Request.Headers["X-AntiBot-Execution-Mode"] = guardResult.ExecutionMode.ToString();
            context.Request.Headers["X-AntiBot-Verified"] = "True";
            context.Request.Headers["X-AntiBot-Decision"] = guardResult.Decision.ToString();
            context.Request.Headers["X-AntiBot-Score"] = guardResult.RiskScore.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            context.Request.Headers["X-AntiBot-Latency-Ms"] = guardResult.ExecutionDurationMs.ToString("F3", System.Globalization.CultureInfo.InvariantCulture);
            if (guardResult.ShadowRiskScore.HasValue)
            {
                context.Request.Headers["X-AntiBot-V2-Score"] = guardResult.ShadowRiskScore.Value.ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        await next(context);
    }

    private static void ReportDecisionToOrganizer(
        IHttpClientFactory? httpClientFactory,
        ILogger<AntiBotCheckoutGuardMiddleware> logger,
        string? sessionToken,
        string? buyerEmail,
        AntiBotGuardResult guardResult,
        CheckoutTelemetryContext telemetryContext)
    {
        if (httpClientFactory == null) return;

        var vector11D = new Dictionary<string, float>
        {
            ["is_webdriver"] = telemetryContext.IsWebDriver,
            ["virtual_gpu_detected"] = telemetryContext.VirtualGpuDetected,
            ["prototype_tampered"] = telemetryContext.PrototypeTampered,
            ["canvas_tampered"] = telemetryContext.CanvasTampered,
            ["action_interval_std_dev"] = telemetryContext.ActionIntervalStdDev,
            ["ua_match_level"] = telemetryContext.UaMatchLevel,
            ["network_inconsistency_score"] = telemetryContext.NetworkInconsistencyScore,
            ["time_to_checkout"] = guardResult.Vector?.TimeToCheckout ?? -1.0f,
            ["burst_rate_10s"] = guardResult.Vector?.BurstRate10s ?? 1.0f,
            ["concurrent_hold"] = guardResult.Vector?.ConcurrentHold ?? 0.0f,
            ["device_account_overlap"] = guardResult.Vector?.DeviceAccountOverlap ?? -1.0f
        };

        var payload = new
        {
            requestId = sessionToken ?? string.Empty,
            timestampUtc = DateTime.UtcNow,
            buyerEmail = buyerEmail ?? string.Empty,
            decision = guardResult.Decision.ToString(),
            riskScore = guardResult.RiskScore,
            latencyMs = guardResult.ExecutionDurationMs,
            isFailOpen = guardResult.IsFailOpen,
            reason = guardResult.Reason,
            vector11D
        };

        _ = Task.Run(async () =>
        {
            const int maxAttempts = 2;
            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    var client = httpClientFactory.CreateClient("organizer-analytics");
                    using var response = await client.PostAsJsonAsync("api/anti-bot/analytics/record", payload);
                    if (response.IsSuccessStatusCode)
                    {
                        return;
                    }

                    var errorBody = await response.Content.ReadAsStringAsync();
                    logger.LogWarning(
                        "Failed to sync gateway analytics to MockOrganizer (attempt {Attempt}/{MaxAttempts}): HTTP {StatusCode} - {Body}",
                        attempt, maxAttempts, response.StatusCode, errorBody);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex,
                        "Error syncing gateway analytics to MockOrganizer (attempt {Attempt}/{MaxAttempts}).",
                        attempt, maxAttempts);
                }

                if (attempt < maxAttempts)
                {
                    await Task.Delay(250);
                }
            }
        });
    }
}
