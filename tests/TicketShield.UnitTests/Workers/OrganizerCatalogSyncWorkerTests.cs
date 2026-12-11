using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.Organizers.Commands.SyncOrganizerEvents;
using TicketShield.Domain.Entities;
using TicketShield.Infrastructure.Persistence;
using TicketShield.Infrastructure.Workers;
using Xunit;

namespace TicketShield.UnitTests.Workers;

/// <summary>LST-19: event dates follow the organizer on a schedule, not only when an admin presses "Sync".</summary>
public class OrganizerCatalogSyncWorkerTests
{
    [Fact]
    public async Task Syncs_every_active_organizer_with_an_api_url_and_skips_the_rest()
    {
        var dbName = Guid.NewGuid().ToString();
        var active = new Organizer { Id = Guid.NewGuid(), Name = "Active", Status = "ACTIVE", ApiBaseUrl = "http://organizer" };
        var inactive = new Organizer { Id = Guid.NewGuid(), Name = "Inactive", Status = "INACTIVE", ApiBaseUrl = "http://old" };
        var noUrl = new Organizer { Id = Guid.NewGuid(), Name = "No URL", Status = "ACTIVE", ApiBaseUrl = null };
        await using (var seed = new TicketShieldDbContext(new DbContextOptionsBuilder<TicketShieldDbContext>().UseInMemoryDatabase(dbName).Options))
        {
            seed.Organizers.AddRange(active, inactive, noUrl);
            await seed.SaveChangesAsync();
        }

        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.Send(It.IsAny<SyncOrganizerEventsCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApiResponse<SyncOrganizerEventsResult>.SuccessResponse(
                new SyncOrganizerEventsResult(active.Id, 1, 1, "ok", DateTimeOffset.UtcNow), "ok"));

        var services = new ServiceCollection();
        services.AddDbContext<TicketShieldDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<ITicketShieldDbContext>(sp => sp.GetRequiredService<TicketShieldDbContext>());
        services.AddSingleton(mediator.Object);
        await using var provider = services.BuildServiceProvider();

        var worker = new OrganizerCatalogSyncWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<OrganizerCatalogSyncWorker>.Instance,
            new ConfigurationBuilder().Build());

        var synced = await worker.RunOnceAsync();

        Assert.Equal(1, synced);
        mediator.Verify(m => m.Send(It.Is<SyncOrganizerEventsCommand>(c => c.Id == active.Id), It.IsAny<CancellationToken>()), Times.Once);
        mediator.Verify(m => m.Send(It.Is<SyncOrganizerEventsCommand>(c => c.Id != active.Id), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("15", true)]
    [InlineData("0", false)]
    public void Interval_zero_turns_the_worker_off(string? minutes, bool expected)
    {
        var settings = new Dictionary<string, string?>();
        if (minutes is not null) settings[OrganizerCatalogSyncWorker.IntervalKey] = minutes;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        Assert.Equal(expected, OrganizerCatalogSyncWorker.Enabled(configuration));
    }
}
