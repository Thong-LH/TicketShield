using System.Text.RegularExpressions;
using Moq;
using StackExchange.Redis;
using TicketShield.AntiBot.Gateway.Models;
using TicketShield.AntiBot.Gateway.Services;
using Xunit;

namespace TicketShield.UnitTests.AntiBot;

public class NonceValidationServiceTests
{
    private readonly NonceValidationService _service;

    public NonceValidationServiceTests()
    {
        // Khởi tạo service không có Redis để kiểm tra In-Memory Fallback
        _service = new NonceValidationService();
    }

    [Fact]
    public async Task ValidateAndConsume_FirstTime_ReturnsSuccess()
    {
        // Arrange
        var nonce = Guid.NewGuid().ToString("N");
        var tierId = Guid.NewGuid();
        await _service.RegisterNonceAsync(nonce, tierId, TimeSpan.FromMinutes(5));

        // Act
        var result = await _service.ValidateAndConsumeNonceAsync(nonce, tierId);

        // Assert
        Assert.True(result.IsSuccess);
        Assert.False(result.IsReplay);
        Assert.False(result.IsExpired);
    }

    [Fact]
    public async Task ValidateAndConsume_SameNonceTwice_SecondCallDetectsReplay()
    {
        // Arrange
        var nonce = Guid.NewGuid().ToString("N");
        var tierId = Guid.NewGuid();
        await _service.RegisterNonceAsync(nonce, tierId, TimeSpan.FromMinutes(5));

        // Act 1: Lần đầu tiên tiêu thụ nonce
        var firstResult = await _service.ValidateAndConsumeNonceAsync(nonce, tierId);
        Assert.True(firstResult.IsSuccess);

        // Act 2: Kẻ tấn công phát lại (Replay) cùng một nonce lần thứ hai
        var secondResult = await _service.ValidateAndConsumeNonceAsync(nonce, tierId);

        // Assert: Bắt quả tang Replay Attack!
        Assert.False(secondResult.IsSuccess);
        Assert.True(secondResult.IsReplay);
        Assert.False(secondResult.IsExpired);
    }

    [Fact]
    public async Task ValidateAndConsume_UnknownNonce_ReturnsExpired()
    {
        // Arrange: Nonce chưa từng được cấp phát hoặc đã bị xóa
        var unknownNonce = Guid.NewGuid().ToString("N");
        var tierId = Guid.NewGuid();

        // Act
        var result = await _service.ValidateAndConsumeNonceAsync(unknownNonce, tierId);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.False(result.IsReplay);
        Assert.True(result.IsExpired);
    }

    [Fact]
    public async Task ValidateAndConsume_MismatchedTierId_ReturnsFailed()
    {
        // Arrange: Cấp cho Tier A nhưng gửi checkout cho Tier B
        var nonce = Guid.NewGuid().ToString("N");
        var issuedTierId = Guid.NewGuid();
        var checkoutTierId = Guid.NewGuid();
        await _service.RegisterNonceAsync(nonce, issuedTierId, TimeSpan.FromMinutes(5));

        // Act
        var result = await _service.ValidateAndConsumeNonceAsync(nonce, checkoutTierId);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.False(result.IsReplay);
        Assert.False(result.IsExpired);
        Assert.Contains("different ticket tier", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateAndConsume_ExpiredNonce_ReturnsExpired()
    {
        // Arrange: Cấp nonce với TTL cực ngắn (100ms)
        var nonce = Guid.NewGuid().ToString("N");
        var tierId = Guid.NewGuid();
        await _service.RegisterNonceAsync(nonce, tierId, TimeSpan.FromMilliseconds(50));

        // Đợi 120ms để nonce quá hạn
        await Task.Delay(120);

        // Act
        var result = await _service.ValidateAndConsumeNonceAsync(nonce, tierId);

        // Assert
        Assert.False(result.IsSuccess);
        Assert.True(result.IsExpired);
    }

    // Redis giả ở các test khác viết lại phần Lua bằng C#, nên không thấy đoạn lệnh thật nhận được gì.
    // Ở đây đoạn lệnh thật đi qua thư viện Redis, chỉ chặn ở bước gửi lên máy chủ.
    [Fact]
    public async Task ValidateAndConsume_SendsTheKeyAndArgumentsItsRedisScriptReads()
    {
        // Arrange
        string script = "";
        RedisKey[] keys = [];
        RedisValue[] args = [];
        var db = new Mock<IDatabase>();
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<LuaScript>(), It.IsAny<object>(), It.IsAny<CommandFlags>()))
            .Returns((LuaScript prepared, object parameters, CommandFlags flags) => prepared.EvaluateAsync(db.Object, parameters, null, flags));
        db.Setup(d => d.ScriptEvaluateAsync(It.IsAny<string>(), It.IsAny<RedisKey[]>(), It.IsAny<RedisValue[]>(), It.IsAny<CommandFlags>()))
            .Callback((string sent, RedisKey[]? sentKeys, RedisValue[]? sentArgs, CommandFlags _) => (script, keys, args) = (sent, sentKeys ?? [], sentArgs ?? []))
            .ReturnsAsync(RedisResult.Create(3));
        var redis = new Mock<IConnectionMultiplexer>();
        redis.Setup(r => r.IsConnected).Returns(true);
        redis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(db.Object);
        var tierId = Guid.NewGuid();

        // Act
        await new NonceValidationService(redis.Object).ValidateAndConsumeNonceAsync("abc", tierId);

        // Assert
        Assert.Contains((RedisKey)"ts:nonce:abc", keys);
        Assert.Contains((RedisValue)tierId.ToString(), args);
        foreach (System.Text.RegularExpressions.Match read in Regex.Matches(script, @"(KEYS|ARGV)\[(\d+)\]"))
        {
            var sent = read.Groups[1].Value == "KEYS" ? keys.Length : args.Length;
            Assert.True(int.Parse(read.Groups[2].Value) <= sent, $"The script reads {read.Value} but only {sent} value(s) are sent.");
        }
    }
}
