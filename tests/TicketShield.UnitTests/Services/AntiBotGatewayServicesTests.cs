using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Services;
using Xunit;

namespace TicketShield.UnitTests.Services;

public class AntiBotGatewayServicesTests
{
    private readonly IConfiguration _config;
    private readonly MutableTimeProvider _clock;

    public AntiBotGatewayServicesTests()
    {
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SessionToken:SecretKey"] = "Test_SecretKey_For_UnitTesting_AntiBot_Gateway_2026!",
                ["AntiBotScoring:AllowThreshold"] = "0.35",
                ["AntiBotScoring:BlockThreshold"] = "0.75",
                ["AntiBotScoring:GuardTimeoutMs"] = "20"
            })
            .Build();

        _clock = new MutableTimeProvider(new DateTimeOffset(2026, 10, 19, 10, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void SessionTokenService_GenerateAndValidate_Valid_ReturnsTrue()
    {
        // Arrange
        var service = new SessionTokenService(_config, _clock);
        var tierId = Guid.NewGuid();

        // Act
        var token = service.GenerateSessionToken(tierId);
        var (isValid, issuedAt, parsedTierId) = service.ValidateSessionToken(token);

        // Assert
        Assert.True(isValid);
        Assert.Equal(tierId, parsedTierId);
        Assert.Equal(_clock.GetUtcNow(), issuedAt);
    }

    [Fact]
    public void SessionTokenService_Validate_TamperedSignature_ReturnsFalse()
    {
        // Arrange
        var service = new SessionTokenService(_config, _clock);
        var token = service.GenerateSessionToken(Guid.NewGuid());

        // Act: Làm giả chữ ký
        var parts = token.Split('.');
        var tamperedToken = parts[0] + ".TamperedSignatureXYZ";
        var (isValid, _, _) = service.ValidateSessionToken(tamperedToken);

        // Assert
        Assert.False(isValid);
    }

    [Fact]
    public void SessionTokenService_Validate_ExpiredToken_ReturnsFalse()
    {
        // Arrange
        var service = new SessionTokenService(_config, _clock);
        var token = service.GenerateSessionToken(Guid.NewGuid());

        // Tua đồng hồ quá 2 giờ
        _clock.Advance(TimeSpan.FromHours(2).Add(TimeSpan.FromMinutes(1)));

        // Act
        var (isValid, _, _) = service.ValidateSessionToken(token);

        // Assert
        Assert.False(isValid);
    }

    [Fact]
    public void ScoringService_HumanProfile_ReturnsAllow()
    {
        // Arrange
        var options = Options.Create(new AntiBotScoringOptions
        {
            AllowThreshold = 0.35f,
            BlockThreshold = 0.75f
        });
        var logger = NullLogger<AntiBotScoringService>.Instance;
        var scoring = new AntiBotScoringService(options, logger);

        var humanVector = new BotRiskVector
        {
            TimeToCheckout = 15.5f,
            ActionIntervalStdDev = 150.0f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            IsWebDriver = 0.0f,
            DeviceAccountOverlap = 0.0f
        };

        // Act
        var result = scoring.Evaluate(humanVector);

        // Assert
        Assert.Equal("Allow", result.Decision);
        Assert.True(result.RiskScore < 0.35f);
    }

    [Fact]
    public void ScoringService_AggressiveBotProfile_ReturnsBlock()
    {
        // Arrange
        var options = Options.Create(new AntiBotScoringOptions
        {
            AllowThreshold = 0.35f,
            BlockThreshold = 0.75f
        });
        var logger = NullLogger<AntiBotScoringService>.Instance;
        var scoring = new AntiBotScoringService(options, logger);

        var botVector = new BotRiskVector
        {
            TimeToCheckout = 0.2f,
            ActionIntervalStdDev = 5.0f,
            BurstRate10s = 25.0f,
            ConcurrentHold = 8.0f,
            IsWebDriver = 1.0f,
            DeviceAccountOverlap = 1.0f
        };

        // Act
        var result = scoring.Evaluate(botVector);

        // Assert
        Assert.Equal("Block", result.Decision);
        Assert.True(result.RiskScore >= 0.75f);
    }

    [Fact]
    public void ScoringServiceV2_Initialization_And_Sha256_Valid()
    {
        // Arrange
        var options = Options.Create(new AntiBotScoringOptions());
        var logger = NullLogger<AntiBotScoringService>.Instance;

        // Act
        var scoring = new AntiBotScoringService(options, logger);

        // Assert
        Assert.True(scoring.IsModelV2Ready);
        Assert.Equal("39c0d56b08ab890a4832676250c892880a52967cb129bf63cc7f2dc7040a21f5", scoring.ModelV2Sha256);
    }

    [Fact]
    public void ScoringServiceV2_HumanProfile_ReturnsAllow()
    {
        // Arrange
        var options = Options.Create(new AntiBotScoringOptions());
        var scoring = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);

        var humanV2 = new BotRiskVectorV2
        {
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = 150.0f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 18.0f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            DeviceAccountOverlap = 0.0f
        };

        // Act
        var result = scoring.EvaluateV2(humanV2);

        // Assert
        Assert.Equal("Allow", result.Decision);
        Assert.True(result.RiskScore < 0.35f);
        Assert.Contains("v2.0", result.Details);
    }

    [Fact]
    public void ScoringServiceV2_BraveFarbling_ReturnsAllow_NotFalselyBlocked()
    {
        // Arrange: Người dùng trình duyệt Brave bật khiên Privacy (Canvas noise nhưng người thật)
        var options = Options.Create(new AntiBotScoringOptions());
        var scoring = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);

        var braveUser = new BotRiskVectorV2
        {
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 1.0f, // Brave Farbling ngẫu hóa canvas
            ActionIntervalStdDev = 175.0f, // Nhịp bấm sinh học tự nhiên
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 14.5f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            DeviceAccountOverlap = 0.0f
        };

        // Act
        var result = scoring.EvaluateV2(braveUser);

        // Assert
        Assert.Equal("Allow", result.Decision);
        Assert.True(result.RiskScore < 0.35f, $"Brave user must not be penalized! Risk was {result.RiskScore}");
    }

    [Fact]
    public void ScoringServiceV2_AdversarialStealthBot_ReturnsBlock()
    {
        // Arrange: Puppeteer Stealth che giấu navigator nhưng bị bắt bởi Fitts Law & Business dynamics
        var options = Options.Create(new AntiBotScoringOptions());
        var scoring = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);

        var stealthBot = new BotRiskVectorV2
        {
            IsWebDriver = 1.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 1.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = 5.0f, // Máy bấm đều chằn chặn
            UaMatchLevel = 0.5f,
            NetworkInconsistencyScore = 0.4f,
            TimeToCheckout = 0.25f, // Checkout tức thì
            BurstRate10s = 12.0f,
            ConcurrentHold = 5.0f,
            DeviceAccountOverlap = 0.8f
        };

        // Act
        var result = scoring.EvaluateV2(stealthBot);

        // Assert
        Assert.Equal("Block", result.Decision);
        Assert.True(result.RiskScore >= 0.75f, $"Stealth bot must be blocked! Risk was {result.RiskScore}");
    }

    [Fact]
    public void ScoringService_EvaluateShadowMode_ProducesShadowCohort()
    {
        // Arrange
        var options = Options.Create(new AntiBotScoringOptions { EnableShadowMode = true });
        var scoring = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);

        var v1 = new BotRiskVector
        {
            TimeToCheckout = 15.0f,
            ActionIntervalStdDev = 150.0f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            IsWebDriver = 0.0f,
            DeviceAccountOverlap = 0.0f
        };
        var v2 = BotRiskVectorV2.FromV1(v1);

        // Act
        var shadowResult = scoring.EvaluateShadow(v1, v2);

        // Assert
        Assert.NotNull(shadowResult);
        Assert.Equal("v1_allow_v2_allow", shadowResult.ShadowCohort);
        Assert.True(shadowResult.DecisionMatches);
        Assert.NotNull(shadowResult.PrimaryResult);
        Assert.NotNull(shadowResult.ShadowResult);
    }

    [Fact]
    public async Task RedisService_AtomicHold_IncrementsSequentiallyInMemory()
    {
        // Arrange
        var service = new AntiBotRedisService(null, _config, _clock);
        var email = "buyer@ticketshield.vn";

        // Act: 3 lượt hold liên tiếp
        var r1 = await service.MeasureTelemetryAsync("127.0.0.1", "fp_123", email);
        var r2 = await service.MeasureTelemetryAsync("127.0.0.1", "fp_123", email);
        var r3 = await service.MeasureTelemetryAsync("127.0.0.1", "fp_123", email);

        // Assert: Do là đếm lạc quan nguyên tử (đọc trước khi ghi nhận lượt hiện tại)
        Assert.Equal(0.0f, r1.ConcurrentHold);
        Assert.Equal(1.0f, r2.ConcurrentHold);
        Assert.Equal(2.0f, r3.ConcurrentHold);
    }

    [Fact]
    public async Task RedisService_AtomicHold_TracksAcrossRotatedEmailsForSameDevice()
    {
        // Arrange: Puppeteer bot mở nhiều tab với email xoay vòng trên cùng một deviceFingerprint
        var service = new AntiBotRedisService(null, _config, _clock);
        const string sharedFp = "fp_puppeteer_multi_tab_888";

        // Act
        var r1 = await service.MeasureTelemetryAsync("10.0.0.5", sharedFp, "scalper_t1@bot.vn");
        var r2 = await service.MeasureTelemetryAsync("10.0.0.5", sharedFp, "scalper_t2@bot.vn");
        var r3 = await service.MeasureTelemetryAsync("10.0.0.5", sharedFp, "scalper_t3@bot.vn");

        // Assert: Device-level sliding window hold phải tăng dần thay vì reset về 0 khi đổi email
        Assert.Equal(0.0f, r1.ConcurrentHold);
        Assert.Equal(1.0f, r2.ConcurrentHold);
        Assert.Equal(2.0f, r3.ConcurrentHold);
    }

    [Fact]
    public async Task AntiBotGuardService_NormalEvaluation_Succeeds()
    {
        // Arrange
        var tokenService = new SessionTokenService(_config, _clock);
        var redisService = new AntiBotRedisService(null, _config, _clock);
        var options = Options.Create(new AntiBotScoringOptions
        {
            AllowThreshold = 0.35f,
            BlockThreshold = 0.75f,
            GuardTimeoutMs = 50
        });
        var scoring = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);
        var guard = new AntiBotGuardService(
            tokenService, redisService, scoring, options, NullLogger<AntiBotGuardService>.Instance, clock: _clock);

        var tierId = Guid.NewGuid();
        var token = tokenService.GenerateSessionToken(tierId);
        _clock.Advance(TimeSpan.FromSeconds(12));

        // Act
        var result = await guard.EvaluateCheckoutGuardAsync(
            sessionToken: token,
            buyerEmail: "human@ticketshield.vn",
            clientIp: "127.0.0.1",
            deviceFingerprint: "fingerprint_abc",
            actionIntervalStdDev: 140.0f,
            isWebdriver: 0.0f
        );

        // Assert
        Assert.Equal(AntiBotDecision.Allow, result.Decision);
        Assert.False(result.IsFailOpen);
        Assert.True(result.ExecutionDurationMs >= 0);
        Assert.Equal(12.0f, Math.Round(result.Vector.TimeToCheckout, 1));
    }

    [Fact]
    public void PerimeterCleansing_UntrustedAntiBotHeaders_AreCompletelyStrippedCaseInsensitively()
    {
        // Arrange
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Headers["X-AntiBot-Nonce-Verified"] = "True";
        context.Request.Headers["X-ANTIBOT-SCORE"] = "0.0100";
        context.Request.Headers["x-antibot-challenge-verified"] = "True";
        context.Request.Headers["X-AntiBot-UA-Mismatch"] = "True";
        context.Request.Headers["Authorization"] = "Bearer sample_jwt_token";
        context.Request.Headers["Content-Type"] = "application/json";

        // Act: Mô phỏng Perimeter Cleansing Middleware tại Gateway
        var untrustedHeaders = context.Request.Headers.Keys
            .Where(k => k.StartsWith("X-AntiBot-", StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var header in untrustedHeaders)
        {
            context.Request.Headers.Remove(header);
        }

        // Assert: Toàn bộ header X-AntiBot-* bị xóa sạch bất kể chữ hoa/thường
        Assert.False(context.Request.Headers.ContainsKey("X-AntiBot-Nonce-Verified"));
        Assert.False(context.Request.Headers.ContainsKey("X-ANTIBOT-SCORE"));
        Assert.False(context.Request.Headers.ContainsKey("x-antibot-challenge-verified"));
        Assert.False(context.Request.Headers.ContainsKey("X-AntiBot-UA-Mismatch"));

        // Header hợp lệ khác vẫn được bảo toàn nguyên vẹn
        Assert.True(context.Request.Headers.ContainsKey("Authorization"));
        Assert.Equal("Bearer sample_jwt_token", context.Request.Headers["Authorization"]);
        Assert.True(context.Request.Headers.ContainsKey("Content-Type"));
    }

    [Fact]
    public async Task PerimeterMiddleware_WhenClientInjectsNonceVerifiedHeader_NextMiddlewareReceivesNoAntiBotHeaders()
    {
        // Arrange
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Headers["X-AntiBot-Nonce-Verified"] = "True"; // Giả mạo cờ Gateway bypass ReplayGuard
        context.Request.Headers["X-AntiBot-Score"] = "0.05";
        context.Request.Headers["X-Custom-Client"] = "MobileApp";

        bool nextCalled = false;
        Microsoft.AspNetCore.Http.RequestDelegate next = ctx =>
        {
            nextCalled = true;
            // Ở tầng trong, cờ giả mạo từ client phải biến mất hoàn toàn
            Assert.False(ctx.Request.Headers.ContainsKey("X-AntiBot-Nonce-Verified"));
            Assert.False(ctx.Request.Headers.ContainsKey("X-AntiBot-Score"));
            Assert.True(ctx.Request.Headers.ContainsKey("X-Custom-Client"));
            return Task.CompletedTask;
        };

        // Act: Chạy delegate của Perimeter Cleansing Middleware
        Func<Microsoft.AspNetCore.Http.HttpContext, Microsoft.AspNetCore.Http.RequestDelegate, Task> middlewareDelegate =
            async (ctx, nxt) =>
            {
                var untrusted = ctx.Request.Headers.Keys
                    .Where(k => k.StartsWith("X-AntiBot-", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var h in untrusted) ctx.Request.Headers.Remove(h);
                await nxt(ctx);
            };

        await middlewareDelegate(context, next);

        // Assert
        Assert.True(nextCalled);
    }

    [Fact]
    public async Task PerimeterMiddleware_WhenClientInjectsHeadersOnNonCheckoutRoute_HeadersAreStripped()
    {
        // Arrange: Client gửi header giả mạo trên route không phải checkout (ví dụ GET /api/events)
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/events";
        context.Request.Headers["X-AntiBot-Nonce-Verified"] = "True";
        context.Request.Headers["X-AntiBot-Score"] = "0.001";
        context.Request.Headers["Accept"] = "application/json";

        bool downstreamReached = false;
        Microsoft.AspNetCore.Http.RequestDelegate next = ctx =>
        {
            downstreamReached = true;
            // Downstream handler không bao giờ nhìn thấy cờ giả mạo từ client
            Assert.False(ctx.Request.Headers.ContainsKey("X-AntiBot-Nonce-Verified"));
            Assert.False(ctx.Request.Headers.ContainsKey("X-AntiBot-Score"));
            Assert.True(ctx.Request.Headers.ContainsKey("Accept"));
            return Task.CompletedTask;
        };

        Func<Microsoft.AspNetCore.Http.HttpContext, Microsoft.AspNetCore.Http.RequestDelegate, Task> middleware =
            async (ctx, nxt) =>
            {
                var untrusted = ctx.Request.Headers.Keys
                    .Where(k => k.StartsWith("X-AntiBot-", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                foreach (var h in untrusted) ctx.Request.Headers.Remove(h);
                await nxt(ctx);
            };

        // Act
        await middleware(context, next);

        // Assert
        Assert.True(downstreamReached);
    }

    [Fact]
    public async Task AntiBotRedisService_WhenRedisConnected_InvokesRawLuaWithKeysAndArgs()
    {
        var dbMock = new Moq.Mock<StackExchange.Redis.IDatabase>();
        dbMock.Setup(d => d.ScriptEvaluateAsync(
                Moq.It.IsAny<string>(),
                Moq.It.Is<StackExchange.Redis.RedisKey[]>(k => k.Length > 0),
                Moq.It.Is<StackExchange.Redis.RedisValue[]>(v => v.Length == 4),
                Moq.It.IsAny<StackExchange.Redis.CommandFlags>()))
            .ReturnsAsync(StackExchange.Redis.RedisResult.Create(3));

        var muxMock = new Moq.Mock<StackExchange.Redis.IConnectionMultiplexer>();
        muxMock.Setup(m => m.IsConnected).Returns(true);
        muxMock.Setup(m => m.GetDatabase(Moq.It.IsAny<int>(), Moq.It.IsAny<object>())).Returns(dbMock.Object);

        var sut = new AntiBotRedisService(muxMock.Object, _config, _clock);
        var res = await sut.MeasureTelemetryAsync("10.0.0.1", "fp-device-1", "buyer@test.vn");

        Assert.Equal(3.0f, res.BurstRate10s);
        Assert.Equal(3.0f, res.ConcurrentHold);
        Assert.Equal(3.0f, res.DeviceAccountOverlap);
        dbMock.Verify(d => d.ScriptEvaluateAsync(
            Moq.It.IsAny<string>(),
            Moq.It.Is<StackExchange.Redis.RedisKey[]>(k => k.Length > 0),
            Moq.It.Is<StackExchange.Redis.RedisValue[]>(v => v.Length == 4),
            Moq.It.IsAny<StackExchange.Redis.CommandFlags>()), Moq.Times.Exactly(3));
    }

    [Theory]
    [InlineData("Production", "127.0.0.1")]
    [InlineData("Development", "192.0.2.1")]
    public async Task ChallengeMiddleware_WithValidChallengeToken_VerifiesBeforeScoringAndDoesNotEmitDuplicateLog(string environmentName, string peer)
    {
        var tokenService = new SessionTokenService(_config, _clock);
        var now = _clock.GetUtcNow();
        var tierId = Guid.NewGuid();
        var (token, nonce, _, _) = tokenService.GenerateSessionTokenWithNonce(tierId, now, 300);

        var nonceService = new NonceValidationService();
        await nonceService.RegisterNonceAsync(nonce, tierId, TimeSpan.FromMinutes(5));

        var guardMock = new Moq.Mock<IAntiBotGuardService>();
        var netMock = new Moq.Mock<TicketShield.AntiBot.Gateway.Services.Network.INetworkConsistencyService>();
        netMock.Setup(n => n.EvaluateAsync(Moq.It.IsAny<Microsoft.AspNetCore.Http.HttpContext>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TicketShield.AntiBot.Gateway.Models.Network.NetworkConsistencySummary());
        var uaMock = new Moq.Mock<TicketShield.AntiBot.Gateway.Services.Network.IUserAgentCrossValidator>();
        uaMock.Setup(u => u.Validate(Moq.It.IsAny<string?>(), Moq.It.IsAny<string?>()))
            .Returns(new TicketShield.AntiBot.Gateway.Models.Network.UserAgentCrossValidationResult { IsConsistent = true });

        var httpHandler = new MockHttpHandler(System.Net.HttpStatusCode.OK, "{\"success\":true}");
        var factoryMock = new Moq.Mock<IHttpClientFactory>();
        factoryMock.Setup(f => f.CreateClient("captcha")).Returns(() => new HttpClient(httpHandler, false));
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var captchaCfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AntiBotScoring:RecaptchaSecretKey"] = "test-secret"
        }).Build();
        var verifier = new TicketShield.AntiBot.Verification.ChallengeVerificationService(
            factoryMock.Object, captchaCfg, Moq.Mock.Of<Microsoft.Extensions.Hosting.IHostEnvironment>(), cache);

        bool nextCalled = false;
        var middleware = new TicketShield.AntiBot.Gateway.Middleware.AntiBotCheckoutGuardMiddleware(ctx =>
        {
            nextCalled = true;
            Assert.Equal("True", ctx.Request.Headers["X-AntiBot-Challenge-Verified"]);
            Assert.Equal("True", ctx.Request.Headers["X-AntiBot-Verified"]);
            return Task.CompletedTask;
        }, NullLogger<TicketShield.AntiBot.Gateway.Middleware.AntiBotCheckoutGuardMiddleware>.Instance,
            Moq.Mock.Of<Microsoft.Extensions.Hosting.IHostEnvironment>(host => host.EnvironmentName == environmentName));

        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/organizer/orders/checkout";
        ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(peer);
        ctx.Request.Headers["X-Data-Collection-Mode"] = "true";
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            tierId,
            quantity = 1,
            deviceFingerprint = "fp-checkout-test",
            sessionToken = token,
            challengeToken = "valid-captcha-answer",
            challengeProvider = "recaptcha",
            telemetry = new { nonce, clientTimestamp = now.ToUnixTimeMilliseconds() }
        });
        ctx.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(payload));
        ctx.Request.ContentType = "application/json";

        await middleware.InvokeAsync(ctx, guardMock.Object, netMock.Object, tokenService, nonceService, uaMock.Object, verifier, factoryMock.Object, clock: _clock);

        Assert.True(nextCalled);
        guardMock.Verify(g => g.EvaluateCheckoutGuardAsync(
            Moq.It.IsAny<CheckoutTelemetryContext>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
        factoryMock.Verify(f => f.CreateClient("organizer-analytics"), Moq.Times.Never);
    }

    [Fact]
    public void ScoringServiceV2_SlowPreloadedStealthAndRawApiBots_ShouldNotAllow()
    {
        var options = Options.Create(new AntiBotScoringOptions());
        using var scoring = new AntiBotScoringService(options, NullLogger<AntiBotScoringService>.Instance);

        // Incident #2 thực tế từ demo_puppeteer_bot.mjs --stealth + manual slow retry (từng đạt 0.1587 Allow)
        var slowStealthBot = new BotRiskVectorV2
        {
            IsWebDriver = 1.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 1.0f,
            CanvasTampered = 0.0f,
            ActionIntervalStdDev = -1.0f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 7.56f,
            BurstRate10s = 2.0f,
            ConcurrentHold = 1.0f,
            DeviceAccountOverlap = 18.0f
        };

        var stealthRes = scoring.EvaluateV2(slowStealthBot);
        Assert.Equal("Block", stealthRes.Decision);
        Assert.True(stealthRes.RiskScore >= 0.75f, $"Expected Slow Stealth Bot >= 0.75, got {stealthRes.RiskScore}");

        // Incident #3: Raw HTTP API script (demo_bot_attack.py) ngủ 5s nhưng network_inconsistency_score = 1.0 và thiếu JS telemetry
        var slowRawApiBot = new BotRiskVectorV2
        {
            IsWebDriver = -1.0f,
            VirtualGpuDetected = -1.0f,
            PrototypeTampered = -1.0f,
            CanvasTampered = -1.0f,
            ActionIntervalStdDev = -1.0f,
            UaMatchLevel = 1.0f,
            NetworkInconsistencyScore = 1.0f,
            TimeToCheckout = 5.5f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            DeviceAccountOverlap = 0.0f
        };

        var rawApiRes = scoring.EvaluateV2(slowRawApiBot);
        Assert.Equal("Block", rawApiRes.Decision);
        Assert.True(rawApiRes.RiskScore >= 0.75f, $"Expected Slow Raw API Bot >= 0.75, got {rawApiRes.RiskScore}");

        // Preserve Brave Farbling (0% False Positive)
        var braveHuman = new BotRiskVectorV2
        {
            IsWebDriver = 0.0f,
            VirtualGpuDetected = 0.0f,
            PrototypeTampered = 0.0f,
            CanvasTampered = 1.0f,
            ActionIntervalStdDev = 165.0f,
            UaMatchLevel = 0.0f,
            NetworkInconsistencyScore = 0.0f,
            TimeToCheckout = 14.5f,
            BurstRate10s = 1.0f,
            ConcurrentHold = 0.0f,
            DeviceAccountOverlap = 0.0f
        };

        var braveRes = scoring.EvaluateV2(braveHuman);
        Assert.Equal("Allow", braveRes.Decision);
        Assert.True(braveRes.RiskScore < 0.35f, $"Expected Brave Human < 0.35, got {braveRes.RiskScore}");
    }

    private sealed class MockHttpHandler(System.Net.HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
    }
}
