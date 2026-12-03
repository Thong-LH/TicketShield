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
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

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

    public ProcessSePayWebhookCommandHandler(
        ITicketShieldDbContext dbContext,
        IEmailTemplateService? emailTemplates = null,
        IEmailService? emailService = null,
        ILogger<ProcessSePayWebhookCommandHandler>? logger = null,
        ITicketVerificationService? ticketVerificationService = null,
        IPaymentRealtimeNotifier? paymentNotifier = null,
        IEscrowBufferSettings? bufferSettings = null)
    {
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

        // 2. Extract PaymentReference (Format: TS + 8 alphanumeric = 10 chars)
        string? paymentReference = null;
        if (!string.IsNullOrWhiteSpace(payload.Content))
        {
            var match = PaymentRefRegex.Match(payload.Content);
            if (match.Success)
            {
                paymentReference = match.Value.ToUpperInvariant();
            }
        }

        if (string.IsNullOrWhiteSpace(paymentReference) && !string.IsNullOrWhiteSpace(payload.Code))
        {
            var match = PaymentRefRegex.Match(payload.Code);
            if (match.Success)
            {
                paymentReference = match.Value.ToUpperInvariant();
            }
            else if (payload.Code.StartsWith("TS", StringComparison.OrdinalIgnoreCase) && payload.Code.Length == 10)
            {
                paymentReference = payload.Code.ToUpperInvariant();
            }
        }

        if (string.IsNullOrWhiteSpace(paymentReference))
        {
            throw new BusinessRuleViolationException("Unable to find a valid payment reference (format TSXXXXXXXX) in transaction content.");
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
            throw new NotFoundException("Escrow transaction", paymentReference);
        }

        var bankTxRef = string.IsNullOrWhiteSpace(payload.ReferenceCode)
            ? payload.Id.ToString()
            : payload.ReferenceCode;

        // 4. BR-E02: Payment Idempotency Check
        if ((!string.IsNullOrWhiteSpace(escrow.BankTransactionReference) &&
             string.Equals(escrow.BankTransactionReference, bankTxRef, StringComparison.OrdinalIgnoreCase)) ||
            escrow.Status == EscrowStatus.Locked ||
            escrow.Status == EscrowStatus.RefundQueued ||
            escrow.Status == EscrowStatus.TransferNeedsReview)
        {
            return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
                new ProcessSePayWebhookResponse
                {
                    EscrowId = escrow.Id,
                    ListingId = escrow.ListingId,
                    PaymentReference = escrow.PaymentReference ?? paymentReference,
                    EscrowStatus = escrow.Status.ToString(),
                    ListingStatus = escrow.Listing.ListingStatus.ToString(),
                    TransferAmount = payload.TransferAmount,
                    BankTransactionReference = bankTxRef,
                    IsIdempotentDuplicate = true
                },
                "This payment transaction has already been processed (Payment Idempotency).");
        }

        // 5. Validate Listing & Escrow status.
        // Cancelled holds still accept a late SePay credit so money is queued for refund
        // instead of throwing (buyer may transfer after clicking cancel).
        if (escrow.Status != EscrowStatus.Pending && escrow.Status != EscrowStatus.Cancelled && escrow.Status != EscrowStatus.Expired)
        {
            throw new BusinessRuleViolationException($"Escrow transaction is currently in '{escrow.Status}' status and cannot be locked.");
        }

        // 6. Validate Payment Amount
        if (payload.TransferAmount < escrow.TotalBuyerPaid)
        {
            throw new BusinessRuleViolationException(
                $"Payment amount ({payload.TransferAmount:N0} VNĐ) is less than total required amount ({escrow.TotalBuyerPaid:N0} VNĐ).");
        }

        // 7. Lock Escrow while THIS hold window is still open.
        // Do not require listing.Transacting: ExpiredHoldReleaseWorker can flip the listing
        // to Verified because an older Pending escrow expired, while this escrow is still live.
        var now = DateTimeOffset.UtcNow;
        var listingUnavailable =
            escrow.Listing.ListingStatus == ListingStatus.Sold ||
            escrow.Listing.ListingStatus == ListingStatus.Cancelled ||
            escrow.Listing.ListingStatus == ListingStatus.Expired;
        var holdStillValid =
            escrow.Status == EscrowStatus.Pending &&
            !listingUnavailable &&
            escrow.UnlockAt.HasValue &&
            escrow.UnlockAt.Value > now;

        if (!holdStillValid)
        {
            var pendingHold = escrow.Status == EscrowStatus.Pending;
            escrow.Status = EscrowStatus.RefundQueued;
            escrow.BankTransactionReference = bankTxRef;
            escrow.InSettlementBuffer = false;
            var pastResaleCutoff = escrow.Listing.Event != null &&
                escrow.Listing.Event.EventStartAt.AddHours(-2) <= now;
            var newStatus = pastResaleCutoff ? ListingStatus.Expired : ListingStatus.Verified;

            var affectedListingIds = new List<Guid> { escrow.ListingId };

            if (pendingHold && escrow.BundleId.HasValue)
            {
                var bundleListings = await _dbContext.ResaleListings
                    .Where(l => l.BundleId == escrow.BundleId && l.ListingStatus == ListingStatus.Transacting)
                    .ToListAsync(cancellationToken);
                foreach (var l in bundleListings)
                {
                    l.ListingStatus = newStatus;
                    if (!affectedListingIds.Contains(l.Id)) affectedListingIds.Add(l.Id);
                }
            }
            else if (pendingHold && escrow.Listing.ListingStatus == ListingStatus.Transacting)
            {
                escrow.Listing.ListingStatus = newStatus;
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            _logger?.LogWarning(
                "Late SePay payment queued for refund. EscrowId={EscrowId} BankTx={BankTx} PaymentRef={PaymentRef}",
                escrow.Id, bankTxRef, paymentReference);
            await TrySendLatePaymentEmailAsync(escrow, payload.TransferAmount, cancellationToken);

            if (pendingHold && _paymentNotifier != null)
            {
                foreach (var lId in affectedListingIds)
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
                    IsIdempotentDuplicate = false
                },
                "Payment arrived after reservation hold expired. Transaction has been queued for refund.");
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
                        IsIdempotentDuplicate = false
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
                    var otherBundleListings = await _dbContext.ResaleListings
                        .Where(l => l.BundleId == escrow.BundleId && l.ListingStatus == ListingStatus.Transacting)
                        .ToListAsync(cancellationToken);
                    foreach (var l in otherBundleListings)
                    {
                        l.ListingStatus = ListingStatus.Verified;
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
                        IsIdempotentDuplicate = false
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
                    IsIdempotentDuplicate = false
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
            IsIdempotentDuplicate = false
        };

        return ApiResponse<ProcessSePayWebhookResponse>.SuccessResponse(
            response,
            "Payment webhook processed successfully! Escrow locked and ticket purchase confirmed.");
    }

    /// <summary>The seller's own original ticket codes for the tickets sold in this order, never the buyer's new codes.</summary>
    public static string SellerTicketCodes(EscrowTransaction escrow, IReadOnlyList<ResaleListing> soldListings)
        => OrderTransferCompleter.SellerTicketCodes(escrow, soldListings);

    /// <summary>
    /// C5: the email names the amount received and the amount refunded, and they agree with what the refund
    /// worker sends: the order amount (TotalBuyerPaid). Money sent above the order amount is not refunded
    /// automatically (no ledger for unmatched money yet), so the email says so and how to get it back.
    /// </summary>
    public static string LatePaymentEmailHtml(string? buyerName, string? paymentReference, decimal received, decimal orderAmount)
    {
        var name = System.Net.WebUtility.HtmlEncode(buyerName ?? "there");
        var reference = System.Net.WebUtility.HtmlEncode(paymentReference ?? string.Empty);
        var extra = received - orderAmount;
        var extraLine = extra > 0
            ? $"<p>You sent {extra:N0} VNĐ more than the order amount. That extra is not part of this refund: reply to this email with your bank details and our team will return it.</p>"
            : string.Empty;
        return $"<p>Hello {name},</p>" +
            $"<p>We received {received:N0} VNĐ for transaction {reference} after the 10-minute hold window expired, so the ticket was not reserved for you.</p>" +
            $"<p>We are refunding the full order amount, {orderAmount:N0} VNĐ. You will get another email when the refund is sent.</p>" +
            extraLine;
    }

    private async Task TrySendLatePaymentEmailAsync(EscrowTransaction escrow, decimal transferAmount, CancellationToken cancellationToken)
    {
        if (_emailService is null)
        {
            return;
        }

        try
        {
            var buyerTo = string.IsNullOrWhiteSpace(escrow.RecipientEmail)
                ? escrow.Buyer.Email
                : escrow.RecipientEmail;
            await _emailService.SendEmailAsync(
                buyerTo,
                "TicketShield — Late payment received, refund in progress",
                LatePaymentEmailHtml(escrow.Buyer.FullName, escrow.PaymentReference, transferAmount, escrow.TotalBuyerPaid),
                cancellationToken);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to send late-payment email for EscrowId {EscrowId}", escrow.Id);
        }
    }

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
            var buyerPhone = escrow.Buyer?.PhoneNumber;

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
