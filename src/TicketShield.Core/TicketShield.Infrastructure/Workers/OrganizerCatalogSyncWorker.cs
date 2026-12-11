using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Admin.Organizers.Commands.SyncOrganizerEvents;

namespace TicketShield.Infrastructure.Workers;

/// <summary>
/// LST-19: event dates, venues and resale deadlines used to change only when an admin pressed "Sync" on
/// Partners &amp; Organizers, so Core could keep an old start time and close (or keep open) the market at the
/// wrong moment. This worker runs the same sync for every active organizer on a schedule.
/// Interval: OrganizerSync:AutoSyncMinutes (default 15; 0 turns it off).
/// </summary>
public class OrganizerCatalogSyncWorker : BackgroundService
{
    public const string IntervalKey = "OrganizerSync:AutoSyncMinutes";
    private const int DefaultMinutes = 15;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OrganizerCatalogSyncWorker> _logger;
    private readonly TimeSpan _interval;

    public OrganizerCatalogSyncWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<OrganizerCatalogSyncWorker> logger,
        IConfiguration configuration)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _interval = TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue<int?>(IntervalKey) ?? DefaultMinutes));
    }

    public static bool Enabled(IConfiguration configuration)
        => (configuration.GetValue<int?>(IntervalKey) ?? DefaultMinutes) > 0;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("OrganizerCatalogSyncWorker started with interval {Minutes} minutes.", _interval.TotalMinutes);

        try
        {
            // First pass soon after start-up, so a deploy picks up organizer changes without waiting a full interval.
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            await RunOnceAsync(stoppingToken);

            using var timer = new PeriodicTimer(_interval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    /// <summary>Syncs every ACTIVE organizer that has an API base URL. Returns how many syncs succeeded.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct = default)
    {
        List<Guid> organizerIds;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
            organizerIds = await db.Organizers
                .AsNoTracking()
                .Where(o => o.Status == "ACTIVE" && o.ApiBaseUrl != null && o.ApiBaseUrl != "")
                .Select(o => o.Id)
                .ToListAsync(ct);
        }

        var synced = 0;
        foreach (var id in organizerIds)
        {
            try
            {
                // One scope per organizer so a failure cannot leave tracked changes for the next one.
                using var scope = _scopeFactory.CreateScope();
                var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
                var result = await mediator.Send(new SyncOrganizerEventsCommand(id), ct);
                if (result.Success)
                {
                    synced++;
                }
                else
                {
                    _logger.LogWarning("Scheduled organizer sync failed for {OrganizerId}: {Message}", id, result.Message);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Scheduled organizer sync threw for {OrganizerId}.", id);
            }
        }

        return synced;
    }
}
