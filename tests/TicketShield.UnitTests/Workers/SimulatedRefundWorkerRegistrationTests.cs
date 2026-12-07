using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using TicketShield.Infrastructure;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.UnitTests.Workers;

/// <summary>
/// An approved refund only finishes when the simulated refund worker runs. It used to start only in
/// Development, so on the server refunds stayed RefundQueued forever. It now follows the
/// Refunds:SimulateQueuedRefunds flag alone, and is on when the key is missing.
/// </summary>
public class SimulatedRefundWorkerRegistrationTests
{
    [Theory]
    [InlineData(null, "Production", true)]
    [InlineData("true", "Production", true)]
    [InlineData("false", "Production", false)]
    [InlineData(null, "Development", true)]
    [InlineData("false", "Development", false)]
    public void RefundWorkerFollowsTheFlagInEveryEnvironment(string? flag, string environmentName, bool expected)
    {
        var settings = new Dictionary<string, string?> { ["RabbitMQ:UseInMemory"] = "true" };
        if (flag is not null) settings["Refunds:SimulateQueuedRefunds"] = flag;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();

        services.AddInfrastructure(configuration, new TestEnvironment(environmentName));

        Assert.Equal(expected, services.Any(d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SimulatedRefundWorker)));
    }

    [Fact]
    public void RefundWorkerRunsWhenNoEnvironmentIsGiven()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["RabbitMQ:UseInMemory"] = "true" })
            .Build();
        var services = new ServiceCollection();

        services.AddInfrastructure(configuration);

        Assert.Contains(services, d =>
            d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(SimulatedRefundWorker));
    }

    private sealed class TestEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TicketShield.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
