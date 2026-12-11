using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TicketShield.AntiBot.Gateway.Models;

namespace TicketShield.AntiBot.Gateway.Services;

public interface IAntiBotGuardService
{
    Task<AntiBotGuardResult> EvaluateCheckoutGuardAsync(
        CheckoutTelemetryContext context,
        CancellationToken ct = default);

    Task<AntiBotGuardResult> EvaluateCheckoutGuardAsync(
        string? sessionToken,
        string? buyerEmail,
        string? clientIp,
        string? deviceFingerprint,
        float? actionIntervalStdDev,
        float? isWebdriver,
        CancellationToken ct = default);
}

public class AntiBotGuardService(
    ISessionTokenService sessionTokenService,
    IAntiBotRedisService redisService,
    IAntiBotScoringService scoringService,
    IOptions<AntiBotScoringOptions> options,
    ILogger<AntiBotGuardService> logger,
    IShadowMetricsAggregator? metricsAggregator = null,
    IFprMetricLogger? fprLogger = null,
    TimeProvider? clock = null,
    IAntiBotDynamicPolicyService? policyService = null)
    : IAntiBotGuardService
{
    private readonly TimeSpan _guardTimeout = TimeSpan.FromMilliseconds(options.Value.GuardTimeoutMs);
    private readonly AntiBotScoringOptions _options = options.Value;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<AntiBotGuardResult> EvaluateCheckoutGuardAsync(
        string? sessionToken,
        string? buyerEmail,
        string? clientIp,
        string? deviceFingerprint,
        float? actionIntervalStdDev,
        float? isWebdriver,
        CancellationToken ct = default)
    {
        var context = new CheckoutTelemetryContext
        {
            SessionToken = sessionToken,
            BuyerEmail = buyerEmail,
            ClientIp = clientIp,
            DeviceFingerprint = deviceFingerprint,
            ActionIntervalStdDev = actionIntervalStdDev ?? -1.0f,
            IsWebDriver = isWebdriver ?? -1.0f
        };

        return EvaluateCheckoutGuardAsync(context, ct);
    }

    public async Task<AntiBotGuardResult> EvaluateCheckoutGuardAsync(
        CheckoutTelemetryContext context,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            using var timeoutCts = new CancellationTokenSource(_guardTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            var evaluateTask = ExecuteInternalAsync(context, sw, linkedCts.Token);
            var completedTask = await Task.WhenAny(evaluateTask, Task.Delay(_guardTimeout, ct));

            if (completedTask != evaluateTask)
            {
                sw.Stop();
                logger.LogWarning(
                    "AntiBot Gateway: {TimeoutMs}ms SLA timeout exceeded ({ElapsedMs:F2}ms). Triggering Fail-Open fallback to ALLOW.",
                    _guardTimeout.TotalMilliseconds, sw.Elapsed.TotalMilliseconds);

                return CreateFailOpenResult(sw.Elapsed.TotalMilliseconds, $"SLA Timeout (> {_guardTimeout.TotalMilliseconds}ms)", _options.ExecutionMode, context);
            }

            return await evaluateTask;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            logger.LogWarning(
                "AntiBot Gateway: Operation timed out at {TimeoutMs}ms ({ElapsedMs:F2}ms). Triggering Fail-Open fallback to ALLOW.",
                _guardTimeout.TotalMilliseconds, sw.Elapsed.TotalMilliseconds);

            return CreateFailOpenResult(sw.Elapsed.TotalMilliseconds, "SLA Timeout", _options.ExecutionMode, context);
        }
        catch (Exception ex)
        {
            sw.Stop();
            logger.LogWarning(ex,
                "AntiBot Gateway: Error during evaluation ({ElapsedMs:F2}ms). Triggering Fail-Open fallback to ALLOW.",
                sw.Elapsed.TotalMilliseconds);

            return CreateFailOpenResult(sw.Elapsed.TotalMilliseconds, $"Exception: {ex.Message}", _options.ExecutionMode, context);
        }
    }

    private async Task<AntiBotGuardResult> ExecuteInternalAsync(
        CheckoutTelemetryContext context,
        Stopwatch sw,
        CancellationToken ct)
    {
        var now = _clock.GetUtcNow();

        // 1. Đo time_to_checkout từ SessionStart gốc (hoặc IssuedAt) trong SessionToken v2/v3
        float timeToCheckout = context.TimeToCheckout;
        if (timeToCheckout <= 0 && !string.IsNullOrWhiteSpace(context.SessionToken))
        {
            var tokenResult = sessionTokenService.ValidateSessionTokenV2(context.SessionToken);
            if (tokenResult.IsValid)
            {
                var originTime = tokenResult.SessionStart != default && tokenResult.SessionStart > DateTimeOffset.MinValue
                    ? tokenResult.SessionStart
                    : tokenResult.IssuedAt;
                timeToCheckout = (float)Math.Max(0.01, Math.Round((now - originTime).TotalSeconds, 4));
            }
            else
            {
                var (isValid, issuedAt, _) = sessionTokenService.ValidateSessionToken(context.SessionToken);
                timeToCheckout = isValid
                    ? (float)Math.Max(0.01, Math.Round((now - issuedAt).TotalSeconds, 4))
                    : -1.0f;
            }
        }

        // 2. Tra cứu Redis Sliding Window Telemetry
        var redisTelemetry = await redisService.MeasureTelemetryAsync(
            context.ClientIp, context.DeviceFingerprint, context.BuyerEmail, ct);

        // Bổ sung tín hiệu từ Redis nếu context chưa có số đo hành vi
        float burstRate = context.BurstRate10s > 1.0f ? context.BurstRate10s : redisTelemetry.BurstRate10s;
        float concurrentHold = context.ConcurrentHold > 0.0f ? context.ConcurrentHold : redisTelemetry.ConcurrentHold;
        float overlap = context.DeviceAccountOverlap >= 0.0f ? context.DeviceAccountOverlap : redisTelemetry.DeviceAccountOverlap;

        var enrichedContext = context with
        {
            TimeToCheckout = timeToCheckout,
            BurstRate10s = burstRate,
            ConcurrentHold = concurrentHold,
            DeviceAccountOverlap = overlap
        };

        // 3. Lắp ráp Vector 6 chiều (v1) và 11 chiều (v2)
        var vectorV1 = enrichedContext.ToRiskVectorV1();
        var vectorV2 = enrichedContext.ToRiskVectorV2();

        var mode = _options.ExecutionMode;
        var dynamicPolicy = policyService != null
            ? await policyService.GetPolicyAsync(ct)
            : null;

        // =========================================================================
        // CASE A: CHẾ ĐỘ ENFORCE (Duy nhất Model v2.0 11D, không gọi lặp Model v1)
        // =========================================================================
        if (mode == AntiBotExecutionMode.Enforce)
        {
            var rawV2Score = scoringService.EvaluateV2(vectorV2);
            var guardedV2Score = ApplyDeterministicIntegrityGuard(rawV2Score, vectorV2, _options);
            var v2Score = ApplyDynamicPolicy(guardedV2Score, dynamicPolicy);
            const string cohort = "enforce_v2_only";

            metricsAggregator?.RecordEvaluation(cohort, decisionMatches: true, riskScoreDelta: 0.0, isError: false);

            if (fprLogger != null)
            {
                var logEntry = ShadowEvaluationLogEntry.Create(
                    requestId: enrichedContext.SessionToken ?? Guid.NewGuid().ToString("N"),
                    executionMode: AntiBotExecutionMode.Enforce,
                    context: enrichedContext,
                    primary: v2Score,
                    shadow: null,
                    cohort: cohort,
                    evaluationMs: v2Score.InferenceTimeMs,
                    totalGuardMs: sw.Elapsed.TotalMilliseconds);
                fprLogger.LogEvaluation(logEntry);
            }

            sw.Stop();
            Enum.TryParse<AntiBotDecision>(v2Score.Decision, ignoreCase: true, out var decision);

            return new AntiBotGuardResult
            {
                Decision = decision,
                RiskScore = v2Score.RiskScore,
                IsFailOpen = false,
                ExecutionDurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
                Vector = vectorV1,
                VectorV2 = vectorV2,
                Reason = v2Score.Details,
                ExecutionMode = AntiBotExecutionMode.Enforce,
                ShadowCohort = cohort,
                ShadowRiskScore = null,
                ShadowDecision = null,
                TelemetryContext = enrichedContext
            };
        }

        // =========================================================================
        // CASE B: CHẾ ĐỘ SHADOW HOẶC AUDIT (Mô hình v1.0 quyết định traffic thực tế)
        // Mô hình v2.0 chạy ngầm với Fault Isolation tuyệt đối bảo vệ luồng checkout
        // =========================================================================
        var primaryScore = ApplyDynamicPolicy(scoringService.Evaluate(vectorV1), dynamicPolicy);

        AntiBotScoreResponse? shadowV2Score = null;
        string shadowCohort = "unknown";
        bool v2HasError = false;

        try
        {
            shadowV2Score = ApplyDynamicPolicy(scoringService.EvaluateV2(vectorV2), dynamicPolicy);
            shadowCohort = ComputeCohort(primaryScore.Decision, shadowV2Score.Decision);
        }
        catch (Exception ex)
        {
            v2HasError = true;
            logger.LogWarning(ex, "AntiBot Gateway: Fault Isolation intercepted Model v2.0 error in Shadow Mode. Primary checkout traffic is 100% safe.");
            shadowCohort = $"v1_{primaryScore.Decision.ToLowerInvariant()}_v2_error";
        }

        double scoreDelta = shadowV2Score != null
            ? Math.Round(Math.Abs(primaryScore.RiskScore - shadowV2Score.RiskScore), 4)
            : 0.0;
        bool decisionMatches = shadowV2Score != null &&
            string.Equals(primaryScore.Decision, shadowV2Score.Decision, StringComparison.OrdinalIgnoreCase);

        // Ghi nhận metrics in-memory tức thì (lock-free)
        metricsAggregator?.RecordEvaluation(shadowCohort, decisionMatches, scoreDelta, isError: v2HasError);

        // Ghi structured log phi đồng bộ ra file .jsonl (Non-blocking queue)
        if (fprLogger != null)
        {
            var logEntry = ShadowEvaluationLogEntry.Create(
                requestId: enrichedContext.SessionToken ?? Guid.NewGuid().ToString("N"),
                executionMode: mode,
                context: enrichedContext,
                primary: primaryScore,
                shadow: shadowV2Score,
                cohort: shadowCohort,
                evaluationMs: shadowV2Score?.InferenceTimeMs ?? 0.0,
                totalGuardMs: sw.Elapsed.TotalMilliseconds);
            fprLogger.LogEvaluation(logEntry);
        }

        sw.Stop();
        Enum.TryParse<AntiBotDecision>(primaryScore.Decision, ignoreCase: true, out var finalDecision);

        return new AntiBotGuardResult
        {
            Decision = finalDecision,
            RiskScore = primaryScore.RiskScore,
            IsFailOpen = false,
            ExecutionDurationMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3),
            Vector = vectorV1,
            VectorV2 = vectorV2,
            Reason = primaryScore.Details,
            ExecutionMode = mode,
            ShadowCohort = shadowCohort,
            ShadowRiskScore = shadowV2Score?.RiskScore,
            ShadowDecision = shadowV2Score?.Decision,
            TelemetryContext = enrichedContext
        };
    }

    public static AntiBotScoreResponse ApplyDeterministicIntegrityGuard(
        AntiBotScoreResponse score,
        BotRiskVectorV2 vector,
        AntiBotScoringOptions options)
    {
        float floor = 0.0f;
        var triggers = new List<string>();

        if (vector.PrototypeTampered >= 1.0f)
        {
            bool severeTamper = vector.IsWebDriver >= 1.0f
                || vector.VirtualGpuDetected >= 1.0f
                || vector.DeviceAccountOverlap >= 3.0f
                || vector.ConcurrentHold >= 3.0f
                || vector.ActionIntervalStdDev < 15.0f;
            floor = Math.Max(floor, severeTamper ? 0.88f : 0.65f);
            triggers.Add("prototype_tampered");
        }

        if (vector.IsWebDriver >= 1.0f)
        {
            bool escalatedWebdriver = vector.DeviceAccountOverlap >= 3.0f
                || vector.ConcurrentHold >= 2.0f
                || vector.ActionIntervalStdDev < 15.0f
                || vector.NetworkInconsistencyScore >= 0.5f
                || (vector.TimeToCheckout >= 0.0f && vector.TimeToCheckout < 3.0f);
            floor = Math.Max(floor, escalatedWebdriver ? 0.84f : 0.58f);
            triggers.Add("webdriver_detected");
        }

        if (vector.VirtualGpuDetected >= 1.0f)
        {
            bool escalatedVgpu = vector.DeviceAccountOverlap >= 3.0f
                || vector.ConcurrentHold >= 2.0f
                || vector.ActionIntervalStdDev < 15.0f
                || vector.NetworkInconsistencyScore >= 0.5f;
            floor = Math.Max(floor, escalatedVgpu ? 0.80f : 0.55f);
            triggers.Add("virtual_gpu");
        }

        if (vector.NetworkInconsistencyScore >= 0.9f)
        {
            bool headlessOrMissingSdk = vector.ActionIntervalStdDev < 0.0f
                || vector.IsWebDriver < 0.0f
                || vector.TimeToCheckout < 0.0f
                || vector.ConcurrentHold >= 2.0f
                || vector.DeviceAccountOverlap >= 3.0f
                || vector.BurstRate10s >= 4.0f;
            floor = Math.Max(floor, headlessOrMissingSdk ? 0.86f : 0.62f);
            triggers.Add("network_inconsistency");
        }

        if (vector.ConcurrentHold >= 4.0f
            || vector.DeviceAccountOverlap >= 6.0f
            || (vector.DeviceAccountOverlap >= 3.0f && vector.ConcurrentHold >= 2.0f))
        {
            bool heavyCluster = vector.ConcurrentHold >= 6.0f
                || vector.DeviceAccountOverlap >= 10.0f
                || (vector.ConcurrentHold >= 3.0f && vector.DeviceAccountOverlap >= 4.0f);
            floor = Math.Max(floor, heavyCluster ? 0.82f : 0.55f);
            triggers.Add("cluster_velocity");
        }

        if (vector.TimeToCheckout < 0.0f && vector.ActionIntervalStdDev < 0.0f)
        {
            floor = Math.Max(floor, 0.60f);
            triggers.Add("missing_session_and_jitter");
        }

        if (floor <= score.RiskScore)
        {
            return score;
        }

        var guardedScore = Math.Min(1.0f, floor);
        var guardedDecision = guardedScore switch
        {
            _ when guardedScore < options.AllowThreshold => AntiBotDecision.Allow,
            _ when guardedScore >= options.BlockThreshold => AntiBotDecision.Block,
            _ => AntiBotDecision.Challenge
        };

        var guardDetails = $"IntegrityGuard[{string.Join(",", triggers)}]";
        var mergedDetails = string.IsNullOrWhiteSpace(score.Details)
            ? guardDetails
            : $"{score.Details} + {guardDetails}";

        return score with
        {
            RiskScore = guardedScore,
            Decision = guardedDecision.ToString(),
            Details = mergedDetails
        };
    }

    private static AntiBotScoreResponse ApplyDynamicPolicy(
        AntiBotScoreResponse score,
        AntiBotDynamicPolicy? policy)
    {
        if (policy == null)
        {
            return score;
        }

        var decision = score.RiskScore switch
        {
            _ when score.RiskScore < policy.AllowThreshold => AntiBotDecision.Allow,
            _ when score.RiskScore >= policy.BlockThreshold => AntiBotDecision.Block,
            _ => AntiBotDecision.Challenge
        };

        return score with { Decision = decision.ToString() };
    }

    private static string ComputeCohort(string dec1, string dec2)
    {
        string d1 = dec1.ToLowerInvariant();
        string d2 = dec2.ToLowerInvariant();
        return $"v1_{d1}_v2_{d2}";
    }

    private static AntiBotGuardResult CreateFailOpenResult(
        double elapsedMs,
        string reason,
        AntiBotExecutionMode executionMode,
        CheckoutTelemetryContext? context = null) =>
        new()
        {
            Decision = AntiBotDecision.Allow,
            RiskScore = 0.0f,
            IsFailOpen = true,
            ExecutionDurationMs = Math.Round(elapsedMs, 3),
            Vector = new BotRiskVector(),
            VectorV2 = new BotRiskVectorV2(),
            Reason = $"Fail-Open: {reason}",
            ExecutionMode = executionMode,
            ShadowCohort = "fail_open",
            TelemetryContext = context
        };
}
