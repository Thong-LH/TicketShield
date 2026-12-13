using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Admin.EscrowBuffer.Models;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;

/// <summary>
/// What happens once the organizer has moved every ticket of a paid order to the buyer: the order is
/// saved as sold and held for the settlement buffer, then the buyer and seller are told. The SePay webhook
/// runs it right after a clean transfer; the BR-E08 transfer review runs it when the organizer confirms a
/// transfer whose first answer was lost.
/// </summary>
public sealed class OrderTransferCompleter
{
    private readonly ITicketShieldDbContext _dbContext;
    private readonly IEmailTemplateService? _emailTemplates;
    private readonly IEmailService? _emailService;
    private readonly ILogger? _logger;
    private readonly IPaymentRealtimeNotifier? _paymentNotifier;
    private readonly IEscrowBufferSettings? _bufferSettings;

    public OrderTransferCompleter(
        ITicketShieldDbContext dbContext,
        IEmailTemplateService? emailTemplates = null,
        IEmailService? emailService = null,
        ILogger? logger = null,
        IPaymentRealtimeNotifier? paymentNotifier = null,
        IEscrowBufferSettings? bufferSettings = null)
    {
        _dbContext = dbContext;
        _emailTemplates = emailTemplates;
        _emailService = emailService;
        _logger = logger;
        _paymentNotifier = paymentNotifier;
        _bufferSettings = bufferSettings;
    }

    /// <summary>The tickets this order pays for, in the order the organizer is asked to move them.</summary>
    public static async Task<List<ResaleListing>> LoadOrderListingsAsync(
        ITicketShieldDbContext dbContext,
        EscrowTransaction escrow,
        CancellationToken cancellationToken)
    {
        List<ResaleListing> listings;

        // Query EscrowTransactionListings to get the exact listings held for this escrow
        var escrowSelectedListingIds = await dbContext.EscrowTransactionListings
            .Where(etl => etl.EscrowId == escrow.Id)
            .Select(etl => etl.ListingId)
            .ToListAsync(cancellationToken);

        if (escrowSelectedListingIds.Count > 0)
        {
            listings = await dbContext.ResaleListings
                .Include(l => l.Event)
                .Where(l => escrowSelectedListingIds.Contains(l.Id))
                .OrderBy(l => l.CreatedAt)
                .ThenBy(l => l.Id)
                .ToListAsync(cancellationToken);
        }
        else if (escrow.BundleId.HasValue)
        {
            var bundleListings = await dbContext.ResaleListings
                .Include(l => l.Event)
                .Where(l => l.BundleId == escrow.BundleId)
                .OrderBy(l => l.CreatedAt)
                .ThenBy(l => l.Id)
                .ToListAsync(cancellationToken);

            if (bundleListings.Count < 2 || bundleListings.Count > ResaleListing.MaxBundleTickets)
            {
                throw new BusinessRuleViolationException(
                    $"Invalid ticket bundle: requires 2 to {ResaleListing.MaxBundleTickets} actual tickets, but found {bundleListings.Count} tickets. Transaction rejected.");
            }

            listings = bundleListings;
        }
        else
        {
            listings = new List<ResaleListing> { escrow.Listing };
        }

        foreach (var l in listings)
        {
            if (l.Ticket == null && l.TicketId != Guid.Empty)
            {
                l.Ticket = await dbContext.Tickets.FirstOrDefaultAsync(t => t.Id == l.TicketId, cancellationToken);
            }
        }

        return listings;
    }

    /// <summary>
    /// PHA 2 (Persistence Only): every ticket has a new code at the organizer. Marks the listings sold,
    /// creates the buyer's tickets and holds the money for the settlement buffer. Throws if the save fails.
    /// Returns the unsold combo siblings that went back on the market.
    /// </summary>
    public async Task<List<Guid>> PersistAsync(
        EscrowTransaction escrow,
        IReadOnlyList<ResaleListing> listingsToTransfer,
        IReadOnlyList<IssuedTicket> issuedTickets,
        string? bankTransactionReference,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var releasedSiblingListingIds = new List<Guid>();
        foreach (var listing in listingsToTransfer)
        {
            var issued = issuedTickets.First(t => t.ListingId == listing.Id);
            listing.ListingStatus = ListingStatus.Sold;

            if (listing.Ticket != null)
            {
                listing.Ticket.Status = TicketStatus.Transferred;
                listing.Ticket.UpdatedAt = now;
            }

            // A failed save can still have written the buyer's ticket on its second try (the webhook saves
            // the review state with the same tracked changes), so finishing the order later never adds it twice.
            if (await _dbContext.Tickets.AnyAsync(t => t.TicketCode == issued.NewCode, cancellationToken))
            {
                continue;
            }

            var buyerTicket = new Ticket
            {
                Id = Guid.NewGuid(),
                EventId = listing.EventId,
                TierId = listing.TierId,
                CurrentOwnerId = escrow.BuyerId,
                TicketCode = issued.NewCode,
                OriginalPrice = listing.OriginalPrice,
                SeatZone = listing.SeatZone,
                Status = TicketStatus.Valid,
                PreviousTicketId = listing.TicketId,
                CreatedAt = now,
                UpdatedAt = now
            };
            await _dbContext.Tickets.AddAsync(buyerTicket, cancellationToken);
        }

        // D13: the order's own listing is only its anchor. In a combo the buyer may not have picked it, and then
        // it goes back on the market with the other unpicked tickets below instead of being marked sold.
        if (escrow.Listing != null && listingsToTransfer.Any(l => l.Id == escrow.Listing.Id))
        {
            escrow.Listing.ListingStatus = ListingStatus.Sold;
        }

        // Release remaining listings in the bundle that were held by this escrow and not protected by another buyer
        if (escrow.BundleId.HasValue)
        {
            var transferredListingIds = listingsToTransfer.Select(l => l.Id).ToList();
            var remainingBundleListings = await _dbContext.ResaleListings
                .Include(l => l.Event)
                .Where(l => l.BundleId == escrow.BundleId && !transferredListingIds.Contains(l.Id) && l.ListingStatus == ListingStatus.Transacting)
                .ToListAsync(cancellationToken);

            if (remainingBundleListings.Count > 0)
            {
                var remainingIds = remainingBundleListings.Select(r => r.Id).ToList();
                var protectedIds = await BundleHoldScope.GetProtectedListingIdsAsync(
                    _dbContext, remainingIds, escrow.Id, now, cancellationToken);
                var cutoff = await ResaleCutoff.GetAsync(_bufferSettings, cancellationToken);

                foreach (var remaining in remainingBundleListings)
                {
                    if (!protectedIds.Contains(remaining.Id))
                    {
                        var pastResaleCutoff = ResaleCutoff.IsPast(remaining.Event?.EventStartAt, cutoff, now);
                        remaining.ListingStatus = pastResaleCutoff ? ListingStatus.Expired : ListingStatus.Verified;
                        releasedSiblingListingIds.Add(remaining.Id);
                    }
                }
            }
        }

        escrow.Status = EscrowStatus.Locked;
        escrow.BankTransactionReference = bankTransactionReference;
        escrow.InSettlementBuffer = true;
        var clocks = _bufferSettings == null
            ? new EscrowBufferConfig()
            : await _bufferSettings.GetAsync(cancellationToken);
        escrow.UnlockAt = EscrowTransaction.ComputeSettlementUnlockAt(
            now,
            TimeSpan.FromSeconds(clocks.BufferSeconds));
        escrow.TransferredAt = now;
        // D4: the buyer may report a problem until the money is due to the seller.
        escrow.DisputeDeadline = escrow.UnlockAt;
        escrow.NewTicketCode = string.Join(",", issuedTickets.Select(t => t.NewCode));
        escrow.QrCodeData = string.Join(",", issuedTickets.Select(t => t.QrCodeData));

        await _dbContext.SaveChangesAsync(cancellationToken);
        return releasedSiblingListingIds;
    }

    /// <summary>Emails the buyer each ticket and the seller the sale, then pushes the realtime updates.</summary>
    public async Task AnnounceAsync(
        EscrowTransaction escrow,
        IReadOnlyList<ResaleListing> listingsToTransfer,
        IReadOnlyList<IssuedTicket> issuedTickets,
        IReadOnlyList<Guid> releasedSiblingListingIds,
        string paymentReference,
        CancellationToken cancellationToken)
    {
        await TrySendLockEmailsAsync(escrow, listingsToTransfer, issuedTickets, cancellationToken);

        if (_paymentNotifier == null)
        {
            return;
        }

        foreach (var listing in listingsToTransfer)
        {
            // No ticket code or QR data here: the realtime hub has no auth, so the seller's group and the public
            // listing group would receive the buyer's new ticket. The buyer reads it from My Tickets (signed in).
            var notificationPayload = new
            {
                listingId = listing.Id,
                sellerId = listing.SellerId,
                escrowId = escrow.Id,
                paymentReference = escrow.PaymentReference ?? paymentReference,
                escrowStatus = escrow.Status.ToString(),
                listingStatus = listing.ListingStatus.ToString(),
                totalBuyerPaid = escrow.TotalBuyerPaid
            };
            await _paymentNotifier.NotifyPaymentApprovedAsync(listing.Id, notificationPayload, cancellationToken);
            await _paymentNotifier.NotifyOrderSettledAsync(listing.Id, notificationPayload, cancellationToken);
            await _paymentNotifier.NotifyMarketplaceListingChangedAsync(
                new { listingId = listing.Id, bundleId = escrow.BundleId, listingStatus = ListingStatus.Sold.ToString() },
                cancellationToken);
        }

        foreach (var releasedId in releasedSiblingListingIds)
        {
            await _paymentNotifier.NotifyMarketplaceListingChangedAsync(
                new { listingId = releasedId, bundleId = escrow.BundleId, listingStatus = ListingStatus.Verified.ToString() },
                cancellationToken);
        }
    }

    /// <summary>
    /// Splits what the buyer paid across the issued tickets by their resale prices. Rounded to whole VND; the
    /// last ticket takes the rounding remainder so the shares always add up to the amount paid.
    /// </summary>
    public static IReadOnlyList<decimal> TicketShares(
        decimal totalPaid,
        IReadOnlyList<IssuedTicket> issuedTickets,
        IReadOnlyList<ResaleListing> listings)
    {
        if (issuedTickets.Count <= 1)
        {
            return issuedTickets.Select(_ => totalPaid).ToList();
        }

        var prices = issuedTickets
            .Select(t => listings.FirstOrDefault(l => l.Id == t.ListingId)?.ResalePrice ?? 0m)
            .ToList();
        var sum = prices.Sum();
        var shares = new List<decimal>(issuedTickets.Count);
        var given = 0m;
        for (var i = 0; i < prices.Count; i++)
        {
            var share = i == prices.Count - 1
                ? totalPaid - given
                : sum > 0
                    ? Math.Round(totalPaid * prices[i] / sum, MidpointRounding.AwayFromZero)
                    : Math.Round(totalPaid / prices.Count, MidpointRounding.AwayFromZero);
            shares.Add(share);
            given += share;
        }

        return shares;
    }

    private async Task TrySendLockEmailsAsync(
        EscrowTransaction escrow,
        IReadOnlyList<ResaleListing> soldListings,
        IReadOnlyList<IssuedTicket> issuedTickets,
        CancellationToken cancellationToken)
    {
        if (_emailService is null || _emailTemplates is null)
        {
            return;
        }

        try
        {
            var ev = escrow.Listing.Event;
            var buyerTo = string.IsNullOrWhiteSpace(escrow.RecipientEmail)
                ? escrow.Buyer.Email
                : escrow.RecipientEmail;

            // Gửi MỘT email cho MỖI vé thật: mỗi vé có mã và QR riêng, không gộp chuỗi.
            // Mỗi email ghi phần tiền của chính vé đó; cộng các email lại đúng bằng số đã trả (C5).
            var shares = TicketShares(escrow.TotalBuyerPaid, issuedTickets, soldListings);
            for (var issuedIndex = 0; issuedIndex < issuedTickets.Count; issuedIndex++)
            {
                var issued = issuedTickets[issuedIndex];

                // Gmail chặn ảnh base64 inline; qrserver.com trả về PNG qua HTTPS mọi client đều hiển thị được.
                var qrImageUrlForEmail = string.IsNullOrWhiteSpace(issued.QrCodeData)
                    ? string.Empty
                    : $"https://api.qrserver.com/v1/create-qr-code/?size=200x200&data={Uri.EscapeDataString(issued.QrCodeData)}";

                var buyerHtml = _emailTemplates.GetBuyerTicketIssuedEmailHtml(
                    escrow.Buyer.FullName,
                    ev.Name,
                    ev.EventStartAt.ToString("dd/MM/yyyy HH:mm"),
                    ev.Venue,
                    escrow.Listing.Tier?.TierName ?? string.Empty,
                    issued.SeatZone ?? string.Empty,
                    issued.NewCode,
                    qrImageUrlForEmail,
                    escrow.PaymentReference ?? string.Empty,
                    shares[issuedIndex]);

                var buyerSubject = issuedTickets.Count > 1
                    ? $"TicketShield — Ticket {issuedIndex + 1}/{issuedTickets.Count} issued"
                    : "TicketShield — Ticket Payment Confirmation";
                if (_emailService is ITrackedEmailService trackedBuyerEmail)
                {
                    await trackedBuyerEmail.SendTrackedEmailAsync(
                        buyerTo,
                        buyerSubject,
                        buyerHtml,
                        "BuyerTicketIssued",
                        escrow.Id,
                        cancellationToken);
                }
                else
                {
                    await _emailService.SendEmailAsync(
                        buyerTo,
                        buyerSubject,
                        buyerHtml,
                        cancellationToken);
                }
            }

            // The seller only ever sees their own old codes. The new codes belong to the buyer: whoever
            // holds one can walk through the gate with it, and a gate scan pays the seller at once.
            var originalTicketCodes = SellerTicketCodes(escrow, soldListings);

            var sellerHtml = _emailTemplates.GetSellerEscrowLockedEmailHtml(
                escrow.Seller.FullName,
                escrow.Buyer.FullName,
                originalTicketCodes,
                ev.Name,
                escrow.NetSellerPayout,
                escrow.PaymentReference ?? string.Empty);
            if (_emailService is ITrackedEmailService trackedSellerEmail)
            {
                await trackedSellerEmail.SendTrackedEmailAsync(
                    escrow.Seller.Email,
                    "TicketShield — Escrow Funds Secured",
                    sellerHtml,
                    "SellerEscrowLocked",
                    escrow.Id,
                    cancellationToken);
            }
            else
            {
                await _emailService.SendEmailAsync(
                    escrow.Seller.Email,
                    "TicketShield — Escrow Funds Secured",
                    sellerHtml,
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to send escrow confirmation emails for EscrowId {EscrowId}", escrow.Id);
        }
    }

    /// <summary>The seller's own original ticket codes for the tickets sold in this order, never the buyer's new codes.</summary>
    public static string SellerTicketCodes(EscrowTransaction escrow, IReadOnlyList<ResaleListing> soldListings)
    {
        var codes = soldListings
            .Select(l => l.OriginalTicketCode)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .ToList();
        return codes.Count > 0
            ? string.Join(", ", codes)
            : escrow.Listing?.OriginalTicketCode ?? string.Empty;
    }
}
