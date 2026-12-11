using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

/// <summary>
/// BR-L04 / LST-19: when an event reaches the resale cutoff (admin Escrow Buffer cutoff, default 2 hours before
/// the show), every listing still on sale becomes Expired and its organizer ticket is unlocked so the seller can
/// use it again. Before this worker only listings whose hold was released after the cutoff became Expired, and
/// those kept the organizer ticket locked.
/// </summary>
public class ResaleCutoffExpiryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ResaleCutoffExpiryWorker> _logger;
    private readonly TimeSpan _checkInterval;

    // Listings whose organizer ticket is already unlocked: skipped on later ticks. Failures are retried.
    private readonly ConcurrentDictionary<Guid, byte> _unlocked = new();

    public ResaleCutoffExpiryWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<ResaleCutoffExpiryWorker> logger,
        TimeSpan? checkInterval = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _checkInterval = checkInterval ?? TimeSpan.FromSeconds(60);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ResaleCutoffExpiryWorker started with check interval {Interval} seconds.", _checkInterval.TotalSeconds);

        try
        {
            using var timer = new PeriodicTimer(_checkInterval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "An error occurred while expiring listings at the resale cutoff.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    /// <summary>One pass: expire listings past the cutoff, then unlock the organizer tickets of expired listings.</summary>
    /// <returns>(listings expired in this pass, organizer tickets unlocked in this pass)</returns>
    public async Task<(int Expired, int Unlocked)> RunOnceAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();
        var verification = scope.ServiceProvider.GetService<ITicketVerificationService>();
        var cutoff = await ResaleCutoff.GetAsync(scope.ServiceProvider.GetService<IEscrowBufferSettings>(), ct);
        var now = DateTimeOffset.UtcNow;
        var closesBefore = now.Add(cutoff);

        // 1. Listings simply on sale (no hold, no payment) whose event is inside the cutoff window.
        //    Transacting listings are left to the hold / payment flows, which already expire them on release.
        var toExpire = await db.ResaleListings
            .Where(l => l.ListingStatus == ListingStatus.Verified &&
                        l.Event.Status == "UPCOMING" &&
                        l.Event.EventStartAt <= closesBefore)
            .ToListAsync(ct);

        foreach (var listing in toExpire)
        {
            listing.ListingStatus = ListingStatus.Expired;
            listing.UpdatedAt = now;
        }

        if (toExpire.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("Resale cutoff: {Count} listing(s) expired.", toExpire.Count);
        }

        if (verification == null)
        {
            return (toExpire.Count, 0);
        }

        // 2. Unlock the organizer ticket of every Expired listing whose show has not started yet. This also
        //    covers listings expired earlier by a released hold. A repeated call is safe: a closed
        //    verification returns at once and the organizer treats a second release as already released.
        var expired = await db.ResaleListings
            .AsNoTracking()
            .Where(l => l.ListingStatus == ListingStatus.Expired && l.Event.EventStartAt > now)
            .Select(l => new { l.Id, l.SellerId, l.OriginalTicketCode })
            .ToListAsync(ct);

        var unlocked = 0;
        foreach (var item in expired.Where(x => !_unlocked.ContainsKey(x.Id)))
        {
            try
            {
                await verification.CancelByListingId(item.SellerId.ToString("D"), item.Id, item.Id.ToString("D"), ct);
                _unlocked.TryAdd(item.Id, 0);
                unlocked++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Resale cutoff: organizer did not unlock ticket {Code} (listing {ListingId}); will retry.",
                    item.OriginalTicketCode, item.Id);
            }
        }

        return (toExpire.Count, unlocked);
    }
}
