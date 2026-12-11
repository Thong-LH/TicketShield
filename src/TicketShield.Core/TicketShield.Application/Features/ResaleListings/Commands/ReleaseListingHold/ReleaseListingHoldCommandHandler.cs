using System.Security.Cryptography;
using System.Text;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.ResaleListings.Commands.ReleaseListingHold;

public class ReleaseListingHoldCommandHandler : IRequestHandler<ReleaseListingHoldCommand, ApiResponse<ReleaseListingHoldResponse>>
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ICurrentUserService? _currentUserService;
    private readonly IPaymentRealtimeNotifier? _paymentNotifier;
    private readonly IEscrowBufferSettings? _bufferSettings;

    public ReleaseListingHoldCommandHandler(
        ITicketShieldDbContext dbContext,
        ICurrentUserService? currentUserService = null, IPaymentRealtimeNotifier? paymentNotifier = null,
        IEscrowBufferSettings? bufferSettings = null)
    {
        _bufferSettings = bufferSettings;
        _dbContext = dbContext;
        _currentUserService = currentUserService;
        _paymentNotifier = paymentNotifier;
    }

    public async Task<ApiResponse<ReleaseListingHoldResponse>> Handle(ReleaseListingHoldCommand request, CancellationToken cancellationToken)
    {
        // 1. Authenticate Buyer
        var buyerId = _currentUserService?.UserId ?? Guid.Empty;
        if (buyerId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to cancel a ticket reservation.");
        }

        // Quick routing check (without heavy lock yet)
        var routingListing = await _dbContext.ResaleListings
            .AsNoTracking()
            .FirstOrDefaultAsync(l => l.Id == request.ListingId, cancellationToken);

        if (routingListing == null)
        {
            throw new NotFoundException("Ticket listing", request.ListingId);
        }

        // A flexible bundle can still be held as one bundle when the buyer
        // selects "buy bundle". Route its release by the active bundle escrow,
        // not just IsBundleAllOrNothing; otherwise only the clicked ticket is
        // reopened and its siblings remain orphaned in Transacting.
        var hasActiveBundleHold = routingListing.BundleId.HasValue && await _dbContext.EscrowTransactions
            .AnyAsync(e => e.BundleId.HasValue && e.BundleId.Value == routingListing.BundleId.Value
                && e.Status == EscrowStatus.Pending
                && e.UnlockAt.HasValue
                && e.UnlockAt.Value > DateTimeOffset.UtcNow, cancellationToken);
        if (hasActiveBundleHold)
        {
            return await ReleaseBundleHoldAsync(routingListing, buyerId, cancellationToken);
        }

        // FIX Lỗi 10: Concurrency Control với PostgreSQL Advisory Lock theo ListingId
        await using var tx = await _dbContext.BeginAdvisoryLockTransactionAsync(ComputeLockKey(request.ListingId), cancellationToken);

        try
        {
            // 2. Fetch Resale Listing FRESH inside the locked transaction
            var listing = await _dbContext.ResaleListings
                .Include(l => l.Event)
                .FirstOrDefaultAsync(l => l.Id == request.ListingId, cancellationToken);

            if (listing == null)
            {
                throw new NotFoundException("Ticket listing", request.ListingId);
            }

            // 3. Business Rule Validation: Must be in Transacting status
            if (listing.ListingStatus != ListingStatus.Transacting)
            {
                throw new BusinessRuleViolationException($"Ticket listing is currently not in holding state (TRANSACTING). Current status: '{listing.ListingStatus}'.");
            }

            // BE-12.1.6: Chặn hủy giữ chỗ nếu có Escrow đang đối soát hoặc đã thanh toán
            var nonReleasableEscrow = await _dbContext.EscrowTransactionListings
                .Where(etl => etl.ListingId == request.ListingId &&
                       (etl.Escrow.Status == EscrowStatus.TransferNeedsReview || etl.Escrow.Status == EscrowStatus.Locked))
                .Select(etl => etl.Escrow)
                .FirstOrDefaultAsync(cancellationToken);

            if (nonReleasableEscrow == null)
            {
                nonReleasableEscrow = await _dbContext.EscrowTransactions
                    .Where(e => e.ListingId == request.ListingId &&
                           (e.Status == EscrowStatus.TransferNeedsReview || e.Status == EscrowStatus.Locked))
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (nonReleasableEscrow != null)
            {
                throw new BusinessRuleViolationException(
                    $"Cannot cancel ticket reservation while payment is processing or completed (Escrow status: '{nonReleasableEscrow.Status}').");
            }

            // SQL-level filter: chỉ lấy escrow Pending của listing này
            var activeEscrow = await _dbContext.EscrowTransactions
                .Where(e => e.ListingId == request.ListingId && e.Status == EscrowStatus.Pending)
                .OrderByDescending(e => e.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (activeEscrow == null)
            {
                throw new BusinessRuleViolationException("No valid reservation session found to cancel.");
            }

            // 4. Validate Buyer Ownership: Only the holding buyer can cancel their hold
            if (activeEscrow.BuyerId != buyerId)
            {
                throw new ForbiddenAccessException("You are not the buyer holding this ticket listing.");
            }

            // 5. Update Status & Release Hold Immediately
            var now = DateTimeOffset.UtcNow;
            var pastResaleCutoff = ResaleCutoff.IsPast(listing.Event?.EventStartAt,
                await ResaleCutoff.GetAsync(_bufferSettings, cancellationToken), now);
            listing.ListingStatus = pastResaleCutoff
                ? ListingStatus.Expired
                : ListingStatus.Verified;

            if (activeEscrow != null)
            {
                activeEscrow.Status = EscrowStatus.Cancelled;
                activeEscrow.UnlockAt = now;
            }

            await _dbContext.SaveChangesAsync(cancellationToken);

            if (tx != null)
            {
                await tx.CommitAsync(cancellationToken);
            }
            if (_paymentNotifier != null) await _paymentNotifier.NotifyMarketplaceListingChangedAsync(new { listingId = listing.Id }, cancellationToken);

            var response = new ReleaseListingHoldResponse
            {
                ListingId = listing.Id,
                ListingStatus = listing.ListingStatus.ToString(),
                ReleasedAt = DateTimeOffset.UtcNow
            };

            return ApiResponse<ReleaseListingHoldResponse>.SuccessResponse(
                response,
                "Ticket reservation cancelled successfully. Ticket has been returned to marketplace.");
        }
        catch
        {
            if (tx != null)
            {
                await tx.RollbackAsync(cancellationToken);
            }
            throw;
        }
    }

    /// <summary>
    /// BE-CORE-5.2.3: Release all listings in an AllOrNothing bundle atomically.
    /// </summary>
    private async Task<ApiResponse<ReleaseListingHoldResponse>> ReleaseBundleHoldAsync(
        ResaleListing anchorListing,
        Guid buyerId,
        CancellationToken cancellationToken)
    {
        var bundleId = anchorListing.BundleId!.Value;

        // FIX Lỗi 10: Concurrency Control với PostgreSQL Advisory Lock theo BundleId
        await using var bundleTx = await _dbContext.BeginAdvisoryLockTransactionAsync(ComputeBundleLockKey(bundleId), cancellationToken);

        try
        {
            // BE-12.1.6: Chặn hủy giữ chỗ nếu vé đang đối soát hoặc đã thanh toán
            var nonReleasableBundleEscrow = await _dbContext.EscrowTransactionListings
                .Where(etl => etl.ListingId == anchorListing.Id &&
                              (etl.Escrow.Status == EscrowStatus.TransferNeedsReview || etl.Escrow.Status == EscrowStatus.Locked))
                .Select(etl => etl.Escrow)
                .FirstOrDefaultAsync(cancellationToken);

            if (nonReleasableBundleEscrow == null)
            {
                nonReleasableBundleEscrow = await _dbContext.EscrowTransactions
                    .Where(e => (e.ListingId == anchorListing.Id || (anchorListing.IsBundleAllOrNothing && e.BundleId == bundleId)) &&
                                (e.Status == EscrowStatus.TransferNeedsReview || e.Status == EscrowStatus.Locked))
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (nonReleasableBundleEscrow != null)
            {
                throw new BusinessRuleViolationException(
                    $"Cannot cancel bundle reservation while payment is processing or completed (Escrow status: '{nonReleasableBundleEscrow.Status}').");
            }

            // Find the pending bundle escrow for this listing / buyer
            var bundleEscrow = await _dbContext.EscrowTransactionListings
                .Where(etl => etl.ListingId == anchorListing.Id && etl.Escrow.Status == EscrowStatus.Pending)
                .OrderByDescending(etl => etl.Escrow.BuyerId == buyerId ? 1 : 0)
                .ThenByDescending(etl => etl.Escrow.CreatedAt)
                .Select(etl => etl.Escrow)
                .FirstOrDefaultAsync(cancellationToken);

            if (bundleEscrow == null)
            {
                bundleEscrow = await _dbContext.EscrowTransactions
                    .Where(e => e.BundleId == bundleId && e.Status == EscrowStatus.Pending && (e.ListingId == anchorListing.Id || (anchorListing.IsBundleAllOrNothing && e.BuyerId == buyerId)))
                    .OrderByDescending(e => e.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (bundleEscrow == null && anchorListing.IsBundleAllOrNothing)
            {
                bundleEscrow = await _dbContext.EscrowTransactions
                    .Where(e => e.BundleId == bundleId && e.Status == EscrowStatus.Pending)
                    .OrderByDescending(e => e.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (bundleEscrow == null)
            {
                throw new BusinessRuleViolationException("No valid reservation session found to cancel.");
            }

            // Validate buyer ownership
            if (bundleEscrow.BuyerId != buyerId)
            {
                throw new ForbiddenAccessException("You are not the buyer holding this ticket bundle.");
            }

            var now = DateTimeOffset.UtcNow;
            var targetListingIds = anchorListing.IsBundleAllOrNothing
                ? await _dbContext.ResaleListings.Where(l => l.BundleId == bundleId).Select(l => l.Id).ToListAsync(cancellationToken)
                : await BundleHoldScope.ResolveEscrowListingIdsAsync(_dbContext, bundleEscrow, cancellationToken);

            var bundleListings = await _dbContext.ResaleListings
                .Include(l => l.Event)
                .Where(l => targetListingIds.Contains(l.Id))
                .ToListAsync(cancellationToken);

            var protectedIds = await BundleHoldScope.GetProtectedListingIdsAsync(
                _dbContext, targetListingIds, bundleEscrow.Id, now, cancellationToken);

            var cutoff = await ResaleCutoff.GetAsync(_bufferSettings, cancellationToken);
            foreach (var listing in bundleListings)
            {
                if (listing.ListingStatus == ListingStatus.Transacting && !protectedIds.Contains(listing.Id))
                {
                    var pastResaleCutoff = ResaleCutoff.IsPast(listing.Event?.EventStartAt, cutoff, now);
                    listing.ListingStatus = pastResaleCutoff
                        ? ListingStatus.Expired
                        : ListingStatus.Verified;
                }
            }

            // Cancel the bundle escrow
            if (bundleEscrow != null)
            {
                bundleEscrow.Status = EscrowStatus.Cancelled;
                bundleEscrow.UnlockAt = now;
            }

            await _dbContext.SaveChangesAsync(cancellationToken);

            if (bundleTx != null)
            {
                await bundleTx.CommitAsync(cancellationToken);
            }
            if (_paymentNotifier != null)
            {
                await _paymentNotifier.NotifyMarketplaceListingChangedAsync(new { bundleId }, cancellationToken);
                foreach (var l in bundleListings)
                {
                    await _paymentNotifier.NotifyMarketplaceListingChangedAsync(
                        new { listingId = l.Id, bundleId, listingStatus = l.ListingStatus.ToString() }, cancellationToken);
                }
            }

            var response = new ReleaseListingHoldResponse
            {
                ListingId = anchorListing.Id,
                ListingStatus = anchorListing.ListingStatus.ToString(),
                ReleasedAt = now
            };

            return ApiResponse<ReleaseListingHoldResponse>.SuccessResponse(
                response,
                $"Bundle reservation for {bundleListings.Count} tickets cancelled successfully. Tickets have been returned to marketplace.");
        }
        catch
        {
            if (bundleTx != null)
            {
                await bundleTx.RollbackAsync(cancellationToken);
            }
            throw;
        }
    }

    private static long ComputeLockKey(Guid listingId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("ts:hold:listing:" + listingId));
        return BitConverter.ToInt64(hash, 0);
    }

    private static long ComputeBundleLockKey(Guid bundleId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("ts:hold:bundle:" + bundleId));
        return BitConverter.ToInt64(hash, 0);
    }
}
