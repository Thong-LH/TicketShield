using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Services;
using Xunit;

namespace TicketShield.UnitTests.Services;

/// <summary>
/// Unit Tests cho BE-PIPE-8.2.3 & US-13.3:
/// AntiBotGuardService tại AntiBot Gateway (duy nhất 1 chỗ chấm điểm bằng Model v2 Enforce + Fail-Open Guard).
/// </summary>
public sealed class AntiBotGuardServiceTests
{
    private readonly Mock<IAntiBotRedisService> _redisMock;
    private readonly Mock<IAntiBotScoringService> _scoringMock;
    private readonly ISessionTokenService _tokenService;
    private readonly MutableTimeProvider _clock;
    private readonly AntiBotGuardService _guardService;

    public AntiBotGuardServiceTests()
    {
        _clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SessionToken:SecretKey"] = "Gateway_Guard_UnitTest_Secret_Key_2026!"
            })
            .Build();
        _tokenService = new SessionTokenService(config, _clock);
        _redisMock = new Mock<IAntiBotRedisService>();
        _scoringMock = new Mock<IAntiBotScoringService>();

        var options = Options.Create(new AntiBotScoringOptions
        {
            ExecutionMode = AntiBotExecutionMode.Enforce,
            PrimaryModelIsV2 = true,
            GuardTimeoutMs = 100
        });

        _guardService = new AntiBotGuardService(
            _tokenService,
            _redisMock.Object,
            _scoringMock.Object,
            options,
            NullLogger<AntiBotGuardService>.Instance,
            clock: _clock);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenHumanUser_ReturnsAllowWithLowRiskScore()
    {
        var (token, _, _, _) = _tokenService.GenerateSessionTokenWithNonce(Guid.NewGuid(), _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromSeconds(12.5));

        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(1.0f, 0.0f, 1.0f, 0.2, true));

        _scoringMock
            .Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Returns(new AntiBotScoreResponse
            {
                Decision = AntiBotDecision.Allow.ToString(),
                RiskScore = 0.02f,
                InferenceTimeMs = 0.3,
                Details = "Human profile"
            });

        var result = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            SessionToken = token,
            BuyerEmail = "human@ticketshield.vn",
            ClientIp = "192.168.1.100",
            DeviceFingerprint = "dev-human-1",
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = 190.5f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f
        });

        Assert.Equal(AntiBotDecision.Allow, result.Decision);
        Assert.Equal(AntiBotExecutionMode.Enforce, result.ExecutionMode);
        Assert.Equal("enforce_v2_only", result.ShadowCohort);
        Assert.True(result.RiskScore < 0.35f);
        Assert.False(result.IsFailOpen);
        Assert.NotNull(result.VectorV2);
        Assert.Equal(12.5f, result.VectorV2.TimeToCheckout);
        Assert.Equal(190.5f, result.VectorV2.ActionIntervalStdDev);
        Assert.Equal(1.0f, result.VectorV2.BurstRate10s);
        Assert.Equal(0.0f, result.VectorV2.ConcurrentHold);
        Assert.Equal(0.0f, result.VectorV2.IsWebDriver);
        Assert.Equal(1.0f, result.VectorV2.DeviceAccountOverlap);
        _scoringMock.Verify(s => s.Evaluate(It.IsAny<BotRiskVector>()), Times.Never);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenObviousBot_ReturnsBlockWithHighRiskScore()
    {
        var (token, _, _, _) = _tokenService.GenerateSessionTokenWithNonce(Guid.NewGuid(), _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromSeconds(0.6));

        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(18.0f, 8.0f, 1.0f, 0.3, true));

        _scoringMock
            .Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Returns(new AntiBotScoreResponse
            {
                Decision = AntiBotDecision.Block.ToString(),
                RiskScore = 0.98f,
                InferenceTimeMs = 0.4,
                Details = "Bot detected"
            });

        var result = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            SessionToken = token,
            BuyerEmail = "bot@scalper.net",
            ClientIp = "45.76.12.3",
            DeviceFingerprint = "dev-bot-farm",
            IsWebDriver = 1.0f,
            ActionIntervalStdDev = 8.5f
        });

        Assert.Equal(AntiBotDecision.Block, result.Decision);
        Assert.True(result.RiskScore >= 0.75f);
        Assert.False(result.IsFailOpen);
        Assert.Equal(1.0f, result.VectorV2!.IsWebDriver);
        Assert.Equal(18.0f, result.VectorV2.BurstRate10s);
        Assert.Equal(8.0f, result.VectorV2.ConcurrentHold);
        _scoringMock.Verify(s => s.Evaluate(It.IsAny<BotRiskVector>()), Times.Never);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenStealthBot_ReturnsChallenge()
    {
        var (token, _, _, _) = _tokenService.GenerateSessionTokenWithNonce(Guid.NewGuid(), _clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromSeconds(4.0));

        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(4.0f, 3.0f, 1.0f, 0.2, true));

        _scoringMock
            .Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Returns(new AntiBotScoreResponse
            {
                Decision = AntiBotDecision.Challenge.ToString(),
                RiskScore = 0.55f,
                InferenceTimeMs = 0.3,
                Details = "Verification required"
            });

        var result = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            SessionToken = token,
            BuyerEmail = "stealth@gmail.com",
            ClientIp = "118.69.1.5",
            DeviceFingerprint = "dev-grey",
            IsWebDriver = 0.0f,
            ActionIntervalStdDev = 55.0f
        });

        Assert.Equal(AntiBotDecision.Challenge, result.Decision);
        Assert.True(result.RiskScore >= 0.35f && result.RiskScore < 0.75f);
        Assert.False(result.IsFailOpen);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenOperationExceedsTimeout_TriggersFailOpenAllow()
    {
        var shortTimeoutOptions = Options.Create(new AntiBotScoringOptions
        {
            ExecutionMode = AntiBotExecutionMode.Enforce,
            GuardTimeoutMs = 20
        });
        var shortGuard = new AntiBotGuardService(
            _tokenService,
            _redisMock.Object,
            _scoringMock.Object,
            shortTimeoutOptions,
            NullLogger<AntiBotGuardService>.Instance,
            clock: _clock);

        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string? a, string? b, string? c, CancellationToken ct) =>
            {
                await Task.Delay(80, ct);
                return new RedisTelemetryResult(1.0f, 0.0f, 1.0f, 80.0, true);
            });

        var result = await shortGuard.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            BuyerEmail = "slow@ticketshield.vn",
            ClientIp = "127.0.0.1"
        });

        Assert.Equal(AntiBotDecision.Allow, result.Decision);
        Assert.Equal(0.0f, result.RiskScore);
        Assert.True(result.IsFailOpen);
        Assert.Equal(AntiBotExecutionMode.Enforce, result.ExecutionMode);
        Assert.Contains("Fail-Open", result.Reason);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenTelemetryThrowsException_TriggersFailOpenAllow()
    {
        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Redis cluster connection severed"));

        var result = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            BuyerEmail = "error@ticketshield.vn",
            ClientIp = "127.0.0.1"
        });

        Assert.Equal(AntiBotDecision.Allow, result.Decision);
        Assert.Equal(0.0f, result.RiskScore);
        Assert.True(result.IsFailOpen);
        Assert.Contains("Fail-Open", result.Reason);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenClientTelemetryMissing_MapsToNegativeOnePerSpec08()
    {
        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(1.0f, 0.0f, -1.0f, 0.2, true));

        BotRiskVectorV2? capturedVector = null;
        _scoringMock
            .Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Callback<BotRiskVectorV2>(v => capturedVector = v)
            .Returns(new AntiBotScoreResponse
            {
                Decision = AntiBotDecision.Block.ToString(),
                RiskScore = 0.88f
            });

        _ = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            SessionToken = null,
            BuyerEmail = "notelemetry@ticketshield.vn",
            ClientIp = "10.0.0.1"
        });

        Assert.NotNull(capturedVector);
        Assert.Equal(-1.0f, capturedVector.TimeToCheckout);
        Assert.Equal(-1.0f, capturedVector.ActionIntervalStdDev);
        Assert.Equal(-1.0f, capturedVector.IsWebDriver);
        Assert.Equal(-1.0f, capturedVector.DeviceAccountOverlap);
    }

    [Fact]
    public void BotRiskVectorV2_ToArray_MatchesStandard11DOrder()
    {
        var vector = new BotRiskVectorV2
        {
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 1.0f,
            ActionIntervalStdDev = 145.6f,
            UaMatchLevel = 0.5f,
            NetworkInconsistencyScore = 0.25f,
            TimeToCheckout = 12.3f,
            BurstRate10s = 2.0f,
            ConcurrentHold = 1.0f,
            DeviceAccountOverlap = 1.0f
        };

        var array = vector.ToArray();

        Assert.Equal(11, array.Length);
        Assert.Equal(0.0f, array[0]);   // is_webdriver
        Assert.Equal(0.0f, array[1]);   // virtual_gpu_detected
        Assert.Equal(0.0f, array[2]);   // prototype_tampered
        Assert.Equal(1.0f, array[3]);   // canvas_tampered
        Assert.Equal(145.6f, array[4]); // action_interval_std_dev
        Assert.Equal(0.5f, array[5]);   // ua_match_level
        Assert.Equal(0.25f, array[6]);  // network_inconsistency_score
        Assert.Equal(12.3f, array[7]);  // time_to_checkout
        Assert.Equal(2.0f, array[8]);   // burst_rate_10s
        Assert.Equal(1.0f, array[9]);   // concurrent_hold
        Assert.Equal(1.0f, array[10]);  // device_account_overlap
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenSlowStealthBotTampering_ForcesBlockEvenIfModelUnderScores()
    {
        // Giả lập model cũ chấm nhầm 0.1587 (Allow) cho kịch bản Slow Stealth Bot
        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(2.0f, 1.0f, 18.0f, 0.2, true));

        _scoringMock
            .Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Returns(new AntiBotScoreResponse { Decision = AntiBotDecision.Allow.ToString(), RiskScore = 0.1587f });

        var result = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            SessionToken = "valid_or_slow",
            BuyerEmail = "slow_bot@bot.vn",
            ClientIp = "10.0.0.2",
            DeviceFingerprint = "fp_stealth",
            IsWebDriver = 1.0f,
            PrototypeTampered = 1.0f,
            ActionIntervalStdDev = -1.0f,
            TimeToCheckout = 7.56f,
            BurstRate10s = 2.0f,
            ConcurrentHold = 1.0f,
            DeviceAccountOverlap = 18.0f
        });

        Assert.Equal(AntiBotDecision.Block, result.Decision);
        Assert.True(result.RiskScore >= 0.75f);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenVirtualGpuOrMobileHuman_DefersToOnnxWithoutHardOverride()
    {
        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(2.0f, 2.0f, 1.0f, 0.2, true));

        _scoringMock
            .Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Returns(new AntiBotScoreResponse { Decision = AntiBotDecision.Allow.ToString(), RiskScore = 0.18f });

        // Corporate VDI / software GPU human using keyboard (low std_dev) with 2 tabs must NOT be hard-blocked by IntegrityGuard
        var vdiResult = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            BuyerEmail = "office_vdi@ticketshield.vn",
            ClientIp = "10.0.0.3",
            DeviceFingerprint = "fp_vdi",
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 1.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = 10.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 9.0f
        });

        Assert.Equal(AntiBotDecision.Allow, vdiResult.Decision);
        Assert.Equal(0.18f, vdiResult.RiskScore);

        // Mobile client without JS jitter (-1) and clean network must also defer to ONNX without hard Challenge override
        var mobileResult = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            BuyerEmail = "mobile_user@ticketshield.vn",
            ClientIp = "10.0.0.4",
            DeviceFingerprint = "fp_mobile",
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = -1.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = -1.0f
        });

        Assert.Equal(AntiBotDecision.Allow, mobileResult.Decision);
        Assert.Equal(0.18f, mobileResult.RiskScore);
    }

    [Fact]
    public async Task EvaluateCheckoutGuard_WhenBraveFarblingHuman_PreservesAllow()
    {
        _redisMock
            .Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(1.0f, 0.0f, 0.0f, 0.2, true));

        _scoringMock
            .Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Returns(new AntiBotScoreResponse { Decision = AntiBotDecision.Allow.ToString(), RiskScore = 0.04f });

        var result = await _guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            BuyerEmail = "brave_human@ticketshield.vn",
            ClientIp = "127.0.0.1",
            DeviceFingerprint = "fp_brave",
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 1.0f,
            ActionIntervalStdDev = 165.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 14.5f
        });

        Assert.Equal(AntiBotDecision.Allow, result.Decision);
        Assert.True(result.RiskScore < 0.35f);
    }
}
