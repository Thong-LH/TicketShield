using TicketShield.AntiBot.Verification;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MockOrganizer.API.AntiBotScoring;
using MockOrganizer.API.Controllers;
using MockOrganizer.API.Data;
using MockOrganizer.API.Entities;
using MockOrganizer.API.Models;
using MockOrganizer.API.Services;
using Moq;
using Xunit;

namespace TicketShield.UnitTests.Services;

public sealed class OrdersControllerTelemetryTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly OrganizerDbContext _db;
    private readonly ISessionTokenService _sessionTokenService;
    private readonly IRedisSlidingWindowService _slidingWindow;
    private readonly IServerTransactionTelemetryService _telemetryService;
    private readonly OrdersController _controller;

    public OrdersControllerTelemetryTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<OrganizerDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new OrganizerDbContext(options);
        _db.Database.EnsureCreated();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SessionToken:SecretKey"] = "SecretKey_OrdersController_Telemetry_Test_Key!"
            })
            .Build();

        _sessionTokenService = new SessionTokenService(config);
        _slidingWindow = new RedisSlidingWindowService();
        _telemetryService = new ServerTransactionTelemetryService(_db, _sessionTokenService, _slidingWindow);

        _controller = new OrdersController(
            _db,
            _telemetryService,
            _sessionTokenService,
            new ReplayGuardService(_sessionTokenService),
            NullLogger<OrdersController>.Instance,
            _slidingWindow,
            resaleOptions: new MockOrganizer.API.Resale.ResaleOptions { MaxTicketsPerAccountPerEvent = 20 }
        );
    }

    [Theory]
    [InlineData(true, 5, 200, 10)]
    [InlineData(false, 5, 403, 0)]
    [InlineData(true, 4, 409, 0)]
    public async Task Cart_RedeemsOneCaptcha_AndCommitsAllTiersTogether(
        bool verified, int secondStock, int expectedStatus, int expectedTickets)
    {
        var first = new TicketTier { EventId = "concert", TierName = "VIP", Price = 10, AvailableQuantity = 5 };
        var second = new TicketTier { EventId = "concert", TierName = "GA", Price = 8, AvailableQuantity = secondStock };
        _db.TicketTiers.AddRange(first, second);
        await _db.SaveChangesAsync();

        var gatewayGuardMock = new Mock<TicketShield.AntiBot.Gateway.Services.IAntiBotGuardService>();
        gatewayGuardMock.Setup(g => g.EvaluateCheckoutGuardAsync(
                It.IsAny<TicketShield.AntiBot.Gateway.Models.CheckoutTelemetryContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TicketShield.AntiBot.Gateway.Models.AntiBotGuardResult
            {
                Decision = TicketShield.AntiBot.Gateway.Models.AntiBotDecision.Challenge,
                RiskScore = 0.55f,
                Reason = "test"
            });

        var handler = new CaptchaResponseHandler(verified);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("captcha")).Returns(() => new HttpClient(handler, false));
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var captchaConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["AntiBotScoring:RecaptchaSecretKey"] = "test-only"
        }).Build();
        var verifier = new TicketShield.AntiBot.Verification.ChallengeVerificationService(
            clients.Object, captchaConfig, Mock.Of<Microsoft.Extensions.Hosting.IHostEnvironment>(), cache);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SessionToken:SecretKey"] = "SecretKey_OrdersController_Telemetry_Test_Key!"
        }).Build();
        var gatewayTokens = new TicketShield.AntiBot.Gateway.Services.SessionTokenService(config);
        var nonceService = new TicketShield.AntiBot.Gateway.Services.NonceValidationService();
        var netMock = new Mock<TicketShield.AntiBot.Gateway.Services.Network.INetworkConsistencyService>();
        netMock.Setup(n => n.EvaluateAsync(It.IsAny<Microsoft.AspNetCore.Http.HttpContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TicketShield.AntiBot.Gateway.Models.Network.NetworkConsistencySummary());
        var uaMock = new Mock<TicketShield.AntiBot.Gateway.Services.Network.IUserAgentCrossValidator>();
        uaMock.Setup(u => u.Validate(It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(new TicketShield.AntiBot.Gateway.Models.Network.UserAgentCrossValidationResult { IsConsistent = true });

        var controller = new OrdersController(
            _db, _telemetryService, _sessionTokenService,
            new ReplayGuardService(_sessionTokenService),
            NullLogger<OrdersController>.Instance,
            resaleOptions: new MockOrganizer.API.Resale.ResaleOptions { MaxTicketsPerAccountPerEvent = 20 });

        async Task<(int StatusCode, string Body)> SendCartThroughGatewayAsync(string? answer)
        {
            var now = DateTimeOffset.UtcNow;
            var a = gatewayTokens.GenerateSessionTokenWithNonce(first.Id, now);
            var b = _sessionTokenService.GenerateSessionTokenWithNonce(second.Id, now);
            await nonceService.RegisterNonceAsync(a.Nonce, first.Id, TimeSpan.FromMinutes(5));

            var req = new CheckoutRequest
            {
                DeviceFingerprint = "fp-checkout-test",
                TierId = first.Id,
                Quantity = 5,
                SessionToken = a.Token,
                BuyerEmail = "cart@example.invalid",
                Telemetry = new ClientTelemetryDto { Nonce = a.Nonce, ClientTimestamp = now.ToUnixTimeMilliseconds() },
                AdditionalItems = [new(second.Id, 5, b.Token)],
                ChallengeToken = answer,
                ChallengeProvider = "recaptcha"
            };

            var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/api/organizer/orders/checkout/cart";
            var json = System.Text.Json.JsonSerializer.Serialize(req, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase });
            ctx.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
            ctx.Request.ContentType = "application/json";
            ctx.Response.Body = new MemoryStream();

            var mw = new TicketShield.AntiBot.Gateway.Middleware.AntiBotCheckoutGuardMiddleware(async httpCtx =>
            {
                controller.ControllerContext = new ControllerContext { HttpContext = httpCtx };
                var res = await controller.Checkout(req, default);
                if (res is ObjectResult obj) httpCtx.Response.StatusCode = obj.StatusCode ?? 200;
                else if (res is StatusCodeResult sc) httpCtx.Response.StatusCode = sc.StatusCode;
            }, NullLogger<TicketShield.AntiBot.Gateway.Middleware.AntiBotCheckoutGuardMiddleware>.Instance);

            await mw.InvokeAsync(ctx, gatewayGuardMock.Object, netMock.Object, gatewayTokens, nonceService, uaMock.Object, challengeVerifier: verifier);
            ctx.Response.Body.Position = 0;
            var respBody = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            return (ctx.Response.StatusCode, respBody);
        }

        var (challengeStatus, challengeBody) = await SendCartThroughGatewayAsync(null);
        Assert.True(challengeStatus == 403, $"Expected 403 on first attempt, got {challengeStatus}: {challengeBody}");
        Assert.Equal(0, handler.Calls);
        Assert.Empty(await _db.MockTickets.ToListAsync());

        var (finalStatus, finalBody) = await SendCartThroughGatewayAsync("widget-answer");
        Assert.True(finalStatus == expectedStatus, $"Expected {expectedStatus}, got {finalStatus}: {finalBody}");
        Assert.Equal(1, handler.Calls);
        _db.ChangeTracker.Clear();
        Assert.Equal(expectedTickets, await _db.MockTickets.CountAsync());
        Assert.Equal(5 + secondStock - expectedTickets, await _db.TicketTiers.SumAsync(t => t.AvailableQuantity));
        Assert.Equal(expectedTickets == 0 ? 0 : 2, await _db.MockOrders.CountAsync());
    }

    private sealed class CaptchaResponseHandler(bool success) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) {
                Content = System.Net.Http.Json.JsonContent.Create(new { success })
            });
        }
    }
    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Checkout_UpdatesSlidingWindowHold_AndFeedsIntoNextCheckoutTelemetry()
    {
        // 1. Chuẩn bị TicketTier có sẵn 100 vé
        var tier = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = "ev-test-101",
            TierName = "VIP Standing",
            Price = 1_500_000,
            TotalQuantity = 100,
            AvailableQuantity = 100
        };
        _db.TicketTiers.Add(tier);
        await _db.SaveChangesAsync();

        var buyerEmail = "flashsale_buyer@ticketshield.vn";
        var token = _sessionTokenService.GenerateSessionToken(tier.Id);

        // 2. Lần Checkout đầu tiên: Buyer chưa giữ vé nào (concurrent_hold = 0)
        var req1 = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = tier.Id,
            Quantity = 2,
            BuyerEmail = buyerEmail,
            SessionToken = token
        };

        var result1 = await _controller.Checkout(req1, CancellationToken.None);
        var okResult1 = Assert.IsType<OkObjectResult>(result1);
        var doc1 = System.Text.Json.JsonSerializer.SerializeToElement(okResult1.Value!);

        Assert.Equal(0, doc1.GetProperty("telemetry").GetProperty("concurrentHoldCount").GetInt32());

        // Kiểm tra sau lần 1, Redis sliding window store đã ghi nhận 2 vé đang giữ
        var holdAfterReq1 = await _slidingWindow.GetConcurrentHoldAsync(buyerEmail);
        Assert.Equal(2, holdAfterReq1);

        // 3. Lần Checkout thứ hai: Buyer tiếp tục checkout 3 vé
        var req2 = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = tier.Id,
            Quantity = 3,
            BuyerEmail = buyerEmail,
            SessionToken = token
        };

        var result2 = await _controller.Checkout(req2, CancellationToken.None);
        var okResult2 = Assert.IsType<OkObjectResult>(result2);
        var doc2 = System.Text.Json.JsonSerializer.SerializeToElement(okResult2.Value!);

        // Telemetry lần này PHẢI đọc được concurrentHoldCount = 2 từ sliding window store!
        Assert.Equal(2, doc2.GetProperty("telemetry").GetProperty("concurrentHoldCount").GetInt32());

        // Sau lần 2, store phải tăng lũy tiến lên 5 vé đang giữ
        var holdAfterReq2 = await _slidingWindow.GetConcurrentHoldAsync(buyerEmail);
        Assert.Equal(5, holdAfterReq2);
    }

    [Fact]
    public async Task Checkout_WhenRequireGatewayVerificationEnabled_AndHeaderMissing_Returns403()
    {
        var controller = new OrdersController(
            _db,
            _telemetryService,
            _sessionTokenService,
            new ReplayGuardService(_sessionTokenService),
            NullLogger<OrdersController>.Instance,
            _slidingWindow,
            antiBotOptions: Microsoft.Extensions.Options.Options.Create(new MockOrganizer.API.AntiBotScoring.AntiBotScoringOptions
            {
                RequireGatewayVerification = true
            }));
        controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };

        var tier = new TicketTier { EventId = "ev-direct", TierName = "VIP", Price = 100_000, TotalQuantity = 10, AvailableQuantity = 10 };
        _db.TicketTiers.Add(tier);
        await _db.SaveChangesAsync();

        var token = _sessionTokenService.GenerateSessionToken(tier.Id);
        var result = await controller.Checkout(new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = tier.Id,
            Quantity = 1,
            BuyerEmail = "direct@test.vn",
            SessionToken = token
        }, CancellationToken.None);

        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(403, obj.StatusCode);
    }

    [Fact]
    public async Task Checkout_WhenChallengeVerificationUnavailable_Returns503WithoutRecordingViolation()
    {
        var trackerMock = new Mock<IAntiBotViolationTracker>();
        trackerMock.Setup(t => t.GetViolationStatusAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ViolationStatus { Score = 0, CooldownSeconds = 0, IsHardCutoff = false, RetryAfterSeconds = 0 });

        var controller = new OrdersController(
            _db,
            _telemetryService,
            _sessionTokenService,
            new ReplayGuardService(_sessionTokenService),
            NullLogger<OrdersController>.Instance,
            _slidingWindow,
            violationTracker: trackerMock.Object);
        controller.ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() };

        var tier = new TicketTier { EventId = "ev-503", TierName = "GA", Price = 100_000, TotalQuantity = 10, AvailableQuantity = 10 };
        _db.TicketTiers.Add(tier);
        await _db.SaveChangesAsync();

        var token = _sessionTokenService.GenerateSessionToken(tier.Id);
        var result = await controller.Checkout(new CheckoutRequest
        {
            TierId = tier.Id,
            Quantity = 1,
            BuyerEmail = "buyer503@test.vn",
            DeviceFingerprint = "fp-503",
            SessionToken = token,
            ChallengeToken = "some-token",
            ChallengeProvider = "recaptcha"
        }, CancellationToken.None);

        var obj = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(503, obj.StatusCode);
        trackerMock.Verify(t => t.RecordViolationAsync(
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
