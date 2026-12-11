using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Contracts.Events;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Messaging.Consumers;

public class HoldExpiredConsumer : IConsumer<IHoldExpiredEvent>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ILogger<HoldExpiredConsumer> _logger;
    private readonly IEscrowBufferSettings? _bufferSettings;

    public HoldExpiredConsumer(ITicketShieldDbContext dbContext, ILogger<HoldExpiredConsumer> logger, IEscrowBufferSettings? bufferSettings = null)
    {
        _bufferSettings = bufferSettings;
        _dbContext = dbContext;
        _logger = logger;
    }

    public async Task Consume(ConsumeContext<IHoldExpiredEvent> context)
    {
        var message = context.Message;
        _logger.LogInformation("Processing scheduled hold expiration for EscrowId: {EscrowId}, ListingId: {ListingId}", message.EscrowId, message.ListingId);

        var escrow = await _dbContext.EscrowTransactions
            .Include(e => e.Listing)
                .ThenInclude(l => l.Event)
            .FirstOrDefaultAsync(e => e.Id == message.EscrowId, context.CancellationToken);

        if (escrow == null)
        {
            _logger.LogWarning("HoldExpiredConsumer: Escrow {EscrowId} not found.", message.EscrowId);
            return;
        }

        // Only release if still Pending (has not been paid, verified, or cancelled) and its own hold time is over:
        // a message scheduled before the hold was extended must not end the extended hold (D14).
        if (escrow.Status == EscrowStatus.Pending && (escrow.UnlockAt == null || escrow.UnlockAt <= DateTimeOffset.UtcNow))
        {
            escrow.Status = EscrowStatus.Expired;
            var now = DateTimeOffset.UtcNow;
            var cutoff = await ResaleCutoff.GetAsync(_bufferSettings, context.CancellationToken);
            var targetListingIds = await BundleHoldScope.ResolveEscrowListingIdsAsync(_dbContext, escrow, context.CancellationToken);
            if (targetListingIds.Count > 0)
            {
                var targetListings = await _dbContext.ResaleListings
                    .Include(l => l.Event)
                    .Where(l => targetListingIds.Contains(l.Id) && l.ListingStatus == ListingStatus.Transacting)
                    .ToListAsync(context.CancellationToken);

                var protectedIds = await BundleHoldScope.GetProtectedListingIdsAsync(
                    _dbContext, targetListingIds, escrow.Id, now, context.CancellationToken);

                foreach (var targetListing in targetListings)
                {
                    if (protectedIds.Contains(targetListing.Id))
                    {
                        continue;
                    }

                    if (ResaleCutoff.IsPast(targetListing.Event?.EventStartAt, cutoff, now))
                    {
                        targetListing.ListingStatus = ListingStatus.Expired;
                        _logger.LogInformation("Listing {ListingId} marked EXPIRED due to event resale cutoff (EventStartAt - 2h).", targetListing.Id);
                    }
                    else
                    {
                        targetListing.ListingStatus = ListingStatus.Verified;
                        _logger.LogInformation("Listing {ListingId} reset to VERIFIED after 10-minute hold expired.", targetListing.Id);
                    }
                }
            }

            await _dbContext.SaveChangesAsync(context.CancellationToken);
        }
    }
}
