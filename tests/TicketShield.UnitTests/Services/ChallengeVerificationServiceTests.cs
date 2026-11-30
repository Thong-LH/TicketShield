using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;
using TicketShield.AntiBot.Verification;
using Xunit;

namespace TicketShield.UnitTests.Services;

public class ChallengeVerificationServiceTests
{
    [Fact]
    public async Task VerifyAsync_WhenSimulatedTokenInDevelopment_AllowsFirstTime()
    {
        // Arrange
        var clients = new Mock<IHttpClientFactory>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["AntiBotScoring:RecaptchaSecretKey"] = "test-key"
        }).Build();
        var env = new Mock<IHostEnvironment>();
        env.Setup(e => e.EnvironmentName).Returns(Environments.Development);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new ChallengeVerificationService(clients.Object, config, env.Object, cache);

        // Act
        var result = await service.VerifyAsync("simulated_token_xyz_1", "recaptcha", CancellationToken.None);

        // Assert
        Assert.Null(result); // null means success
    }

    [Fact]
    public async Task VerifyAsync_WhenSameSimulatedTokenReplayed_ReturnsChallengeTokenReplayed()
    {
        // Arrange
        var clients = new Mock<IHttpClientFactory>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["AntiBotScoring:RecaptchaSecretKey"] = "test-key"
        }).Build();
        var env = new Mock<IHostEnvironment>();
        env.Setup(e => e.EnvironmentName).Returns(Environments.Development);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var service = new ChallengeVerificationService(clients.Object, config, env.Object, cache);

        // Act - Call 1
        var first = await service.VerifyAsync("simulated_replayed_token", "recaptcha", CancellationToken.None);
        // Act - Call 2
        var second = await service.VerifyAsync("simulated_replayed_token", "recaptcha", CancellationToken.None);

        // Assert
        Assert.Null(first);
        Assert.Equal("ChallengeTokenReplayed", second);
    }
}
