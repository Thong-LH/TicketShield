using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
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
using StackExchange.Redis;
using TicketShield.AntiBot.Gateway.Middleware;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Models.Network;
using TicketShield.AntiBot.Gateway.Services;
using TicketShield.AntiBot.Gateway.Services.Network;
using Xunit;
using ClientTelemetryDto = MockOrganizer.API.Models.ClientTelemetryDto;

namespace TicketShield.UnitTests.Services;

/// <summary>
/// Fixture mô phỏng Redis dùng chung (ts:nonce:*) giữa Gateway và Backend.
/// Hỗ trợ cả 2 kịch bản Lua Script: PreparedConsumeScript (Gateway) và ClaimLuaScript (Backend).
/// </summary>
public sealed class SharedRedisMockFixture
{
    public ConcurrentDictionary<string, (string Value, long ExpiryEpochMs)> Store { get; } = new();
    public bool IsConnected { get; set; } = true;
    public bool ThrowOnScriptEvaluate { get; set; } = false;
    public bool ThrowAfterConsume { get; set; } = false;

    public Mock<IConnectionMultiplexer> MultiplexerMock { get; }
    public Mock<IDatabase> DatabaseMock { get; }

    public SharedRedisMockFixture(TimeProvider clock)
    {
        DatabaseMock = new Mock<IDatabase>();
        MultiplexerMock = new Mock<IConnectionMultiplexer>();

        MultiplexerMock.Setup(m => m.IsConnected).Returns(() => IsConnected);
        MultiplexerMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(DatabaseMock.Object);

        // Setup StringSetAsync (5 params)
        DatabaseMock.Setup(db => db.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<When>(),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, RedisValue val, TimeSpan? exp, When when, CommandFlags flags) =>
            {
                if (!IsConnected) throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Disconnected");
                var k = (string)key!;
                var v = (string)val!;
                var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                var expMs = exp.HasValue ? now + (long)exp.Value.TotalMilliseconds : long.MaxValue;

                if (when == When.NotExists)
                {
                    if (Store.TryGetValue(k, out var existing) && existing.ExpiryEpochMs > now)
                        return false;
                    Store[k] = ("consumed", expMs);
                    return true;
                }

                Store[k] = (v, expMs);
                return true;
            });

        // Setup StringSetAsync (6 params)
        DatabaseMock.Setup(db => db.StringSetAsync(
                It.IsAny<RedisKey>(),
                It.IsAny<RedisValue>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<bool>(),
                It.IsAny<When>(),
                It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, RedisValue val, TimeSpan? exp, bool keepTtl, When when, CommandFlags flags) =>
            {
                if (!IsConnected) throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Disconnected");
                var k = (string)key!;
                var v = (string)val!;
                var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                var expMs = exp.HasValue ? now + (long)exp.Value.TotalMilliseconds : long.MaxValue;

                if (when == When.NotExists)
                {
                    if (Store.TryGetValue(k, out var existing) && existing.ExpiryEpochMs > now)
                        return false;
                    Store[k] = ("consumed", expMs);
                    return true;
                }

                Store[k] = (v, expMs);
                return true;
            });

        // Setup KeyDeleteAsync
        DatabaseMock.Setup(db => db.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, CommandFlags flags) =>
            {
                if (!IsConnected) throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Disconnected");
                return Store.TryRemove((string)key!, out _);
            });

        // Setup ScriptEvaluateAsync cho Gateway (LuaScript - PreparedConsumeScript)
        DatabaseMock.Setup(db => db.ScriptEvaluateAsync(
                It.IsAny<LuaScript>(),
                It.IsAny<object>(),
                It.IsAny<CommandFlags>()))
            .Returns<LuaScript, object, CommandFlags>((script, parameters, flags) =>
            {
                if (!IsConnected) throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Disconnected");
                if (ThrowOnScriptEvaluate) throw new RedisTimeoutException("Redis timeout executing script", CommandStatus.Unknown);

                var type = parameters.GetType();
                var keyVal = (RedisKey)type.GetProperty("key")!.GetValue(parameters)!;
                var expectedTier = (string)type.GetProperty("expectedTier")!.GetValue(parameters)!;
                var consumedTtl = (int)type.GetProperty("consumedTtl")!.GetValue(parameters)!;

                var k = (string)keyVal!;
                var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                var expMs = now + (consumedTtl * 1000L);

                if (!Store.TryGetValue(k, out var entry) || entry.ExpiryEpochMs <= now)
                {
                    return Task.FromResult(RedisResult.Create(0));
                }

                if (entry.Value == "consumed")
                {
                    return Task.FromResult(RedisResult.Create(1));
                }

                if (entry.Value.StartsWith("issued:") || entry.Value == "issued")
                {
                    if (entry.Value.StartsWith("issued:"))
                    {
                        var savedTier = entry.Value.Substring(7);
                        if (!string.IsNullOrEmpty(expectedTier) && !string.IsNullOrEmpty(savedTier) && savedTier != expectedTier)
                        {
                            return Task.FromResult(RedisResult.Create(2));
                        }
                    }

                    // Ghi nhận "consumed" vào store thành công
                    Store[k] = ("consumed", expMs);

                    // Mô phỏng trường hợp biên: Ghi Redis thành công nhưng network timeout lúc trả kết quả
                    if (ThrowAfterConsume)
                    {
                        throw new RedisTimeoutException("Redis response timeout after consume", CommandStatus.Unknown);
                    }

                    return Task.FromResult(RedisResult.Create(3));
                }

                return Task.FromResult(RedisResult.Create(0));
            });

        // Setup ScriptEvaluateAsync cho Backend (ClaimLuaScript)
        DatabaseMock.Setup(db => db.ScriptEvaluateAsync(
                It.IsAny<string>(),
                It.IsAny<RedisKey[]>(),
                It.IsAny<RedisValue[]>(),
                It.IsAny<CommandFlags>()))
            .Returns<string, RedisKey[], RedisValue[], CommandFlags>((rawScript, keys, values, flags) =>
            {
                if (!IsConnected) throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "Disconnected");
                if (ThrowOnScriptEvaluate) throw new RedisTimeoutException("Redis timeout executing multi-claim script", CommandStatus.Unknown);

                var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
                var ttlSec = values != null && values.Length > 0 ? (int)values[0] : 600;
                var expMs = now + (ttlSec * 1000L);

                // 1. Kiểm tra tất cả keys trước
                foreach (var k in keys)
                {
                    var keyStr = (string)k!;
                    if (Store.TryGetValue(keyStr, out var entry) && entry.ExpiryEpochMs > now
                        && !(rawScript.Contains("'issued'") && entry.Value.StartsWith("issued")))
                    {
                        return Task.FromResult(RedisResult.Create(1)); // Replay/conflict
                    }
                }

                // 2. Ghi nhận tất cả keys
                foreach (var k in keys)
                {
                    var keyStr = (string)k!;
                    Store[keyStr] = ("consumed", expMs);
                }

                return Task.FromResult(RedisResult.Create(0)); // Success
            });
    }
}

/// <summary>
/// Test Tích hợp Phân tầng: Gateway Perimeter Defense -> Backend Upstream (MockOrganizer).
/// Kiểm thử đồng bộ Nonce dùng chung (ts:nonce:), chống Replay 2 tầng với Redis chia sẻ thật.
/// </summary>
public sealed class GatewayToBackendIntegrationTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly OrganizerDbContext _db;
    private readonly MutableTimeProvider _clock;
    private readonly MockOrganizer.API.Services.SessionTokenService _backendTokens;
    private readonly TicketShield.AntiBot.Gateway.Services.SessionTokenService _gatewayTokens;
    private readonly SharedRedisMockFixture _redisFixture;
    private readonly NonceValidationService _nonceService;
    private readonly ReplayGuardService _replayGuardService;
    private readonly OrdersController _ordersController;
    private readonly TicketTier _ga;
    private readonly TicketTier _vip;
    private readonly string _secretKey = "Shared_Test_SecretKey_For_Gateway_And_Backend_2026!";

    public GatewayToBackendIntegrationTests()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();
        _db = new OrganizerDbContext(new DbContextOptionsBuilder<OrganizerDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        _ga = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = "ev-integ-1",
            TierName = "GA Regular",
            Price = 250_000,
            TotalQuantity = 100,
            AvailableQuantity = 100
        };
        _vip = new TicketTier
        {
            Id = Guid.NewGuid(),
            EventId = "ev-integ-1",
            TierName = "VIP Zone",
            Price = 750_000,
            TotalQuantity = 50,
            AvailableQuantity = 50
        };
        _db.TicketTiers.AddRange(_ga, _vip);
        _db.SaveChanges();

        _clock = new MutableTimeProvider(DateTimeOffset.UtcNow);

        var gatewayConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SessionToken:SecretKey"] = _secretKey,
                ["Redis:InstanceName"] = "ts:gw:" // Gateway InstanceName là ts:gw:
            })
            .Build();

        var backendConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SessionToken:SecretKey"] = _secretKey,
                ["Redis:InstanceName"] = "ts:" // Backend InstanceName là ts:, dùng chung ts:nonce:
            })
            .Build();

        _backendTokens = new MockOrganizer.API.Services.SessionTokenService(backendConfig, _clock);
        _gatewayTokens = new TicketShield.AntiBot.Gateway.Services.SessionTokenService(gatewayConfig, _clock);

        // Cả Gateway và Backend cùng trỏ vào MỘT Redis chung duy nhất
        _redisFixture = new SharedRedisMockFixture(_clock);
        _nonceService = new NonceValidationService(_redisFixture.MultiplexerMock.Object, gatewayConfig, _clock, NullLogger<NonceValidationService>.Instance);
        _replayGuardService = new ReplayGuardService(_backendTokens, _redisFixture.MultiplexerMock.Object, backendConfig, _clock, NullLogger<ReplayGuardService>.Instance);

        var telemetryService = new Mock<IServerTransactionTelemetryService>();
        telemetryService.Setup(t => t.MeasureAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTransactionTelemetryResult(10.0, 0, DateTimeOffset.UtcNow.AddSeconds(-10), DateTimeOffset.UtcNow, 0.2, true));

        _ordersController = new OrdersController(
            _db,
            telemetryService.Object,
            _backendTokens,
            _replayGuardService,
            NullLogger<OrdersController>.Instance,
            clock: _clock
        );
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private string CraftSessionTokenWithCustomNonce(Guid tierId, string nonce, DateTimeOffset now)
    {
        var epochMs = now.ToUnixTimeMilliseconds();
        var sessionId = Guid.NewGuid();
        var payload = $"{sessionId:N}:{tierId:D}:{epochMs}:{nonce}:{epochMs}:0";
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var payloadB64 = Convert.ToBase64String(payloadBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_secretKey));
        var sigBytes = hmac.ComputeHash(payloadBytes);
        var sigB64 = Convert.ToBase64String(sigBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{payloadB64}.{sigB64}";
    }

    private async Task<HttpContext> ExecuteThroughGatewayAsync(CheckoutRequest request, bool isCart = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = isCart ? "/api/organizer/orders/checkout/cart" : "/api/organizer/orders/checkout";

        var json = JsonSerializer.Serialize(request, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var bodyBytes = Encoding.UTF8.GetBytes(json);
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentType = "application/json";

        RequestDelegate forwardToBackend = async ctx =>
        {
            _ordersController.ControllerContext = new ControllerContext { HttpContext = ctx };
            var result = await _ordersController.Checkout(request, CancellationToken.None);
            if (result is ObjectResult obj)
            {
                ctx.Response.StatusCode = obj.StatusCode ?? 200;
            }
            else if (result is StatusCodeResult sc)
            {
                ctx.Response.StatusCode = sc.StatusCode;
            }
        };

        var middleware = new AntiBotCheckoutGuardMiddleware(forwardToBackend, NullLogger<AntiBotCheckoutGuardMiddleware>.Instance);

        var guardServiceMock = new Mock<TicketShield.AntiBot.Gateway.Services.IAntiBotGuardService>();
        guardServiceMock.Setup(g => g.EvaluateCheckoutGuardAsync(It.IsAny<CheckoutTelemetryContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TicketShield.AntiBot.Gateway.Models.AntiBotGuardResult
            {
                Decision = TicketShield.AntiBot.Gateway.Models.AntiBotDecision.Allow,
                RiskScore = 0.05f
            });

        var netMock = new Mock<INetworkConsistencyService>();
        netMock.Setup(n => n.EvaluateAsync(It.IsAny<HttpContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NetworkConsistencySummary { OverallInconsistencyScore = 0.0f });

        var uaMock = new Mock<IUserAgentCrossValidator>();
        uaMock.Setup(u => u.Validate(It.IsAny<string?>(), It.IsAny<string?>()))
            .Returns(new UserAgentCrossValidationResult { IsConsistent = true });

        // Perimeter stripping
        var untrusted = context.Request.Headers.Keys
            .Where(k => k.StartsWith("X-AntiBot-", StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var h in untrusted) context.Request.Headers.Remove(h);

        await middleware.InvokeAsync(
            context,
            guardServiceMock.Object,
            netMock.Object,
            _gatewayTokens,
            _nonceService,
            uaMock.Object
        );

        return context;
    }

    [Fact]
    public async Task Checkout_FirstAttempt_ThroughGatewayToBackend_Success200()
    {
        // Kịch bản 1: Checkout hợp lệ qua Gateway -> Gateway claim rootNonce -> Backend tin cậy cờ -> 200 OK
        var now = _clock.GetUtcNow();
        var (token, nonce, issuedAt, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);

        // Đăng ký nonce vào shared Redis store
        await _nonceService.RegisterNonceAsync(nonce, _ga.Id, TimeSpan.FromMinutes(10));

        var request = new CheckoutRequest
        {
            TierId = _ga.Id,
            Quantity = 2,
            BuyerEmail = "valid_user@test.vn",
            SessionToken = token,
            DeviceFingerprint = "fp-device-valid",
            Telemetry = new ClientTelemetryDto
            {
                Nonce = nonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds(),
                IsWebdriver = 0
            }
        };

        var context = await ExecuteThroughGatewayAsync(request);

        // Assert: 200 OK
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        // Tồn kho bị trừ đúng 2 vé
        var gaAvailable = _db.TicketTiers.AsNoTracking().Single(t => t.Id == _ga.Id).AvailableQuantity;
        Assert.Equal(98, gaAvailable);

        // Nonce trong Redis chung đã chuyển sang trạng thái "consumed"
        var redisKey = $"ts:nonce:{nonce}";
        Assert.True(_redisFixture.Store.ContainsKey(redisKey));
        Assert.Equal("consumed", _redisFixture.Store[redisKey].Value);
    }

    [Fact]
    public async Task Checkout_ReplayAttempt_ThroughGateway_BlockedWith429Replay()
    {
        // Kịch bản 2: Gửi lại y hệt request sau khi đã thành công -> Gateway chặn ngay với HTTP 429
        var now = _clock.GetUtcNow();
        var (token, nonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);
        await _nonceService.RegisterNonceAsync(nonce, _ga.Id, TimeSpan.FromMinutes(10));

        var request = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "replay_user@test.vn",
            SessionToken = token,
            Telemetry = new ClientTelemetryDto
            {
                Nonce = nonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds()
            }
        };

        // Lần 1 thành công
        var firstCtx = await ExecuteThroughGatewayAsync(request);
        Assert.Equal(StatusCodes.Status200OK, firstCtx.Response.StatusCode);

        // Lần 2 gửi lại y hệt
        var replayCtx = await ExecuteThroughGatewayAsync(request);

        // Assert: Gateway chặn đứng, trả về 429 ReplayBlocked
        Assert.Equal(StatusCodes.Status429TooManyRequests, replayCtx.Response.StatusCode);
        // Tồn kho không bị trừ thêm
        Assert.Equal(99, _db.TicketTiers.AsNoTracking().Single(t => t.Id == _ga.Id).AvailableQuantity);
    }

    [Fact]
    public async Task Checkout_DirectBypassAttempt_BlockedByBackend409Replay()
    {
        // Kịch bản 3: Kẻ tấn công lấy Nonce đã tiêu thụ bởi Gateway, bắn thẳng vào Backend
        var now = _clock.GetUtcNow();
        var (token, nonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);
        await _nonceService.RegisterNonceAsync(nonce, _ga.Id, TimeSpan.FromMinutes(10));

        var request = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "attacker@test.vn",
            SessionToken = token,
            Telemetry = new ClientTelemetryDto
            {
                Nonce = nonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds()
            }
        };

        // Lần 1 qua Gateway thành công
        await ExecuteThroughGatewayAsync(request);

        // Lần 2 attacker bắn thẳng vào Backend (không có header X-AntiBot-Nonce-Verified)
        _ordersController.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var directResult = await _ordersController.Checkout(request, CancellationToken.None);

        // Assert: Backend tự kích hoạt ReplayGuard trên Redis chung, phát hiện nonce đã "consumed" -> 409 REPLAY
        var conflict = Assert.IsType<ConflictObjectResult>(directResult);
        var doc = JsonSerializer.SerializeToElement(conflict.Value!);
        Assert.Equal(ReplayRejectionCodes.Replay, doc.GetProperty("code").GetString());
    }

    [Fact]
    public async Task CartCheckout_ThroughGateway_ClaimsAdditionalLineNoncesInSharedRedis_Success200()
    {
        // Kịch bản 4: Giỏ hàng nhiều vé (Root GA + Additional VIP)
        var now = _clock.GetUtcNow();
        var (rootToken, rootNonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);
        var (vipToken, vipNonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_vip.Id, now, 300);

        await _nonceService.RegisterNonceAsync(rootNonce, _ga.Id, TimeSpan.FromMinutes(10));
        var request = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "cart_user@test.vn",
            SessionToken = rootToken,
            AdditionalItems = new List<CheckoutLine>
            {
                new CheckoutLine(_vip.Id, 2, vipToken)
            },
            Telemetry = new ClientTelemetryDto
            {
                Nonce = rootNonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds()
            }
        };

        var context = await ExecuteThroughGatewayAsync(request, isCart: true);

        // Assert: 200 OK
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        // Tồn kho cả 2 hạng vé đều bị trừ
        Assert.Equal(99, _db.TicketTiers.AsNoTracking().Single(t => t.Id == _ga.Id).AvailableQuantity);
        Assert.Equal(48, _db.TicketTiers.AsNoTracking().Single(t => t.Id == _vip.Id).AvailableQuantity);

        // Cả 2 Nonce đều đã bị đánh dấu "consumed" trong Redis dùng chung!
        Assert.Equal("consumed", _redisFixture.Store[$"ts:nonce:{rootNonce}"].Value);
        Assert.Equal("consumed", _redisFixture.Store[$"ts:nonce:{vipNonce}"].Value);
    }

    [Fact]
    public async Task CartCheckout_WhenGatewayIssuedEverySession_AcceptsOnceAndBlocksReuse()
    {
        // Trên VPS mọi phiên đều do Gateway cấp, nên nonce của dòng vé phụ đã nằm sẵn trong Redis ở dạng 'issued'.
        var now = _clock.GetUtcNow();
        async Task<(string Token, string Nonce)> Issue(Guid tierId)
        {
            var (token, nonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(tierId, now, 300);
            await _nonceService.RegisterNonceAsync(nonce, tierId, TimeSpan.FromMinutes(5));
            return (token, nonce);
        }
        CheckoutRequest Cart((string Token, string Nonce) root, (string Token, string Nonce) line) => new()
        {
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "cart_user@test.vn",
            DeviceFingerprint = "fp-cart",
            SessionToken = root.Token,
            AdditionalItems = [new CheckoutLine(_vip.Id, 2, line.Token)],
            Telemetry = new ClientTelemetryDto { Nonce = root.Nonce, ClientTimestamp = now.ToUnixTimeMilliseconds() }
        };
        var vip = await Issue(_vip.Id);

        var first = await ExecuteThroughGatewayAsync(Cart(await Issue(_ga.Id), vip), isCart: true);
        var reused = await ExecuteThroughGatewayAsync(Cart(await Issue(_ga.Id), vip), isCart: true);

        Assert.Equal(StatusCodes.Status200OK, first.Response.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, reused.Response.StatusCode);
        Assert.Equal("consumed", _redisFixture.Store[$"ts:nonce:{vip.Nonce}"].Value);
        Assert.Equal(48, _db.TicketTiers.AsNoTracking().Single(t => t.Id == _vip.Id).AvailableQuantity);
    }

    [Fact]
    public async Task CartCheckout_DuplicateNonceInSameCart_Blocked409DuplicateNonce()
    {
        // Kịch bản 5: Hai dòng vé riêng biệt (GA và VIP) bị kẻ tấn công cố tình gán chung 1 Nonce
        var now = _clock.GetUtcNow();
        var (gaToken, sharedNonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);
        // Token VIP hợp lệ về HMAC và TierId, nhưng mang cùng Nonce với dòng GA
        var vipTokenSameNonce = CraftSessionTokenWithCustomNonce(_vip.Id, sharedNonce, now);

        var request = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "dup_nonce@test.vn",
            SessionToken = gaToken,
            AdditionalItems = new List<CheckoutLine>
            {
                new CheckoutLine(_vip.Id, 1, vipTokenSameNonce)
            },
            Telemetry = new ClientTelemetryDto
            {
                Nonce = sharedNonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds()
            }
        };

        _ordersController.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        _ordersController.HttpContext.Request.Path = "/api/organizer/orders/checkout/cart";

        var result = await _ordersController.Checkout(request, CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var doc = JsonSerializer.SerializeToElement(conflict.Value!);
        Assert.Equal(ReplayRejectionCodes.DuplicateNonce, doc.GetProperty("code").GetString());
    }

    [Fact]
    public async Task CartCheckout_TamperedLineToken_BlockedBeforeTouchingRedis()
    {
        // Kịch bản 6: Kẻ tấn công gửi line token giả mạo chữ ký -> Bị chặn ngay từ tầng HMAC trước khi gọi Redis
        var now = _clock.GetUtcNow();
        var (validToken, rootNonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);
        await _nonceService.RegisterNonceAsync(rootNonce, _ga.Id, TimeSpan.FromMinutes(10));

        var fakeToken = "v2.tampered.fake_signature_here";

        var request = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "tamper@test.vn",
            SessionToken = validToken,
            AdditionalItems = new List<CheckoutLine>
            {
                new CheckoutLine(_vip.Id, 1, fakeToken)
            },
            Telemetry = new ClientTelemetryDto
            {
                Nonce = rootNonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds()
            }
        };

        _ordersController.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        _ordersController.HttpContext.Request.Path = "/api/organizer/orders/checkout/cart";

        var result = await _ordersController.Checkout(request, CancellationToken.None);

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        var doc = JsonSerializer.SerializeToElement(conflict.Value!);
        Assert.Equal("InvalidSession", doc.GetProperty("code").GetString());
    }

    [Fact]
    public async Task EdgeCase_RedisTimeoutAfterGatewayConsumption_RetryGetsReplayAndSilentRefreshPath()
    {
        // Kịch bản 7 (Trường hợp biên): Gateway ghi nonce thành công vào Redis nhưng phản hồi bị timeout -> 503
        // Frontend giữ nguyên nonce và retry -> Gateway trả về 429 REPLAY -> Kích hoạt Silent Refresh
        var now = _clock.GetUtcNow();
        var (token, nonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);
        await _nonceService.RegisterNonceAsync(nonce, _ga.Id, TimeSpan.FromMinutes(10));

        var request = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "timeout_user@test.vn",
            SessionToken = token,
            Telemetry = new ClientTelemetryDto
            {
                Nonce = nonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds()
            }
        };

        // Kích hoạt mô phỏng: Ghi "consumed" vào Redis thành công nhưng ném Timeout Exception
        _redisFixture.ThrowAfterConsume = true;

        // Act 1: Request 1 qua Gateway gặp lỗi Redis Timeout sau khi đã ghi -> Gateway trả về 503 Service Unavailable kèm Retry-After
        var firstCtx = await ExecuteThroughGatewayAsync(request);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, firstCtx.Response.StatusCode);
        Assert.True(firstCtx.Response.Headers.ContainsKey("Retry-After"));

        // Phục hồi kết nối bình thường cho retry
        _redisFixture.ThrowAfterConsume = false;

        // Act 2: Frontend giữ nguyên nonce và retry request -> Gateway phát hiện nonce đã "consumed" -> 429 Replay
        var retryCtx = await ExecuteThroughGatewayAsync(request);
        Assert.Equal(StatusCodes.Status429TooManyRequests, retryCtx.Response.StatusCode);
    }

    [Fact]
    public async Task InfrastructureFailure_RedisDisconnected_FailsClosedWith503ServiceUnavailable()
    {
        // Kịch bản 8: Redis sập hoàn toàn -> Cả Gateway và Backend đều Fail-Closed với HTTP 503 có Retry-After
        var now = _clock.GetUtcNow();
        var (token, nonce, _, _) = _gatewayTokens.GenerateSessionTokenWithNonce(_ga.Id, now, 300);

        _redisFixture.IsConnected = false; // Ngắt kết nối Redis hoàn toàn

        var request = new CheckoutRequest
        {
            DeviceFingerprint = "fp-checkout-test",
            TierId = _ga.Id,
            Quantity = 1,
            BuyerEmail = "redis_down@test.vn",
            SessionToken = token,
            Telemetry = new ClientTelemetryDto
            {
                Nonce = nonce,
                ClientTimestamp = now.ToUnixTimeMilliseconds()
            }
        };

        // Gateway trả về 503
        var gwCtx = await ExecuteThroughGatewayAsync(request);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, gwCtx.Response.StatusCode);
        Assert.True(gwCtx.Response.Headers.ContainsKey("Retry-After"));

        // Backend gọi trực tiếp cũng trả về 503
        _ordersController.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var directResult = await _ordersController.Checkout(request, CancellationToken.None);
        var objResult = Assert.IsType<ObjectResult>(directResult);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, objResult.StatusCode);
    }
}
