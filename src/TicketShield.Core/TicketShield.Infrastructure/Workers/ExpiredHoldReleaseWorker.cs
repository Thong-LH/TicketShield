using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Workers;

public class ExpiredHoldReleaseWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ExpiredHoldReleaseWorker> _logger;
    private readonly TimeSpan _checkInterval;

    public ExpiredHoldReleaseWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<ExpiredHoldReleaseWorker> logger,
        TimeSpan? checkInterval = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _checkInterval = checkInterval ?? TimeSpan.FromSeconds(15);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("ExpiredHoldReleaseWorker started with check interval {Interval} seconds.", _checkInterval.TotalSeconds);

        try
        {
            using var timer = new PeriodicTimer(_checkInterval);
            while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await ReleaseExpiredHoldsAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    _logger.LogError(ex, "An error occurred while releasing expired listing holds.");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected during graceful shutdown
        }
    }

    public async Task<int> ReleaseExpiredHoldsAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ITicketShieldDbContext>();

        // If a webhook credits a scanned hold, retry the scan instead of overwriting RefundQueued.
        await using var transaction = dbContext.Database.IsRelational()
            ? await dbContext.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct)
            : null;
        var now = DateTimeOffset.UtcNow;
        var cutoff = await ResaleCutoff.GetAsync(scope.ServiceProvider.GetService<IEscrowBufferSettings>(), ct);

        // Find all expired pending escrows (both single-listing and bundle)
        var expiredEscrows = await dbContext.EscrowTransactions
            .Include(e => e.Listing)
                .ThenInclude(l => l.Event)
            .Where(e => e.Status == EscrowStatus.Pending && e.UnlockAt.HasValue && e.UnlockAt.Value <= now)
            .ToListAsync(ct);

        if (!expiredEscrows.Any())
        {
            return 0;
        }

        var revertedCount = 0;

        foreach (var expired in expiredEscrows)
        {
            expired.Status = EscrowStatus.Expired;

            var targetListingIds = await BundleHoldScope.ResolveEscrowListingIdsAsync(dbContext, expired, ct);
            if (targetListingIds.Count == 0)
            {
                continue;
            }

            var targetListings = await dbContext.ResaleListings
                .Include(l => l.Event)
                .Where(l => targetListingIds.Contains(l.Id) && l.ListingStatus == ListingStatus.Transacting)
                .ToListAsync(ct);

            if (targetListings.Count == 0)
            {
                continue;
            }

            var protectedIds = await BundleHoldScope.GetProtectedListingIdsAsync(
                dbContext, targetListings.Select(l => l.Id).ToList(), expired.Id, now, ct);

            foreach (var listing in targetListings)
            {
                if (protectedIds.Contains(listing.Id))
                {
                    _logger.LogInformation(
                        "Skipped releasing hold for ListingId: {ListingId} (EscrowId: {EscrowId}) due to another active/blocking escrow.",
                        listing.Id, expired.Id);
                    continue;
                }

                var pastResaleCutoff = ResaleCutoff.IsPast(listing.Event?.EventStartAt, cutoff, now);
                listing.ListingStatus = pastResaleCutoff
                    ? ListingStatus.Expired
                    : ListingStatus.Verified;
                revertedCount++;
                _logger.LogInformation(
                    "Released expired hold for ListingId: {ListingId} (EscrowId: {EscrowId}). Status set to {ListingStatus}.",
                    listing.Id, expired.Id, listing.ListingStatus);
            }
        }

        await dbContext.SaveChangesAsync(ct);
        if (transaction != null) await transaction.CommitAsync(ct);
        return revertedCount;
    }
}
