using System.Globalization;
using System.Net;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Disputes;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Events.Commands.CancelEvent;

/// <summary>
/// BR-L06 event cancellation. The event leaves the market and every resale of it is wound down:
/// listings nobody paid for are cancelled, holds waiting for payment are cancelled, paid orders whose
/// money the platform still holds are refunded 100% to the buyer (fees included), and orders whose seller
/// was already paid are listed for the admin (known limitation). Buyers and sellers are emailed.
/// Running it again is harmless: only what is still open changes.
/// </summary>
public class CancelEventCommandHandler : IRequestHandler<CancelEventCommand, ApiResponse<CancelEventResponse>>
{
    public const string CancelledStatus = "CANCELLED";

    private static readonly EscrowStatus[] HeldMoney =
        [EscrowStatus.Locked, EscrowStatus.TransferNeedsReview, EscrowStatus.Disputed];
    private static readonly EscrowStatus[] SellerPaid =
        [EscrowStatus.Releasing, EscrowStatus.Released];

    private readonly ITicketShieldDbContext _db;
    private readonly ITicketVerificationService? _verification;
    private readonly IEmailService? _email;
    private readonly ILogger<CancelEventCommandHandler>? _logger;

    public CancelEventCommandHandler(
        ITicketShieldDbContext db,
        ITicketVerificationService? verification = null,
        IEmailService? email = null,
        ILogger<CancelEventCommandHandler>? logger = null)
    {
        _db = db;
        _verification = verification;
        _email = email;
        _logger = logger;
    }

    public async Task<ApiResponse<CancelEventResponse>> Handle(CancelEventCommand request, CancellationToken cancellationToken)
    {
        var ev = await _db.Events.FirstOrDefaultAsync(e => e.Id == request.EventId, cancellationToken)
            ?? throw new NotFoundException("Event", request.EventId);
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "The organizer cancelled the event." : request.Reason.Trim();
        var now = DateTimeOffset.UtcNow;
        var response = new CancelEventResponse
        {
            EventId = ev.Id,
            EventName = ev.Name,
            WasAlreadyCancelled = string.Equals(ev.Status, CancelledStatus, StringComparison.OrdinalIgnoreCase)
        };

        // 1. Off the market first: publishing needs an UPCOMING event (TicketVerificationService).
        ev.Status = CancelledStatus;
        ev.UpdatedAt = now;
        await _db.SaveChangesAsync(cancellationToken);

        // 2. Orders of this event (by the order's own listing; a combo is always one event).
        var orders = await _db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Listing.EventId == ev.Id &&
                        (e.Status == EscrowStatus.Pending || HeldMoney.Contains(e.Status) || SellerPaid.Contains(e.Status)))
            .Select(e => new { e.Id, e.PaymentReference })
            .ToListAsync(cancellationToken);

        foreach (var order in orders)
        {
            // Wait for an in-flight payment/review, then classify its committed state, not the
            // snapshot taken before the organizer answered. The webhook holds this same lock.
            await using var orderLock = await _db.AcquireResourceLockAsync("sepay:order:" + order.PaymentReference, cancellationToken);
            var status = await _db.EscrowTransactions.AsNoTracking()
                .Where(e => e.Id == order.Id).Select(e => e.Status).SingleAsync(cancellationToken);
            if (status == EscrowStatus.Pending)
            {
                // A hold waiting for payment: money arriving later is refunded (BR-E07).
                response.CancelledHolds += await _db.EscrowTransactions
                    .Where(e => e.Id == order.Id && e.Status == EscrowStatus.Pending)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(e => e.Status, EscrowStatus.Cancelled)
                        .SetProperty(e => e.UnlockAt, (DateTimeOffset?)now)
                        .SetProperty(e => e.UpdatedAt, now), cancellationToken);
                continue;
            }

            if (await TryRefundAsync(order.Id, reason, request.Source, now, cancellationToken))
            {
                response.RefundedOrders.Add(await DescribeAsync(order.Id, cancellationToken));
            }
        }

        // Whatever the seller has been paid for (or is being paid for) is out of the platform's hands.
        var paidOut = await _db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Listing.EventId == ev.Id && SellerPaid.Contains(e.Status))
            .Select(e => e.Id)
            .ToListAsync(cancellationToken);
        foreach (var id in paidOut)
        {
            response.PaidOutOrders.Add(await DescribeAsync(id, cancellationToken));
        }

        // 3. Listings nobody paid for leave the market.
        var listings = await _db.ResaleListings
            .Where(l => l.EventId == ev.Id &&
                        (l.ListingStatus == ListingStatus.Verified || l.ListingStatus == ListingStatus.Transacting ||
                         l.ListingStatus == ListingStatus.Draft || l.ListingStatus == ListingStatus.Cancelled))
            .ToListAsync(cancellationToken);
        var listingIds = listings.Select(l => l.Id).ToList();
        var stillSold = await _db.EscrowTransactionListings
            .Where(link => listingIds.Contains(link.ListingId) && SellerPaid.Contains(link.Escrow.Status))
            .Select(link => link.ListingId)
            .ToListAsync(cancellationToken);
        var toUnlist = listings.Where(l => !stillSold.Contains(l.Id)).ToList();
        var newlyUnlisted = toUnlist.Where(l => l.ListingStatus != ListingStatus.Cancelled).ToList();
        foreach (var listing in toUnlist)
        {
            listing.ListingStatus = ListingStatus.Cancelled;
            listing.UpdatedAt = now;
        }
        await _db.SaveChangesAsync(cancellationToken);
        response.UnlistedListings = newlyUnlisted.Count;

        if (_verification != null)
        {
            foreach (var listing in toUnlist.Where(l => l.ListingStatus == ListingStatus.Cancelled))
            {
                try
                {
                    await _verification.CancelByListingId(listing.SellerId.ToString("D"), listing.Id, listing.Id.ToString("D"), cancellationToken);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    _logger?.LogWarning(ex, "Organizer did not unlock ticket {Code} of cancelled event {EventId}.", listing.OriginalTicketCode, ev.Id);
                    response.OrganizerFailures.Add(listing.OriginalTicketCode);
                }
            }
        }

        await NotifyAsync(ev, reason, response, newlyUnlisted, cancellationToken);
        _logger?.LogWarning(
            "Event {EventId} cancelled ({Source}): {Unlisted} listings unlisted, {Holds} holds cancelled, {Refunded} orders refunded, {PaidOut} paid-out orders need an admin.",
            ev.Id, request.Source, response.UnlistedListings, response.CancelledHolds, response.RefundedOrders.Count, response.PaidOutOrders.Count);

        return ApiResponse<CancelEventResponse>.SuccessResponse(response, "Event cancelled.");
    }

    /// <summary>
    /// Compare-and-set from a held-money status to RefundQueued, so an order the settlement worker is paying
    /// out at the same moment is never refunded too. A disputed order's dispute is closed as a refund.
    /// </summary>
    private async Task<bool> TryRefundAsync(Guid orderId, string reason, string source, DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(ct);
        var changed = await _db.EscrowTransactions
            .Where(e => e.Id == orderId && HeldMoney.Contains(e.Status))
            .ExecuteUpdateAsync(set => set
                .SetProperty(e => e.Status, EscrowStatus.RefundQueued)
                .SetProperty(e => e.InSettlementBuffer, false)
                .SetProperty(e => e.UpdatedAt, now), ct);
        if (changed != 1)
        {
            await transaction.RollbackAsync(ct);
            return false;
        }

        var order = await _db.EscrowTransactions.AsNoTracking().FirstAsync(e => e.Id == orderId, ct);
        var dispute = await _db.Disputes.FirstOrDefaultAsync(d => d.EscrowId == orderId, ct);
        if (dispute is { Status: DisputeStatus.Open or DisputeStatus.UnderReview })
        {
            dispute.Status = DisputeStatus.Resolved;
            dispute.Resolution = DisputeResolution.RefundBuyer;
            dispute.RefundAmount = order.TotalBuyerPaid;
            dispute.ResolvedBySystem = true;
            dispute.ResolvedBy = await SystemAccountAsync(now, ct);
            dispute.ResolvedAt = now;
            dispute.AdminNotes = $"Event cancelled ({source}): {reason}";
            dispute.UpdatedAt = now;
        }
        else if (dispute is { Resolution: DisputeResolution.RefundBuyer })
        {
            // An earlier partial refund decision: the whole order is refunded now.
            dispute.RefundAmount = order.TotalBuyerPaid;
            dispute.UpdatedAt = now;
        }

        await _db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task<Guid> SystemAccountAsync(DateTimeOffset now, CancellationToken ct)
    {
        var id = DisputeAutoResolution.SystemUserId;
        if (!await _db.ShadowUsers.AnyAsync(u => u.Id == id, ct) &&
            !_db.ShadowUsers.Local.Any(u => u.Id == id))
        {
            _db.ShadowUsers.Add(new ShadowUser
            {
                Id = id,
                Email = DisputeAutoResolution.SystemEmail,
                FullName = DisputeAutoResolution.SystemName,
                Role = UserRole.Admin,
                IsActive = false,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        return id;
    }

    private async Task<CancelledEventOrderDto> DescribeAsync(Guid orderId, CancellationToken ct)
    {
        return await _db.EscrowTransactions.AsNoTracking()
            .Where(e => e.Id == orderId)
            .Select(e => new CancelledEventOrderDto
            {
                OrderId = e.Id,
                PaymentReference = e.PaymentReference,
                Status = e.Status.ToString(),
                TotalBuyerPaid = e.TotalBuyerPaid,
                NetSellerPayout = e.NetSellerPayout,
                PayoutStatus = e.PayoutTransaction != null ? e.PayoutTransaction.Status.ToString() : null,
                BuyerEmail = e.Buyer.Email,
                SellerEmail = e.Seller.Email
            })
            .FirstAsync(ct);
    }

    private async Task NotifyAsync(
        Event ev, string reason, CancelEventResponse response, IReadOnlyList<ResaleListing> unlisted, CancellationToken ct)
    {
        if (_email == null)
        {
            return;
        }

        var name = WebUtility.HtmlEncode(ev.Name);
        var why = WebUtility.HtmlEncode(reason);
        foreach (var order in response.RefundedOrders)
        {
            await SendAsync(order.BuyerEmail, $"TicketShield — {ev.Name} was cancelled: full refund",
                $"<p>The event <b>{name}</b> was cancelled ({why}).</p>" +
                $"<p>Your order {WebUtility.HtmlEncode(order.PaymentReference)} is refunded in full: " +
                $"<b>{Money(order.TotalBuyerPaid)}</b>, service fee included. The refund is being sent to your bank account.</p>", ct);
            await SendAsync(order.SellerEmail, $"TicketShield — {ev.Name} was cancelled: sale refunded",
                $"<p>The event <b>{name}</b> was cancelled ({why}).</p>" +
                $"<p>Order {WebUtility.HtmlEncode(order.PaymentReference)} is refunded to the buyer, so no payout will be made for it.</p>", ct);
        }

        foreach (var order in response.PaidOutOrders)
        {
            await SendAsync(order.BuyerEmail, $"TicketShield — {ev.Name} was cancelled",
                $"<p>The event <b>{name}</b> was cancelled ({why}).</p>" +
                $"<p>The seller of your order {WebUtility.HtmlEncode(order.PaymentReference)} had already been paid. " +
                "Our support team will contact you about this order.</p>", ct);
        }

        var sellers = await _db.ShadowUsers.AsNoTracking()
            .Where(u => unlisted.Select(l => l.SellerId).Contains(u.Id))
            .Select(u => new { u.Id, u.Email })
            .ToListAsync(ct);
        foreach (var seller in sellers)
        {
            var count = unlisted.Count(l => l.SellerId == seller.Id);
            await SendAsync(seller.Email, $"TicketShield — {ev.Name} was cancelled: listings removed",
                $"<p>The event <b>{name}</b> was cancelled ({why}).</p>" +
                $"<p>{count} of your listings for this event were taken off the market.</p>", ct);
        }
    }

    private async Task SendAsync(string to, string subject, string html, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(to))
        {
            return;
        }
        try
        {
            await _email!.SendEmailAsync(to, subject, html, ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Event cancellation email to {Email} failed.", to);
        }
    }

    private static string Money(decimal amount) =>
        amount.ToString("#,0", CultureInfo.InvariantCulture) + " VND";
}
