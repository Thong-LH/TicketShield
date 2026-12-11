using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

/// <summary>
/// BR-E08: an order whose ticket transfer had no clear answer (timeout, network error, partial combo) waits
/// in TransferNeedsReview. Every pass asks the organizer what happened to each ticket:
/// all moved → the order continues like a normal sale (24h hold, new codes, normal emails);
/// none moved → 100% refund and the listings go back on the market;
/// some moved (partial combo) → 100% refund and the moved tickets are revoked;
/// still no answer at the deadline → 100% refund and every ticket is revoked.
/// A revoke the organizer has not confirmed is asked for again every pass until it is.
/// </summary>
public sealed class TransferReviewService : ITransferReviewService
{
    private readonly ITicketShieldDbContext _db;
    private readonly IOrganizerTransferReconciler _reconciler;
    private readonly ILogger<TransferReviewService> _logger;
    private readonly TimeSpan _decisionWindow;
    private readonly OrderTransferCompleter _completer;
    private readonly IPaymentRealtimeNotifier? _paymentNotifier;

    public TransferReviewService(
        ITicketShieldDbContext db,
        IOrganizerTransferReconciler reconciler,
        IConfiguration configuration,
        ILogger<TransferReviewService> logger,
        IEmailTemplateService? emailTemplates = null,
        IEmailService? emailService = null,
        IPaymentRealtimeNotifier? paymentNotifier = null,
        IEscrowBufferSettings? bufferSettings = null)
    {
        _db = db;
        _reconciler = reconciler;
        _logger = logger;
        _decisionWindow = TransferReviewSettings.DecisionWindow(configuration);
        _paymentNotifier = paymentNotifier;
        _completer = new OrderTransferCompleter(db, emailTemplates, emailService, logger, paymentNotifier, bufferSettings);
    }

    public async Task<int> ReviewDueAsync(CancellationToken ct)
    {
        var ids = await _db.EscrowTransactions
            .Where(e => e.Status == EscrowStatus.TransferNeedsReview || e.OrganizerRevokePending)
            .OrderBy(e => e.CreatedAt)
            .Select(e => e.Id)
            .Take(100)
            .ToListAsync(ct);

        var changed = 0;
        foreach (var id in ids)
        {
            try
            {
                var outcome = await ReviewAsync(id, ct);
                if (outcome is not (TransferReviewOutcome.NothingToDo or TransferReviewOutcome.StillWaiting or TransferReviewOutcome.RevokeStillPending))
                {
                    changed++;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogError(ex, "Transfer review failed for EscrowId {EscrowId}; it is asked again next pass.", id);
            }
        }

        return changed;
    }

    public async Task<TransferReviewOutcome> ReviewAsync(Guid escrowId, CancellationToken ct)
    {
        var reference = await _db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Id == escrowId).Select(e => e.PaymentReference).SingleOrDefaultAsync(ct);
        await using var orderLock = await _db.AcquireResourceLockAsync("sepay:order:" + reference, ct);
        var escrow = await _db.EscrowTransactions
            .Include(e => e.Listing).ThenInclude(l => l.Event)
            .Include(e => e.Listing).ThenInclude(l => l.Tier)
            .Include(e => e.Buyer)
            .Include(e => e.Seller)
            .SingleOrDefaultAsync(e => e.Id == escrowId, ct);
        if (escrow is null)
        {
            return TransferReviewOutcome.NothingToDo;
        }

        if (escrow.Status == EscrowStatus.TransferNeedsReview)
        {
            return await DecideAsync(escrow, ct);
        }

        return escrow.OrganizerRevokePending
            ? await RevokeAsync(escrow, await OrderTransferCompleter.LoadOrderListingsAsync(_db, escrow, ct), ct)
            : TransferReviewOutcome.NothingToDo;
    }

    private async Task<TransferReviewOutcome> DecideAsync(EscrowTransaction escrow, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        // Rows from before BR-E08 have no start time (it stays empty, which is how they are told apart) and
        // used the older operation id. Their 30 minutes count from their last update.
        var legacy = IsLegacy(escrow);
        escrow.TransferReviewDecideAt ??= (escrow.TransferReviewStartedAt ?? escrow.UpdatedAt) + _decisionWindow;

        var listings = await OrderTransferCompleter.LoadOrderListingsAsync(_db, escrow, ct);
        var checks = new List<(ResaleListing Listing, OrganizerTransferCheck Check)>();
        foreach (var listing in listings)
        {
            checks.Add((listing, await _reconciler.CheckAsync(listing.Id, escrow.BuyerId, escrow.Id, legacy, ct)));
        }

        if (checks.All(c => c.Check.State == OrganizerTransferState.Transferred))
        {
            return await CompleteAsync(escrow, checks, ct);
        }

        var unknown = checks.Where(c => c.Check.State == OrganizerTransferState.Unknown).ToList();
        if (unknown.Count > 0 && now < escrow.TransferReviewDecideAt.Value)
        {
            escrow.TransferReviewNote = Cap($"Waiting for the organizer: {unknown[0].Check.Error} " +
                $"Asked again every minute; automatic full refund at {escrow.TransferReviewDecideAt.Value:yyyy-MM-dd HH:mm} UTC.");
            escrow.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            return TransferReviewOutcome.StillWaiting;
        }

        var moved = checks.Count(c => c.Check.State == OrganizerTransferState.Transferred);
        var revokeNeeded = unknown.Count > 0 || moved > 0;
        var note = unknown.Count > 0
            ? $"The organizer gave no clear answer by the deadline ({unknown[0].Check.Error}). Buyer refunded in full; the organizer is asked to revoke any ticket it issued."
            : moved > 0
                ? $"Partial transfer: the organizer moved {moved} of {checks.Count} tickets. Buyer refunded in full; the moved tickets are being revoked."
                : "The organizer confirmed no ticket was transferred. Buyer refunded in full; the tickets are back on sale.";

        await RefundAsync(escrow, listings, revokeNeeded, note, now, ct);
        if (unknown.Count > 0)
        {
            _logger.LogError(
                "BR-E08 deadline passed without an organizer answer. EscrowId={EscrowId} PaymentRef={PaymentRef}: refunded in full, revoke requested.",
                escrow.Id, escrow.PaymentReference);
        }
        else
        {
            _logger.LogWarning(
                "BR-E08 transfer not completed. EscrowId={EscrowId} PaymentRef={PaymentRef} Moved={Moved}/{Total}: refunded in full.",
                escrow.Id, escrow.PaymentReference, moved, checks.Count);
        }

        if (revokeNeeded)
        {
            await RevokeAsync(escrow, listings, ct);
        }

        return unknown.Count > 0 ? TransferReviewOutcome.RefundedAfterDeadline : TransferReviewOutcome.Refunded;
    }

    private async Task<TransferReviewOutcome> CompleteAsync(
        EscrowTransaction escrow,
        List<(ResaleListing Listing, OrganizerTransferCheck Check)> checks,
        CancellationToken ct)
    {
        var listings = checks.Select(c => c.Listing).ToList();
        var issued = checks
            .Select(c => new IssuedTicket(c.Listing.Id, c.Check.NewTicketCode!, c.Check.QrCodeData ?? c.Check.NewTicketCode!, c.Listing.SeatZone))
            .ToList();

        escrow.TransferReviewNote = Cap("The organizer confirmed every ticket was transferred. The order continued as a normal sale.");
        var released = await _completer.PersistAsync(escrow, listings, issued, escrow.BankTransactionReference, ct);
        _logger.LogInformation(
            "BR-E08 transfer confirmed by the organizer. EscrowId={EscrowId} PaymentRef={PaymentRef}: order locked for the settlement buffer.",
            escrow.Id, escrow.PaymentReference);
        await _completer.AnnounceAsync(escrow, listings, issued, released, escrow.PaymentReference ?? string.Empty, ct);
        return TransferReviewOutcome.Completed;
    }

    private async Task RefundAsync(
        EscrowTransaction escrow,
        List<ResaleListing> listings,
        bool revokeNeeded,
        string note,
        DateTimeOffset now,
        CancellationToken ct)
    {
        escrow.Status = EscrowStatus.RefundQueued;
        escrow.InSettlementBuffer = false;
        escrow.UnlockAt = null;
        escrow.NewTicketCode = null;
        escrow.QrCodeData = null;
        escrow.OrganizerRevokePending = revokeNeeded;
        escrow.TransferReviewNote = Cap(note);
        escrow.UpdatedAt = now;

        // Like an organizer rejection: the listings go back on sale, but only once the organizer is known to
        // hold no ticket for this buyer. Until then they stay Transacting, out of the market.
        if (!revokeNeeded)
        {
            await ReturnListingsToMarketAsync(escrow, listings, ct);
        }

        await _db.SaveChangesAsync(ct);

        if (_paymentNotifier != null)
        {
            foreach (var listing in listings)
            {
                await _paymentNotifier.NotifyHoldExpiredAsync(listing.Id, new
                {
                    listingId = listing.Id,
                    escrowId = escrow.Id,
                    paymentReference = escrow.PaymentReference,
                    escrowStatus = nameof(EscrowStatus.RefundQueued),
                    listingStatus = listing.ListingStatus.ToString(),
                    paymentReceived = true,
                    refundRequired = true,
                    statusMessage = "Payment received — refund required. The ticket transfer could not be confirmed; the full payment is queued for refund."
                }, ct);
            }
        }
    }

    private async Task<TransferReviewOutcome> RevokeAsync(EscrowTransaction escrow, List<ResaleListing> listings, CancellationToken ct)
    {
        var legacy = IsLegacy(escrow);
        OrganizerRevokeResult? problem = null;
        foreach (var listing in listings)
        {
            var result = await _reconciler.RevokeAsync(listing.Id, escrow.BuyerId, escrow.Id, legacy, ct);
            if (result.State != OrganizerRevokeState.Done && problem?.State != OrganizerRevokeState.Impossible)
            {
                problem = result;
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (problem is null)
        {
            escrow.OrganizerRevokePending = false;
            escrow.TransferReviewNote = Cap((escrow.TransferReviewNote ?? string.Empty) + " Revoke confirmed by the organizer; the tickets are back on sale.");
            escrow.UpdatedAt = now;
            await ReturnListingsToMarketAsync(escrow, listings, ct);
            await _db.SaveChangesAsync(ct);
            return TransferReviewOutcome.RevokeConfirmed;
        }

        if (problem.State == OrganizerRevokeState.Impossible)
        {
            // Nothing more Core can do on its own: the buyer was refunded and also got in with the ticket.
            escrow.OrganizerRevokePending = false;
            escrow.TransferReviewNote = Cap((escrow.TransferReviewNote ?? string.Empty) + $" ADMIN ACTION NEEDED: {problem.Error}");
            escrow.UpdatedAt = now;
            await _db.SaveChangesAsync(ct);
            _logger.LogError(
                "BR-E08 revoke impossible. EscrowId={EscrowId} PaymentRef={PaymentRef}: {Reason}",
                escrow.Id, escrow.PaymentReference, problem.Error);
            return TransferReviewOutcome.RevokeImpossible;
        }

        _logger.LogWarning(
            "BR-E08 revoke not confirmed yet. EscrowId={EscrowId}: {Reason}. Asked again next pass.",
            escrow.Id, problem.Error);
        return TransferReviewOutcome.RevokeStillPending;
    }

    private static string Cap(string note) => note.Length <= 1000 ? note : note[..997] + "...";

    private static bool IsLegacy(EscrowTransaction escrow) => escrow.TransferReviewStartedAt is null;

    private async Task ReturnListingsToMarketAsync(EscrowTransaction escrow, List<ResaleListing> listings, CancellationToken ct)
    {
        foreach (var listing in listings.Where(l => l.ListingStatus is ListingStatus.Transacting or ListingStatus.Sold))
        {
            listing.ListingStatus = ListingStatus.Verified;
        }

        if (escrow.BundleId.HasValue)
        {
            var ids = listings.Select(l => l.Id).ToList();
            var siblings = await _db.ResaleListings
                .Where(l => l.BundleId == escrow.BundleId && l.ListingStatus == ListingStatus.Transacting && !ids.Contains(l.Id))
                .ToListAsync(ct);
            if (siblings.Count > 0)
            {
                var protectedIds = await BundleHoldScope.GetProtectedListingIdsAsync(
                    _db, siblings.Select(s => s.Id).ToList(), escrow.Id, DateTimeOffset.UtcNow, ct);
                foreach (var sibling in siblings)
                {
                    if (!protectedIds.Contains(sibling.Id))
                    {
                        sibling.ListingStatus = ListingStatus.Verified;
                    }
                }
            }
        }
    }
}
