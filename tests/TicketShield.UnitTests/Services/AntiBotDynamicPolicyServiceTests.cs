using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using StackExchange.Redis;
using TicketShield.AntiBot.Gateway.Middleware;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Models.Network;
using TicketShield.AntiBot.Gateway.Services;
using TicketShield.AntiBot.Gateway.Services.Network;
using Xunit;

namespace TicketShield.UnitTests.Services;

public class AntiBotDynamicPolicyServiceTests
{
    private readonly Mock<IConnectionMultiplexer> _muxMock;
    private readonly Mock<IDatabase> _dbMock;
    private readonly MutableTimeProvider _clock;
    private readonly TicketShield.AntiBot.Gateway.Services.SessionTokenService _gatewayTokens;

    public AntiBotDynamicPolicyServiceTests()
    {
        _muxMock = new Mock<IConnectionMultiplexer>();
        _dbMock = new Mock<IDatabase>();
        _muxMock.Setup(m => m.IsConnected).Returns(true);
        _muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(_dbMock.Object);
        _clock = new MutableTimeProvider(DateTimeOffset.UtcNow);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SessionToken:SecretKey"] = "TicketShield_MockOrganizer_AntiBot_SecretKey_2026_Secure!"
            })
            .Build();
        _gatewayTokens = new TicketShield.AntiBot.Gateway.Services.SessionTokenService(config, _clock);
    }

    [Fact]
    public async Task GetMaxClockSkewSeconds_ValidJsonInRedis_ReturnsConfiguredValue()
    {
        // Arrange
        var json = "{\"MaxClockSkewSeconds\": 10}";
        _dbMock.Setup(db => db.StringGetAsync(AntiBotDynamicPolicyService.PolicyRedisKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)json);

        var service = new AntiBotDynamicPolicyService(_muxMock.Object, _clock);

        // Act
        var skew = await service.GetMaxClockSkewSecondsAsync();

        // Assert
        Assert.Equal(10, skew);
    }

    [Fact]
    public async Task GetMaxClockSkewSeconds_OutOfRangeLow_ClampsTo5Seconds()
    {
        // Arrange (Skew = 2s, dưới ngưỡng an toàn tối thiểu 5s)
        var json = "{\"MaxClockSkewSeconds\": 2}";
        _dbMock.Setup(db => db.StringGetAsync(AntiBotDynamicPolicyService.PolicyRedisKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)json);

        var service = new AntiBotDynamicPolicyService(_muxMock.Object, _clock);

        // Act
        var skew = await service.GetMaxClockSkewSecondsAsync();

        // Assert: Bị kẹp biên cứng về 5s
        Assert.Equal(5, skew);
    }

    [Fact]
    public async Task GetMaxClockSkewSeconds_OutOfRangeHigh_ClampsTo30Seconds()
    {
        // Arrange (Skew = 45s, vượt trần an toàn tối đa 30s)
        var json = "{\"MaxClockSkewSeconds\": 45}";
        _dbMock.Setup(db => db.StringGetAsync(AntiBotDynamicPolicyService.PolicyRedisKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)json);

        var service = new AntiBotDynamicPolicyService(_muxMock.Object, _clock);

        // Act
        var skew = await service.GetMaxClockSkewSecondsAsync();

        // Assert: Bị kẹp biên cứng về 30s
        Assert.Equal(30, skew);
    }

    [Fact]
    public async Task GetMaxClockSkewSeconds_MissingRedisKey_ReturnsDefault15Seconds()
    {
        // Arrange
        _dbMock.Setup(db => db.StringGetAsync(AntiBotDynamicPolicyService.PolicyRedisKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync(RedisValue.Null);

        var service = new AntiBotDynamicPolicyService(_muxMock.Object, _clock);

        // Act
        var skew = await service.GetMaxClockSkewSecondsAsync();

        // Assert
        Assert.Equal(15, skew);
    }

    [Fact]
    public async Task GetMaxClockSkewSeconds_RedisDisconnected_ReturnsDefault15Seconds()
    {
        // Arrange
        _muxMock.Setup(m => m.IsConnected).Returns(false);

        var service = new AntiBotDynamicPolicyService(_muxMock.Object, _clock);

        // Act
        var skew = await service.GetMaxClockSkewSecondsAsync();

        // Assert
        Assert.Equal(15, skew);
    }

    [Fact]
    public async Task GetMaxClockSkewSeconds_CachesResultWithinTtl_DoesNotRequeryRedis()
    {
        // Arrange
        _dbMock.Setup(db => db.StringGetAsync(AntiBotDynamicPolicyService.PolicyRedisKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)"{\"MaxClockSkewSeconds\": 12}");

        var service = new AntiBotDynamicPolicyService(_muxMock.Object, _clock);

        // Act 1: Lần đọc đầu tiên
        var skew1 = await service.GetMaxClockSkewSecondsAsync();
        Assert.Equal(12, skew1);

        // Đổi giá trị trong mock Redis
        _dbMock.Setup(db => db.StringGetAsync(AntiBotDynamicPolicyService.PolicyRedisKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)"{\"MaxClockSkewSeconds\": 20}");

        // Act 2: Vẫn trong TTL 5s (chưa tăng thời gian clock)
        var skew2 = await service.GetMaxClockSkewSecondsAsync();
        Assert.Equal(12, skew2); // Vẫn trả về giá trị cached

        // Act 3: Tua thời gian qua 6s
        _clock.Advance(TimeSpan.FromSeconds(6));
        var skew3 = await service.GetMaxClockSkewSecondsAsync();
        Assert.Equal(20, skew3); // Đã refresh giá trị mới
    }

    [Fact]
    public async Task Middleware_AppliesDynamicSkewPolicy_AllowsWithinDynamicWindow_BlocksBeyond()
    {
        // Arrange: Policy động siết xuống 8s
        var dynamicPolicyMock = new Mock<IAntiBotDynamicPolicyService>();
        dynamicPolicyMock.Setup(p => p.GetMaxClockSkewSecondsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(8);

        var guardMock = new Mock<IAntiBotGuardService>();
        guardMock.Setup(g => g.EvaluateCheckoutGuardAsync(It.IsAny<CheckoutTelemetryContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AntiBotGuardResult { Decision = AntiBotDecision.Allow, RiskScore = 0.05f });

        var netMock = new Mock<INetworkConsistencyService>();
        netMock.Setup(n => n.EvaluateAsync(It.IsAny<HttpContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NetworkConsistencySummary { OverallInconsistencyScore = 0f });

        var tierId = Guid.NewGuid();
        var now = _clock.GetUtcNow();
        var (token, nonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(tierId, now, 300);

        var nonceMock = new Mock<INonceValidationService>();
        nonceMock.Setup(n => n.ValidateAndConsumeNonceAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(NonceConsumptionResult.Success());

        var uaMock = new Mock<IUserAgentCrossValidator>();
        uaMock.Setup(u => u.Validate(It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(new UserAgentCrossValidationResult { IsConsistent = true });

        bool nextCalled = false;
        RequestDelegate next = ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        };

        var middleware = new AntiBotCheckoutGuardMiddleware(next, NullLogger<AntiBotCheckoutGuardMiddleware>.Instance);
        var nowMs = now.ToUnixTimeMilliseconds();

        // Kịch bản A: Lệch 6s (< 8s) -> Hợp lệ, đi tiếp
        var contextA = CreateHttpContext(tierId, token, nonce, nowMs - 6000);
        await middleware.InvokeAsync(
            contextA,
            guardMock.Object,
            netMock.Object,
            _gatewayTokens,
            nonceMock.Object,
            uaMock.Object,
            policyService: dynamicPolicyMock.Object,
            clock: _clock);

        Assert.True(nextCalled);
        Assert.Equal(StatusCodes.Status200OK, contextA.Response.StatusCode);

        // Kịch bản B: Lệch 10s (> 8s) -> Bị chặn 403 ClockSkew
        nextCalled = false;
        var contextB = CreateHttpContext(tierId, token, nonce, nowMs - 10000);
        await middleware.InvokeAsync(
            contextB,
            guardMock.Object,
            netMock.Object,
            _gatewayTokens,
            nonceMock.Object,
            uaMock.Object,
            policyService: dynamicPolicyMock.Object,
            clock: _clock);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status403Forbidden, contextB.Response.StatusCode);
    }

    [Fact]
    public async Task GetPolicyAsync_ValidFullPolicyJsonInRedis_ReturnsAllDynamicFields()
    {
        // Arrange
        var json = "{\"AllowThreshold\": 0.10, \"BlockThreshold\": 0.20, \"ChallengeMode\": \"turnstile\", \"MaxClockSkewSeconds\": 12}";
        _dbMock.Setup(db => db.StringGetAsync(AntiBotDynamicPolicyService.PolicyRedisKey, It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisValue)json);

        var service = new AntiBotDynamicPolicyService(_muxMock.Object, _clock);

        // Act
        var policy = await service.GetPolicyAsync();

        // Assert
        Assert.Equal(0.10f, policy.AllowThreshold);
        Assert.Equal(0.20f, policy.BlockThreshold);
        Assert.Equal("turnstile", policy.ChallengeMode);
        Assert.Equal(12, policy.MaxClockSkewSeconds);
    }

    [Fact]
    public async Task AntiBotGuardService_AppliesDynamicBlockThresholdFromRedisPolicy()
    {
        // Arrange: Score 0.50 với ngưỡng mặc định (0.35 / 0.75) sẽ là Challenge,
        // nhưng khi Organizer đặt Block >= 0.20 thì Gateway phải trả Block ngay lập tức.
        var scoringMock = new Mock<IAntiBotScoringService>();
        scoringMock.Setup(s => s.Evaluate(It.IsAny<BotRiskVector>()))
            .Returns(new AntiBotScoreResponse { RiskScore = 0.50f, Decision = "Challenge", InferenceTimeMs = 1.2, Details = "ONNX v1" });
        scoringMock.Setup(s => s.EvaluateV2(It.IsAny<BotRiskVectorV2>()))
            .Returns(new AntiBotScoreResponse { RiskScore = 0.50f, Decision = "Challenge", InferenceTimeMs = 1.0, Details = "ONNX v2" });

        var redisMock = new Mock<IAntiBotRedisService>();
        redisMock.Setup(r => r.MeasureTelemetryAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RedisTelemetryResult(1.0f, 0.0f, 0.0f, 0.5, true));

        var dynamicPolicyMock = new Mock<IAntiBotDynamicPolicyService>();
        dynamicPolicyMock.Setup(p => p.GetPolicyAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AntiBotDynamicPolicy(0.10f, 0.20f, "recaptcha", 15));

        var options = Microsoft.Extensions.Options.Options.Create(new AntiBotScoringOptions
        {
            AllowThreshold = 0.35f,
            BlockThreshold = 0.75f,
            ExecutionMode = AntiBotExecutionMode.Shadow
        });

        var guardService = new AntiBotGuardService(
            _gatewayTokens,
            redisMock.Object,
            scoringMock.Object,
            options,
            NullLogger<AntiBotGuardService>.Instance,
            clock: _clock,
            policyService: dynamicPolicyMock.Object);

        // Act
        var result = await guardService.EvaluateCheckoutGuardAsync(new CheckoutTelemetryContext
        {
            BuyerEmail = "tester@ticketshield.vn",
            ClientIp = "127.0.0.1"
        });

        // Assert
        Assert.Equal(AntiBotDecision.Block, result.Decision);
        Assert.Equal(0.50f, result.RiskScore);
    }

    private static HttpContext CreateHttpContext(Guid tierId, string token, string nonce, long clientTimestamp)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/api/organizer/orders/checkout";

        var payload = new
        {
            tierId = tierId,
            quantity = 1,
            deviceFingerprint = "fp-checkout-test",
            sessionToken = token,
            telemetry = new
            {
                nonce = nonce,
                clientTimestamp = clientTimestamp
            }
        };

        var json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentType = "application/json";

        return context;
    }
}
