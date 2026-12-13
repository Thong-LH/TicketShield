using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grpc.Core;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.EscrowBuffer.Models;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Domain.Entities;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;
using TicketShield.Application.Features.IncomingTransfers;

namespace TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;

public class ProcessSePayWebhookCommandHandler : IRequestHandler<ProcessSePayWebhookCommand, ApiResponse<ProcessSePayWebhookResponse>>
{
    private static readonly Regex PaymentRefRegex = new(@"TS[A-Z0-9]{8}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private readonly ITicketShieldDbContext _dbContext;
    private readonly ITicketVerificationService? _ticketVerificationService;
    private readonly IEmailTemplateService? _emailTemplates;
    private readonly IEmailService? _emailService;
    private readonly ILogger<ProcessSePayWebhookCommandHandler>? _logger;
    private readonly IPaymentRealtimeNotifier? _paymentNotifier;
    private readonly IEscrowBufferSettings? _bufferSettings;
    private readonly IAdminAlertService? _adminAlerts;
    private readonly ISePayTransactionVerifier? _sePayVerifier;

    public ProcessSePayWebhookCommandHandler(
        ITicketShieldDbContext dbContext,
        IEmailTemplateService? emailTemplates = null,
        IEmailService? emailService = null,
        ILogger<ProcessSePayWebhookCommandHandler>? logger = null,
        ITicketVerificationService? ticketVerificationService = null,
        IPaymentRealtimeNotifier? paymentNotifier = null,
        IEscrowBufferSettings? bufferSettings = null,
        IAdminAlertService? adminAlerts = null,
        ISePayTransactionVerifier? sePayVerifier = null)
    {
        _adminAlerts = adminAlerts;
        _sePayVerifier = sePayVerifier;
        _dbContext = dbContext;
        _emailTemplates = emailTemplates;
        _emailService = emailService;
        _logger = logger;
        _ticketVerificationService = ticketVerificationService;
        _paymentNotifier = paymentNotifier;
        _bufferSettings = bufferSettings;
    }

    public async Task<ApiResponse<ProcessSePayWebhookResponse>> Handle(ProcessSePayWebhookCommand request, CancellationToken cancellationToken)
    {
        var payload = request.Payload;

        // 1. Check inbound transfer: If transferType is specified, must be 'in'; or if transferAmount > 0
        var isTransferIn = string.Equals(payload.TransferType, "in", StringComparison.OrdinalIgnoreCase) ||
                           string.IsNullOrWhiteSpace(payload.TransferType) && payload.TransferAmount > 0;

        if (!isTransferIn)
        {
            return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
                new ProcessSePayWebhookResponse
                {
                    IsIdempotentDuplicate = false,
                    EscrowStatus = "Ignored",
                    ListingStatus = "Ignored"
                },
                "Webhook received but ignored because it is not an incoming payment transaction (transferType != 'in').");
        }

        var bankTxRef = string.IsNullOrWhiteSpace(payload.ReferenceCode)
            ? payload.Id.ToString(CultureInfo.InvariantCulture)
            : payload.ReferenceCode.Trim();

        // BR-E07: one ledger row per bank transfer. Calls about the same transfer wait for each other (D5).
        await using var transferLock = await _dbContext.AcquireResourceLockAsync("sepay:bank:" + bankTxRef, cancellationToken);
        var ledger = await _dbContext.IncomingTransfers.FirstOrDefaultAsync(t => t.BankReference == bankTxRef, cancellationToken);
        if (ledger != null && ledger.Id != request.IncomingTransferId)
        {
            // BR-E02: SePay sent the same transfer again. Answer with what it already became.
            var paidOrder = ledger.EscrowId is { } paidOrderId
                ? await _dbContext.EscrowTransactions.Include(e => e.Listing).FirstOrDefaultAsync(e => e.Id == paidOrderId, cancellationToken)
                : null;
            return LedgerAnswer(ledger, payload, bankTxRef, duplicate: true,
                "This payment transaction has already been processed (Payment Idempotency).", paidOrder);
        }

        if (ledger == null)
        {
            // Transfers applied before the ledger existed only left their bank reference on the order.
            var applied = await _dbContext.EscrowTransactions
                .Include(e => e.Listing)
                .FirstOrDefaultAsync(e => e.BankTransactionReference == bankTxRef, cancellationToken);
            if (applied != null)
            {
                return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
                    new ProcessSePayWebhookResponse
                    {
                        EscrowId = applied.Id,
                        ListingId = applied.ListingId,
                        PaymentReference = applied.PaymentReference ?? string.Empty,
                        EscrowStatus = applied.Status.ToString(),
                        ListingStatus = applied.Listing?.ListingStatus.ToString() ?? string.Empty,
                        TransferAmount = payload.TransferAmount,
                        BankTransactionReference = bankTxRef,
                        IsIdempotentDuplicate = true
                    },
                    "This payment transaction has already been processed (Payment Idempotency).");
            }

            ledger = new IncomingTransfer
            {
                Id = Guid.NewGuid(),
                BankReference = bankTxRef,
                SePayTransactionId = payload.Id,
                Gateway = Truncate(payload.Gateway, 100),
                AccountNumber = Truncate(payload.AccountNumber, 50),
                Amount = payload.TransferAmount,
                Content = Truncate(payload.Content, 1000) ?? string.Empty,
                TransactionDate = BankTime(payload.TransactionDate),
                IsSimulated = request.IsSimulated,
                RawPayload = JsonSerializer.Serialize(payload),
                MatchStatus = IncomingTransferStatus.Received,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _dbContext.IncomingTransfers.Add(ledger);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        var checkAnswer = await VerifyWithSePayAsync(ledger, payload, request, bankTxRef, cancellationToken);
        if (checkAnswer != null)
        {
            return checkAnswer;
        }

        // 2. Extract PaymentReference (Format: TS + 8 alphanumeric = 10 chars), or the code an admin matched.
        var paymentReference = string.IsNullOrWhiteSpace(request.ManualPaymentReference)
            ? ExtractPaymentReference(payload)
            : request.ManualPaymentReference.Trim().ToUpperInvariant();
        if (request.MatchedBy.HasValue)
        {
            ledger.MatchedBy = request.MatchedBy;
            ledger.MatchedAt = DateTimeOffset.UtcNow;
        }

        if (string.IsNullOrWhiteSpace(paymentReference))
        {
            return await RecordUnmatchedAsync(ledger, payload, bankTxRef, null,
                "No payment code (TSxxxxxxxx) in the transfer content.", cancellationToken);
        }

        // D5: two SePay calls for the same order (a retry racing the first call, or two transfers) run one
        // after the other. Without this both could read "not processed yet" and both lock or refund the order.
        await using var orderLock = await _dbContext.AcquireResourceLockAsync("sepay:order:" + paymentReference, cancellationToken);

        // 3. Find EscrowTransaction by PaymentReference
        var escrow = await _dbContext.EscrowTransactions
            .Include(e => e.Listing)
                .ThenInclude(l => l.Event)
            .Include(e => e.Listing)
                .ThenInclude(l => l.Tier)
            .Include(e => e.Buyer)
            .Include(e => e.Seller)
            .FirstOrDefaultAsync(e => e.PaymentReference == paymentReference, cancellationToken);

        if (escrow?.Listing != null && escrow.Listing.TicketId != Guid.Empty && escrow.Listing.Ticket == null)
        {
            escrow.Listing.Ticket = await _dbContext.Tickets
                .FirstOrDefaultAsync(t => t.Id == escrow.Listing.TicketId, cancellationToken);
        }

        if (escrow == null)
        {
            return await RecordUnmatchedAsync(ledger, payload, bankTxRef, paymentReference,
                $"No order has the payment code {paymentReference}.", cancellationToken);
        }

        ledger.PaymentReference = paymentReference;
        ledger.EscrowId = escrow.Id;

        // 4. The order already has its money (BR-E07): a second, different transfer is returned in full.
        if (escrow.Status != EscrowStatus.Pending && escrow.Status != EscrowStatus.Cancelled && escrow.Status != EscrowStatus.Expired)
        {
            QueueReturn(ledger, IncomingTransferStatus.Duplicate, payload.TransferAmount,
                $"Order {paymentReference} was already paid ({escrow.Status}). The whole transfer goes back to the sender.");
            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger?.LogWarning("Second transfer for an already paid order is returned. EscrowId={EscrowId} BankTx={BankTx}", escrow.Id, bankTxRef);
            await TryEmailBuyerAsync(escrow, "TicketShield — Extra payment returned",
                $"<p>We received {payload.TransferAmount:N0} VNĐ for order {Html(paymentReference)}, which was already paid. " +
                $"We are returning the whole {payload.TransferAmount:N0} VNĐ to the account it came from. Your order is not affected.</p>",
                cancellationToken);
            return LedgerAnswer(ledger, payload, bankTxRef, duplicate: true,
                "The order was already paid. This transfer is recorded and returned to the sender.", escrow);
        }

        // 6. Validate Payment Amount (BR-E07): too little never confirms the order; it is returned.
        var now = DateTimeOffset.UtcNow;
        if (payload.TransferAmount < escrow.TotalBuyerPaid)
        {
            var canPayAgain = escrow.Status == EscrowStatus.Pending && escrow.UnlockAt > now;
            QueueReturn(ledger, IncomingTransferStatus.Underpaid, payload.TransferAmount,
                $"Received {payload.TransferAmount:N0} of {escrow.TotalBuyerPaid:N0} VNĐ for {paymentReference}. The order is not confirmed and the transfer goes back to the sender.");
            await _dbContext.SaveChangesAsync(cancellationToken);
            await TryEmailBuyerAsync(escrow, "TicketShield — Payment amount too low, money returned",
                UnderpaymentEmailHtml(escrow.Buyer?.FullName, paymentReference, payload.TransferAmount, escrow.TotalBuyerPaid,
                    canPayAgain ? escrow.UnlockAt : null),
                cancellationToken);
            return LedgerAnswer(ledger, payload, bankTxRef, duplicate: false,
                $"Payment amount ({payload.TransferAmount:N0} VNĐ) is less than the order amount ({escrow.TotalBuyerPaid:N0} VNĐ). The order is not confirmed; the transfer is returned to the sender.",
                escrow);
        }

        // 7. Lock Escrow while THIS hold window is still open, judged by when the bank recorded the transfer
        // (D9 / BR-E01), not by when SePay called us. Do not require listing.Transacting:
        // ExpiredHoldReleaseWorker can flip the listing to Verified because an older Pending escrow expired.
        // A bank time before the order existed or in the future cannot be right (wrong clock or time zone):
        // then the time SePay called us is used.
        var paidAt = ledger.TransactionDate is { } bankTime && bankTime <= now && bankTime >= escrow.CreatedAt.AddMinutes(-5)
            ? bankTime
            : now;
        var orderListingIds = await BundleHoldScope.ResolveEscrowListingIdsAsync(_dbContext, escrow, cancellationToken);
        // Older checkouts could store the marketplace card's ticket as their primary listing.
        // Repair this order only when its own item rows identify a purchased ticket.
        if (!orderListingIds.Contains(escrow.ListingId))
        {
            var selected = await _dbContext.ResaleListings
                .Include(l => l.Event)
                .Include(l => l.Tier)
                .Where(l => l.EscrowListings.Any(link => link.EscrowId == escrow.Id))
                .OrderBy(l => l.CreatedAt).ThenBy(l => l.Id)
                .FirstOrDefaultAsync(cancellationToken);
            if (selected != null)
            {
                escrow.Listing = selected;
                escrow.ListingId = selected.Id;
            }
        }
        var eventCancelled = string.Equals(escrow.Listing.Event?.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);
        var listingUnavailable = eventCancelled || await _dbContext.ResaleListings
            .AnyAsync(l => orderListingIds.Contains(l.Id) && (l.ListingStatus == ListingStatus.Sold ||
                l.ListingStatus == ListingStatus.Cancelled || l.ListingStatus == ListingStatus.Expired), cancellationToken);
        var paidInTime = escrow.UnlockAt.HasValue && escrow.UnlockAt.Value > paidAt;
        var holdStillValid =
            paidInTime && !listingUnavailable &&
            (escrow.Status == EscrowStatus.Pending ||
             // Paid in time by the bank's clock, but the expiry worker ran before SePay called: still the
             // buyer's tickets as long as nobody else has taken them since. A hold closed before its own
             // expiry was closed on purpose (released/cancelled), so that money goes back.
             (escrow.Status == EscrowStatus.Expired && escrow.UnlockAt <= now &&
              await ListingsStillFreeForAsync(escrow, orderListingIds, now, cancellationToken)));

        if (!holdStillValid)
        {
            var pendingHold = escrow.Status == EscrowStatus.Pending;
            var extra = payload.TransferAmount - escrow.TotalBuyerPaid;
            // BR-E01: the buyer gets back what was received: the order amount through the order's refund,
            // and anything above it through the ledger.
            if (extra > 0)
            {
                QueueReturn(ledger, IncomingTransferStatus.Late, extra,
                    $"Arrived after the hold of {paymentReference} ended. The order amount is refunded with the order; the extra {extra:N0} VNĐ goes back here.");
            }
            else
            {
                ledger.MatchStatus = IncomingTransferStatus.Late;
                ledger.Resolution = $"Arrived after the hold of {paymentReference} ended. Refunded in full with the order.";
                ledger.UpdatedAt = now;
            }

            escrow.Status = EscrowStatus.RefundQueued;
            escrow.BankTransactionReference = bankTxRef;
            escrow.InSettlementBuffer = false;
            escrow.UpdatedAt = now;
            var cutoff = await CutoffAsync(cancellationToken);
            var pastResaleCutoff = escrow.Listing.Event != null &&
                escrow.Listing.Event.EventStartAt - cutoff <= now;
            var newStatus = eventCancelled ? ListingStatus.Cancelled :
                pastResaleCutoff ? ListingStatus.Expired : ListingStatus.Verified;

            var affectedListingIds = new List<Guid>();
            if (pendingHold)
            {
                // D6: only put back on the market the tickets this order still holds. A ticket another buyer
                // is holding right now stays with that buyer.
                var held = await _dbContext.ResaleListings
                    .Where(l => (orderListingIds.Contains(l.Id) || (escrow.BundleId.HasValue && l.BundleId == escrow.BundleId)) &&
                                l.ListingStatus == ListingStatus.Transacting)
                    .ToListAsync(cancellationToken);
                foreach (var l in held)
                {
                    if (await HeldByAnotherOrderAsync(escrow.Id, l.Id, now, cancellationToken))
                    {
                        continue;
                    }
                    l.ListingStatus = newStatus;
                    l.UpdatedAt = now;
                    affectedListingIds.Add(l.Id);
                }
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger?.LogWarning(
                "Late SePay payment queued for refund. EscrowId={EscrowId} BankTx={BankTx} PaymentRef={PaymentRef}",
                escrow.Id, bankTxRef, paymentReference);
            await TrySendLatePaymentEmailAsync(escrow, payload.TransferAmount, cancellationToken);

            if (pendingHold && _paymentNotifier != null)
            {
                foreach (var lId in affectedListingIds.DefaultIfEmpty(escrow.ListingId))
                {
                    await _paymentNotifier.NotifyHoldExpiredAsync(lId, new
                    {
                        listingId = lId,
                        escrowId = escrow.Id,
                        paymentReference = escrow.PaymentReference ?? paymentReference,
                        escrowStatus = nameof(EscrowStatus.RefundQueued),
                        listingStatus = newStatus.ToString(),
                        paymentReceived = true,
                        refundRequired = true,
                        statusMessage = "Payment received — refund required. The reservation expired before confirmation; the full payment is queued for refund."
                    }, cancellationToken);
                }
            }

            return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
                new ProcessSePayWebhookResponse
                {
                    EscrowId = escrow.Id,
                    ListingId = escrow.ListingId,
                    PaymentReference = escrow.PaymentReference ?? paymentReference,
                    EscrowStatus = nameof(EscrowStatus.RefundQueued),
                    ListingStatus = escrow.Listing.ListingStatus.ToString(),
                    TransferAmount = payload.TransferAmount,
                    BankTransactionReference = bankTxRef,
                    IsIdempotentDuplicate = false,
                    IncomingTransferId = ledger.Id,
                    MatchStatus = ledger.MatchStatus.ToString(),
                    RefundAmount = ledger.RefundAmount
                },
                "Payment arrived after reservation hold expired. Transaction has been queued for refund.");
        }

        // The money pays this order. Anything above the order amount goes back to the sender (BR-E07).
        var overpaid = payload.TransferAmount - escrow.TotalBuyerPaid;
        if (overpaid > 0)
        {
            QueueReturn(ledger, IncomingTransferStatus.Overpaid, overpaid,
                $"Paid order {paymentReference} ({escrow.TotalBuyerPaid:N0} VNĐ); the extra {overpaid:N0} VNĐ goes back to the sender.");
        }
        else
        {
            ledger.MatchStatus = IncomingTransferStatus.Matched;
            ledger.Resolution = $"Paid order {paymentReference}.";
            ledger.UpdatedAt = now;
        }
        await _dbContext.SaveChangesAsync(cancellationToken);
        if (overpaid > 0)
        {
            await TryEmailBuyerAsync(escrow, "TicketShield — Extra payment returned",
                $"<p>Order {Html(paymentReference)} costs {escrow.TotalBuyerPaid:N0} VNĐ and we received {payload.TransferAmount:N0} VNĐ. " +
                $"We are returning the extra {overpaid:N0} VNĐ to the account it came from.</p>",
                cancellationToken);
        }

        var issuedTickets = new List<IssuedTicket>();
        var listingsToTransfer = await OrderTransferCompleter.LoadOrderListingsAsync(_dbContext, escrow, cancellationToken);
        var completer = new OrderTransferCompleter(_dbContext, _emailTemplates, _emailService, _logger, _paymentNotifier, _bufferSettings);

        // =========================================================================
        // PHA 1 (External Only): Gọi gRPC BTC Organizer hoàn toàn trong bộ nhớ.
        // Tuyệt đối KHÔNG mutate entity trong DbContext ChangeTracker ở pha này.
        // =========================================================================
        try
        {
            foreach (var listing in listingsToTransfer)
            {
                var issued = await TransferOneAtOrganizerAsync(listing, escrow, cancellationToken);
                issuedTickets.Add(issued);
            }
        }
        catch (Exception ex)
        {
            var uncertain = IsUncertainTransferError(ex);

            if (uncertain || issuedTickets.Count > 0)
            {
                _logger?.LogError(ex,
                    "Partial Transfer or Ambiguous Timeout for EscrowId {EscrowId}. TransferredCount={Count}. Moving to TransferNeedsReview (NO AUTO-REFUND).",
                    escrow.Id, issuedTickets.Count);

                escrow.Status = EscrowStatus.TransferNeedsReview;
                escrow.TransferReviewStartedAt = DateTimeOffset.UtcNow;
                escrow.TransferReviewNote = issuedTickets.Count > 0
                    ? $"Organizer moved {issuedTickets.Count} of {listingsToTransfer.Count} tickets, then: {ex.GetType().Name}. Asking the organizer again."
                    : $"No clear answer from the organizer ({ex.GetType().Name}). Asking the organizer again.";
                escrow.BankTransactionReference = bankTxRef;
                escrow.InSettlementBuffer = false;
                escrow.UnlockAt = null;
                // BR-E08: no ticket code reaches the buyer while the order is undecided. If the order ends in a
                // refund the organizer revokes these tickets, and a code already used at the gate cannot be.
                // TransferReviewWorker reads the codes back from the organizer when it confirms the transfer.

                // Các vé còn lại giữ nguyên Transacting (không lên chợ) cho tới khi TransferReviewWorker quyết định.
                await _dbContext.SaveChangesAsync(cancellationToken);

                if (_paymentNotifier != null)
                {
                    foreach (var listing in listingsToTransfer)
                    {
                        await _paymentNotifier.NotifyHoldExpiredAsync(listing.Id, new
                        {
                            listingId = listing.Id,
                            escrowId = escrow.Id,
                            paymentReference = escrow.PaymentReference ?? paymentReference,
                            escrowStatus = nameof(EscrowStatus.TransferNeedsReview),
                            listingStatus = listing.ListingStatus.ToString(),
                            paymentReceived = true,
                            refundRequired = false,
                            statusMessage = "Payment received — confirming the ticket transfer with the organizer. Funds remain protected in escrow."
                        }, cancellationToken);
                    }
                }

                return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
                    new ProcessSePayWebhookResponse
                    {
                        EscrowId = escrow.Id,
                        ListingId = escrow.ListingId,
                        PaymentReference = escrow.PaymentReference ?? paymentReference,
                        EscrowStatus = nameof(EscrowStatus.TransferNeedsReview),
                        ListingStatus = escrow.Listing.ListingStatus.ToString(),
                        TransferAmount = payload.TransferAmount,
                        BankTransactionReference = bankTxRef,
                        IsIdempotentDuplicate = false,
                        IncomingTransferId = ledger.Id,
                        MatchStatus = ledger.MatchStatus.ToString(),
                        RefundAmount = ledger.RefundAmount
                    },
                    "Transaction requires review (TransferNeedsReview): Ticket transfer encountered a network error or partial transfer. Funds are held safely in escrow pending reconciliation.");
            }
            else
            {
                _logger?.LogError(ex,
                    "Saga Compensation Triggered: Transfer ownership failed for EscrowId {EscrowId} before any tickets were transferred. Rolling back listings to safe state and queueing full refund.",
                    escrow.Id);

                // Saga Compensation an toàn: 0 vé nào bị sang tên tại BTC Organizer
                foreach (var listing in listingsToTransfer)
                {
                    listing.ListingStatus = ListingStatus.Verified;
                }

                if (escrow.BundleId.HasValue)
                {
                    var transferredOrSelectedIds = listingsToTransfer.Select(l => l.Id).ToHashSet();
                    var otherBundleListings = await _dbContext.ResaleListings
                        .Where(l => l.BundleId == escrow.BundleId &&
                                    !transferredOrSelectedIds.Contains(l.Id) &&
                                    l.ListingStatus == ListingStatus.Transacting)
                        .ToListAsync(cancellationToken);
                    var nowComp = DateTimeOffset.UtcNow;
                    foreach (var l in otherBundleListings)
                    {
                        if (!await HeldByAnotherOrderAsync(escrow.Id, l.Id, nowComp, cancellationToken))
                        {
                            l.ListingStatus = ListingStatus.Verified;
                        }
                    }
                }

                escrow.Status = EscrowStatus.RefundQueued;
                escrow.BankTransactionReference = bankTxRef;
                escrow.InSettlementBuffer = false;
                escrow.UnlockAt = null;

                await _dbContext.SaveChangesAsync(cancellationToken);

                if (_paymentNotifier != null)
                {
                    foreach (var listing in listingsToTransfer)
                    {
                        await _paymentNotifier.NotifyHoldExpiredAsync(listing.Id, new
                        {
                            listingId = listing.Id,
                            escrowId = escrow.Id,
                            paymentReference = escrow.PaymentReference ?? paymentReference,
                            escrowStatus = nameof(EscrowStatus.RefundQueued),
                            listingStatus = ListingStatus.Verified.ToString(),
                            paymentReceived = true,
                            refundRequired = true,
                            statusMessage = "Payment received — refund required. Ticket ownership could not be transferred; the full payment is queued for refund."
                        }, cancellationToken);
                    }
                }

                return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
                    new ProcessSePayWebhookResponse
                    {
                        EscrowId = escrow.Id,
                        ListingId = escrow.ListingId,
                        PaymentReference = escrow.PaymentReference ?? paymentReference,
                        EscrowStatus = nameof(EscrowStatus.RefundQueued),
                        ListingStatus = ListingStatus.Verified.ToString(),
                        TransferAmount = payload.TransferAmount,
                        BankTransactionReference = bankTxRef,
                        IsIdempotentDuplicate = false,
                        IncomingTransferId = ledger.Id,
                        MatchStatus = ledger.MatchStatus.ToString(),
                        RefundAmount = ledger.RefundAmount
                    },
                    "Saga Compensation executed successfully: Ticket transfer failed; rolled back tickets and queued transaction for 100% refund.");
            }
        }

        // =========================================================================
        // PHA 2 (Persistence Only): Chỉ chạy khi 100% số vé trong danh sách đã cấp mã.
        // Lúc này mới cập nhật Entity, tạo Ticket mới cho Buyer và SaveChangesAsync.
        // =========================================================================
        var releasedSiblingListingIds = new List<Guid>();
        try
        {
            releasedSiblingListingIds = await completer.PersistAsync(escrow, listingsToTransfer, issuedTickets, bankTxRef, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogCritical(ex,
                "Phase 2 Persistence Failed for EscrowId {EscrowId} after successful Organizer transfer. Setting TransferNeedsReview for recovery worker.",
                escrow.Id);

            // B6: the failed save left its changes (sold listings, new tickets, Locked order) in the tracker.
            // Saving again on top of them would fail the same way. Drop them, read the order fresh and write
            // only the rescue state; TransferReviewWorker finishes the order once the organizer confirms.
            _dbContext.ChangeTracker.Clear();
            var rescued = await _dbContext.EscrowTransactions
                .Include(e => e.Listing)
                .FirstAsync(e => e.Id == escrow.Id, cancellationToken);
            rescued.Status = EscrowStatus.TransferNeedsReview;
            rescued.TransferReviewStartedAt = DateTimeOffset.UtcNow;
            rescued.TransferReviewNote = "Organizer moved every ticket but saving the order failed. Asking the organizer again to finish it.";
            rescued.BankTransactionReference = bankTxRef;
            rescued.InSettlementBuffer = false;
            rescued.UnlockAt = null;
            rescued.NewTicketCode = string.Join(",", issuedTickets.Select(t => t.NewCode));
            rescued.QrCodeData = string.Join(",", issuedTickets.Select(t => t.QrCodeData));
            rescued.UpdatedAt = DateTimeOffset.UtcNow;
            escrow = rescued;

            await _dbContext.SaveChangesAsync(cancellationToken);

            return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
                new ProcessSePayWebhookResponse
                {
                    EscrowId = escrow.Id,
                    ListingId = escrow.ListingId,
                    PaymentReference = escrow.PaymentReference ?? paymentReference,
                    EscrowStatus = nameof(EscrowStatus.TransferNeedsReview),
                    ListingStatus = escrow.Listing.ListingStatus.ToString(),
                    TransferAmount = payload.TransferAmount,
                    BankTransactionReference = bankTxRef,
                    IsIdempotentDuplicate = false,
                    IncomingTransferId = ledger.Id,
                    MatchStatus = ledger.MatchStatus.ToString(),
                    RefundAmount = ledger.RefundAmount
                },
                "Transaction requires review (TransferNeedsReview): Ticket transferred at Organizer but database save failed. Data preserved for recovery worker.");
        }
        await completer.AnnounceAsync(escrow, listingsToTransfer, issuedTickets, releasedSiblingListingIds, paymentReference, cancellationToken);

        var response = new ProcessSePayWebhookResponse
        {
            EscrowId = escrow.Id,
            ListingId = escrow.ListingId,
            PaymentReference = escrow.PaymentReference ?? paymentReference,
            EscrowStatus = escrow.Status.ToString(),
            ListingStatus = ListingStatus.Sold.ToString(),
            TransferAmount = payload.TransferAmount,
            BankTransactionReference = bankTxRef,
            IsIdempotentDuplicate = false,
            IncomingTransferId = ledger.Id,
            MatchStatus = ledger.MatchStatus.ToString(),
            RefundAmount = ledger.RefundAmount
        };

        return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
            response,
            "Payment webhook processed successfully! Escrow locked and ticket purchase confirmed.");
    }

    /// <summary>The seller's own original ticket codes for the tickets sold in this order, never the buyer's new codes.</summary>
    public static string SellerTicketCodes(EscrowTransaction escrow, IReadOnlyList<ResaleListing> soldListings)
        => OrderTransferCompleter.SellerTicketCodes(escrow, soldListings);

    /// <summary>
    /// BR-E01 / BR-E07: the email names the amount received and says all of it comes back: the order amount
    /// with the order's refund, anything above it through the incoming-money ledger.
    /// </summary>
    public static string LatePaymentEmailHtml(string? buyerName, string? paymentReference, decimal received, decimal orderAmount)
    {
        var name = System.Net.WebUtility.HtmlEncode(buyerName ?? "there");
        var reference = System.Net.WebUtility.HtmlEncode(paymentReference ?? string.Empty);
        var extra = received - orderAmount;
        var extraLine = extra > 0
            ? $"<p>That is the order amount, {orderAmount:N0} VNĐ, plus {extra:N0} VNĐ you sent above it. Both parts are returned.</p>"
            : string.Empty;
        return $"<p>Hello {name},</p>" +
            $"<p>We received {received:N0} VNĐ for transaction {reference} after the 10-minute hold window expired, so the ticket was not reserved for you.</p>" +
            $"<p>We are refunding everything we received, {received:N0} VNĐ, to the account it came from. You will get another email when the refund is sent.</p>" +
            extraLine;
    }

    /// <summary>BR-E07: an amount below the order amount never confirms the order; all of it goes back.</summary>
    public static string UnderpaymentEmailHtml(string? buyerName, string? paymentReference, decimal received, decimal orderAmount, DateTimeOffset? payAgainUntil)
    {
        var name = System.Net.WebUtility.HtmlEncode(buyerName ?? "there");
        var reference = System.Net.WebUtility.HtmlEncode(paymentReference ?? string.Empty);
        var again = payAgainUntil.HasValue
            ? $"<p>Your ticket is still held until {payAgainUntil.Value.ToOffset(TimeSpan.FromHours(7)):HH:mm} (Vietnam time). To buy it, transfer exactly {orderAmount:N0} VNĐ with the content {reference} before then.</p>"
            : "<p>The hold on your ticket has ended, so the ticket is no longer reserved for you.</p>";
        return $"<p>Hello {name},</p>" +
            $"<p>We received {received:N0} VNĐ for order {reference}, but the order costs {orderAmount:N0} VNĐ, so it was not confirmed.</p>" +
            $"<p>We are returning the {received:N0} VNĐ to the account it came from.</p>" + again;
    }

    private async Task TrySendLatePaymentEmailAsync(EscrowTransaction escrow, decimal transferAmount, CancellationToken cancellationToken)
        => await TryEmailBuyerAsync(escrow, "TicketShield — Late payment received, refund in progress",
            LatePaymentEmailHtml(escrow.Buyer?.FullName, escrow.PaymentReference, transferAmount, escrow.TotalBuyerPaid),
            cancellationToken);

    private async Task TryEmailBuyerAsync(EscrowTransaction escrow, string subject, string html, CancellationToken cancellationToken)
    {
        if (_emailService is null)
        {
            return;
        }

        try
        {
            var buyerTo = string.IsNullOrWhiteSpace(escrow.RecipientEmail)
                ? escrow.Buyer?.Email
                : escrow.RecipientEmail;
            if (string.IsNullOrWhiteSpace(buyerTo))
            {
                return;
            }
            if (_emailService is ITrackedEmailService trackedEmail)
            {
                await trackedEmail.SendTrackedEmailAsync(buyerTo, subject, html, "BuyerPaymentNotice", escrow.Id, cancellationToken);
            }
            else
            {
                await _emailService.SendEmailAsync(buyerTo, subject, html, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to send the payment email '{Subject}' for EscrowId {EscrowId}", subject, escrow.Id);
        }
    }

    /// <summary>SePay transactionDate is the bank's local time in Vietnam ("yyyy-MM-dd HH:mm:ss").</summary>
    public static DateTimeOffset? BankTime(string? transactionDate)
    {
        if (string.IsNullOrWhiteSpace(transactionDate))
        {
            return null;
        }

        var text = transactionDate.Trim();
        var vietnam = TimeSpan.FromHours(7);
        string[] local = ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ss.FFFFFFF", "dd/MM/yyyy HH:mm:ss"];
        if (DateTime.TryParseExact(text, local, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wallClock))
        {
            return new DateTimeOffset(DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified), vietnam).ToUniversalTime();
        }

        // An explicit offset or Z wins.
        if ((text.EndsWith('Z') || text.Contains('+') || text.LastIndexOf('-') > 10) &&
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset))
        {
            return withOffset.ToUniversalTime();
        }

        return null;
    }

    private static string? ExtractPaymentReference(SePayWebhookRequest payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.Content))
        {
            var match = PaymentRefRegex.Match(payload.Content);
            if (match.Success)
            {
                return match.Value.ToUpperInvariant();
            }
        }

        if (!string.IsNullOrWhiteSpace(payload.Code))
        {
            var match = PaymentRefRegex.Match(payload.Code);
            if (match.Success)
            {
                return match.Value.ToUpperInvariant();
            }
            if (payload.Code.StartsWith("TS", StringComparison.OrdinalIgnoreCase) && payload.Code.Length == 10)
            {
                return payload.Code.ToUpperInvariant();
            }
        }

        return null;
    }

    private static void QueueReturn(IncomingTransfer ledger, IncomingTransferStatus status, decimal amount, string resolution)
    {
        var now = DateTimeOffset.UtcNow;
        ledger.MatchStatus = status;
        ledger.Resolution = resolution;
        ledger.RefundAmount = amount;
        ledger.RefundStatus = amount > 0 ? IncomingRefundStatus.Queued : IncomingRefundStatus.None;
        ledger.RefundQueuedAt = amount > 0 ? now : null;
        ledger.UpdatedAt = now;
    }

    private async Task<ApiResponse<ProcessSePayWebhookResponse>> RecordUnmatchedAsync(
        IncomingTransfer ledger,
        SePayWebhookRequest payload,
        string bankTxRef,
        string? paymentReference,
        string why,
        CancellationToken cancellationToken)
    {
        var returnAt = ledger.CreatedAt + IncomingTransferRules.UnmatchedReturnAfter;
        ledger.PaymentReference = paymentReference;
        ledger.MatchStatus = IncomingTransferStatus.Unmatched;
        ledger.Resolution = $"{why} An admin can match it to an order until {returnAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm} (Vietnam time); after that it goes back to the sender.";
        ledger.UpdatedAt = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
        _logger?.LogWarning("Unmatched SePay transfer recorded. BankTx={BankTx} Amount={Amount} Why={Why}", bankTxRef, payload.TransferAmount, why);

        if (_adminAlerts != null)
        {
            await _adminAlerts.NotifyAdminsAsync(
                $"[TicketShield admin] Unmatched transfer {bankTxRef}",
                $"<p>SePay reported {payload.TransferAmount:N0} VNĐ (bank reference {Html(bankTxRef)}, content \"{Html(payload.Content)}\") that matches no order.</p>" +
                $"<p>{Html(why)}</p>" +
                $"<p>If the buyer sends a receipt, match it in Admin → Unmatched money before {returnAt.ToOffset(TimeSpan.FromHours(7)):dd/MM/yyyy HH:mm}. Otherwise it is returned to the sender automatically.</p>",
                cancellationToken);
        }

        return LedgerAnswer(ledger, payload, bankTxRef, duplicate: false,
            "Transfer recorded as unmatched: no order found. An admin can match it; otherwise it is returned to the sender after 72 hours.");
    }

    private static ApiResponse<ProcessSePayWebhookResponse> LedgerAnswer(
        IncomingTransfer ledger,
        SePayWebhookRequest payload,
        string bankTxRef,
        bool duplicate,
        string message,
        EscrowTransaction? escrow = null)
        => ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
            new ProcessSePayWebhookResponse
            {
                EscrowId = escrow?.Id ?? ledger.EscrowId ?? Guid.Empty,
                ListingId = escrow?.ListingId ?? Guid.Empty,
                PaymentReference = escrow?.PaymentReference ?? ledger.PaymentReference ?? string.Empty,
                EscrowStatus = escrow?.Status.ToString() ?? ledger.MatchStatus.ToString(),
                ListingStatus = escrow?.Listing?.ListingStatus.ToString() ?? string.Empty,
                TransferAmount = payload.TransferAmount,
                BankTransactionReference = bankTxRef,
                IsIdempotentDuplicate = duplicate,
                IncomingTransferId = ledger.Id,
                MatchStatus = ledger.MatchStatus.ToString(),
                RefundAmount = ledger.RefundAmount
            },
            message);

    /// <summary>
    /// D6: another order holds or bought this listing: a hold still running, or money already in
    /// (Locked, Releasing, Disputed, TransferNeedsReview).
    /// </summary>
    private async Task<bool> HeldByAnotherOrderAsync(Guid escrowId, Guid listingId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        return await BundleHoldScope.OrdersForListings(_dbContext, [listingId]).AnyAsync(e =>
            e.Id != escrowId &&
            ((e.Status == EscrowStatus.Pending && e.UnlockAt.HasValue && e.UnlockAt.Value > now) ||
             e.Status == EscrowStatus.Locked || e.Status == EscrowStatus.Releasing ||
             e.Status == EscrowStatus.Disputed || e.Status == EscrowStatus.TransferNeedsReview),
            cancellationToken);
    }

    private async Task<bool> ListingsStillFreeForAsync(EscrowTransaction escrow, IReadOnlyList<Guid> listingIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var statuses = await _dbContext.ResaleListings
            .Where(l => listingIds.Contains(l.Id))
            .Select(l => l.ListingStatus)
            .ToListAsync(cancellationToken);
        if (statuses.Count != listingIds.Count ||
            statuses.Any(s => s is not (ListingStatus.Verified or ListingStatus.Transacting)))
        {
            return false;
        }

        foreach (var id in listingIds)
        {
            if (await HeldByAnotherOrderAsync(escrow.Id, id, now, cancellationToken))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>BR-L04: how long before the event the market closes (admin Escrow Buffer setting, default 2 hours).</summary>
    private Task<TimeSpan> CutoffAsync(CancellationToken cancellationToken)
        => TicketShield.Application.Features.ResaleListings.Common.ResaleCutoff.GetAsync(_bufferSettings, cancellationToken);

    /// <summary>D15: filled in by the SePay check; returns an answer when the money must not be used yet.</summary>
    /// <summary>
    /// D15: ask SePay whether this transfer really exists with this amount before its money is used.
    /// Not found or different: rejected (fail closed) and admins are told. SePay unreachable: kept as
    /// "pending verification" and asked again by IncomingTransferWorker; its bank time still decides lateness.
    /// </summary>
    private async Task<ApiResponse<ProcessSePayWebhookResponse>?> VerifyWithSePayAsync(
        IncomingTransfer ledger,
        SePayWebhookRequest payload,
        ProcessSePayWebhookCommand request,
        string bankTxRef,
        CancellationToken cancellationToken)
    {
        if (_sePayVerifier is not { Enabled: true } || request.IsSimulated || ledger.IsSimulated || ledger.VerifiedAt.HasValue)
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var check = await _sePayVerifier.VerifyAsync(ledger.SePayTransactionId, bankTxRef, ledger.Amount, cancellationToken);
        ledger.VerificationAttempts++;
        ledger.UpdatedAt = now;
        if (check.Result == SePayVerificationResult.Verified)
        {
            ledger.VerifiedAt = now;
            ledger.NextVerificationAt = null;
            ledger.LastVerificationError = null;
            await _dbContext.SaveChangesAsync(cancellationToken);
            return null;
        }

        ledger.LastVerificationError = Truncate(check.Detail ?? check.Result.ToString(), 1000);
        if (check.Result == SePayVerificationResult.Unavailable)
        {
            ledger.MatchStatus = IncomingTransferStatus.PendingVerification;
            var wait = TimeSpan.FromMinutes(Math.Min(30, Math.Pow(2, Math.Min(ledger.VerificationAttempts - 1, 5))));
            ledger.NextVerificationAt = now + wait;
            await _dbContext.SaveChangesAsync(cancellationToken);
            if (ledger.VerificationAttempts == 5)
            {
                await NotifyAdminsAsync(
                    $"[TicketShield] SePay check still failing for transfer {bankTxRef}",
                    $"<p>A transfer of {ledger.Amount:N0} VNĐ (bank reference {Html(bankTxRef)}, content \"{Html(ledger.Content)}\") " +
                    $"could not be checked with SePay after {ledger.VerificationAttempts} tries: {Html(ledger.LastVerificationError)}.</p>" +
                    "<p>The money is not used until SePay confirms it. The system keeps asking.</p>",
                    cancellationToken);
            }

            return LedgerAnswer(ledger, payload, bankTxRef, duplicate: false,
                "Payment received but SePay could not confirm it yet. It will be checked again before it is used.");
        }

        ledger.MatchStatus = IncomingTransferStatus.Rejected;
        ledger.NextVerificationAt = null;
        ledger.Resolution = "SePay does not confirm this transfer, so it was not used: " + ledger.LastVerificationError;
        ledger.Resolution = Truncate(ledger.Resolution, 1000);
        await _dbContext.SaveChangesAsync(cancellationToken);
        _logger?.LogWarning("SePay webhook rejected: {BankTx} {Result} {Detail}", bankTxRef, check.Result, check.Detail);
        await NotifyAdminsAsync(
            $"[TicketShield] SePay webhook rejected: {bankTxRef}",
            $"<p>A webhook said {ledger.Amount:N0} VNĐ arrived (bank reference {Html(bankTxRef)}, content \"{Html(ledger.Content)}\"), " +
            $"but SePay does not confirm it: {Html(ledger.LastVerificationError)}.</p>" +
            "<p>No order was changed. Check SePay and the webhook secret.</p>",
            cancellationToken);
        return LedgerAnswer(ledger, payload, bankTxRef, duplicate: false,
            "Payment webhook rejected: SePay does not confirm this transaction.");
    }

    private async Task NotifyAdminsAsync(string subject, string html, CancellationToken cancellationToken)
    {
        if (_adminAlerts == null)
        {
            return;
        }

        try
        {
            await _adminAlerts.NotifyAdminsAsync(subject, html, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Admin alert failed: {Subject}", subject);
        }
    }

    private static string Html(string? text) => System.Net.WebUtility.HtmlEncode(text ?? string.Empty);

    private static string? Truncate(string? text, int max)
        => text == null ? null : text.Length <= max ? text : text[..max];

    private async Task<IssuedTicket> TransferOneAtOrganizerAsync(
        ResaleListing listing,
        EscrowTransaction escrow,
        CancellationToken cancellationToken)
    {
        string? currentNewCode = null;
        string? currentQrCode = null;

        // Call gRPC TransferOwnership to BTC Organizer (Issue 2)
        if (_ticketVerificationService != null)
        {
            var buyerName = escrow.RecipientName ?? escrow.Buyer?.FullName ?? "Buyer";
            var buyerEmail = escrow.RecipientEmail ?? escrow.Buyer?.Email ?? "buyer@ticketshield.vn";
            var buyerPhone = !string.IsNullOrWhiteSpace(escrow.RecipientPhone) ? escrow.RecipientPhone : escrow.Buyer?.PhoneNumber;

            var transferResponse = await _ticketVerificationService.TransferOwnershipByListingId(
                listing.Id,
                escrow.BuyerId,
                buyerEmail,
                buyerName,
                buyerPhone,
                cancellationToken);

            // Whitelist tightened (BE-12.1.3): Only Transferred or AlreadyTransferred are valid outcomes
            if (transferResponse != null &&
                (transferResponse.Outcome == TransferOutcome.Transferred ||
                 transferResponse.Outcome == TransferOutcome.AlreadyTransferred))
            {
                currentNewCode = transferResponse.NewTicket?.Ticket?.TicketCode;
                currentQrCode = transferResponse.NewTicket?.Ticket?.TicketCode;

                if (string.IsNullOrWhiteSpace(currentNewCode))
                {
                    throw new BusinessRuleViolationException(
                        $"Did not receive a new ticket code from Organizer for ticket {listing.OriginalTicketCode}. Transaction cancelled to protect buyer.");
                }
            }
            else
            {
                // US-12.2 (BE-12.2.2): BTC Organizer không xác nhận hoặc trả lỗi sang tên (kể cả Unspecified).
                // Triệt tiêu hoàn toàn hardcode string ATSH-GA-999 / ATSH-VIP-888.
                // TUYỆT ĐỐI KHÔNG fallback sang OriginalTicketCode cũ của Seller.
                // Kích hoạt Saga Compensation: rollback listing, hoàn tiền Buyer.
                throw new BusinessRuleViolationException(
                    $"Ticket transfer failed: Organizer did not confirm transfer session for ticket {listing.OriginalTicketCode}. Transaction cancelled to protect buyer.");
            }
        }
        else
        {
            // Khi _ticketVerificationService == null (môi trường test hoặc local fallback):
            // Sinh mã vé mới chuẩn hóa cấp cho Buyer, tuyệt đối KHÔNG cấp lại OriginalTicketCode cũ của Seller.
            currentNewCode = $"{listing.OriginalTicketCode}-TR-{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}";
            currentQrCode = currentNewCode;
        }

        if (string.IsNullOrWhiteSpace(currentNewCode))
        {
            throw new BusinessRuleViolationException($"Cannot determine a valid ticket code for ticket {listing.OriginalTicketCode}.");
        }

        return new IssuedTicket(listing.Id, currentNewCode, currentQrCode ?? currentNewCode, listing.SeatZone);
    }

    /// <summary>
    /// BR-E08 / A8: only a clear "no" from the organizer is a failure. A timeout, a dropped connection, a
    /// server crash or any error we cannot read may have moved the ticket anyway, so the order waits in
    /// TransferNeedsReview and Core asks the organizer again instead of refunding a ticket the buyer may own.
    /// </summary>
    public static bool IsUncertainTransferError(Exception ex)
    {
        switch (ex)
        {
            case BusinessRuleViolationException:
                return false; // Core refused the organizer's answer (no Transferred outcome, no new code).
            case RpcException rpc:
                return rpc.StatusCode is not (StatusCode.FailedPrecondition or StatusCode.NotFound or
                    StatusCode.PermissionDenied or StatusCode.InvalidArgument or StatusCode.Aborted or
                    StatusCode.AlreadyExists or StatusCode.Unauthenticated or StatusCode.ResourceExhausted or
                    StatusCode.Unimplemented or StatusCode.OutOfRange);
            case AggregateException { InnerExceptions.Count: 1 } aggregate:
                return IsUncertainTransferError(aggregate.InnerExceptions[0]);
            default:
                return true;
        }
    }
}
