using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportDetail;

public sealed class GetStaffSupportDetailQueryHandler(
    ITicketShieldDbContext db,
    ITicketVerificationService? verificationService = null,
    TimeProvider? clock = null,
    ISupportAutoClosePolicy? autoClosePolicy = null,
    ILogger<GetStaffSupportDetailQueryHandler>? logger = null)
    : IRequestHandler<GetStaffSupportDetailQuery, ApiResponse<StaffSupportDetailDto>>
{
    private static readonly TimeSpan DuplicateSendCooldown = TimeSpan.FromSeconds(15);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISupportAutoClosePolicy _autoClosePolicy = autoClosePolicy ?? SupportAutoClosePolicy.Default;

    public async Task<ApiResponse<StaffSupportDetailDto>> Handle(
        GetStaffSupportDetailQuery request,
        CancellationToken cancellationToken)
    {
        var entity = await db.SupportRequests.AsNoTracking()
            .Include(r => r.User)
            .Include(r => r.AssignedStaff)
            .Include(r => r.Messages)
                .ThenInclude(m => m.Sender)
            .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
            ?? throw new NotFoundException("Support request", request.RequestId);

        var now = _clock.GetUtcNow();
        var statusBlockedReason = SupportOrderLookup.GetNonActionableReason(entity.Status);
        var isActionableStatus = statusBlockedReason is null;

        // 1. Resolve related Escrow strictly for this customer & request (never pick an arbitrary historical order).
        var escrow = await SupportOrderLookup.FindLinkedEscrowAsync(db, entity, includeDetails: true, cancellationToken);

        // 2. Incoming transfers (SePay truth)
        var effectivePayRef = entity.PaymentReference ?? escrow?.PaymentReference;
        var incomingEntities = new List<IncomingTransfer>();
        if (escrow is not null || !string.IsNullOrWhiteSpace(effectivePayRef))
        {
            incomingEntities = await db.IncomingTransfers.AsNoTracking()
                .Where(t => (escrow != null && t.EscrowId == escrow.Id)
                         || (!string.IsNullOrWhiteSpace(effectivePayRef) && t.PaymentReference == effectivePayRef))
                .ToListAsync(cancellationToken);
        }

        var incomingDtos = incomingEntities
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new StaffSupportIncomingTransferDto(
                Id: t.Id,
                SePayTransactionId: t.SePayTransactionId,
                BankReference: t.BankReference,
                Amount: t.Amount,
                AmountDelta: escrow is not null ? t.Amount - escrow.TotalBuyerPaid : 0m,
                Content: t.Content,
                MatchStatus: t.MatchStatus.ToString(),
                RefundStatus: t.RefundStatus.ToString(),
                TransactionDate: t.TransactionDate))
            .ToList();

        // 3. Linked & legacy view-only Email records for valid customer recipients
        var validRecipients = SupportOrderLookup.GetValidCustomerEmailRecipients(entity, escrow);
        var validRecipientsLower = validRecipients.Select(r => r.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var resendCapReached = entity.EmailResendCount >= SupportRequest.MaxEmailResendsPerRequest;

        var emailRecords = validRecipientsLower.Count == 0
            ? new List<EmailDeliveryRecord>()
            : await db.EmailDeliveryRecords.AsNoTracking()
                .Where(e =>
                    (e.RelatedEntityId == entity.Id)
                    || (escrow != null && e.RelatedEntityId == escrow.Id)
                    || (e.RelatedEntityId == null && validRecipientsLower.Contains(e.RecipientEmail.ToLower())))
                .ToListAsync(cancellationToken);

        var emailDtos = emailRecords
            .Where(e => validRecipients.Contains(e.RecipientEmail.Trim()))
            .OrderByDescending(e => e.RelatedEntityId.HasValue)
            .ThenByDescending(e => e.CreatedAt)
            .Take(15)
            .Select(e =>
            {
                var isLinked = SupportOrderLookup.IsEmailRecordLinkedToRequest(e, entity, escrow);
                var isSupportNotification = string.Equals(e.Category, "SupportReply", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.Category, "SupportResolved", StringComparison.OrdinalIgnoreCase);
                var isInFlight = e.Status == EmailDeliveryStatus.Pending;
                var inCooldown = e.Status == EmailDeliveryStatus.Sent
                    && e.SentAt.HasValue
                    && now - e.SentAt.Value < DuplicateSendCooldown;

                var itemDisabledReason = statusBlockedReason
                    ?? (resendCapReached ? $"Resend limit ({SupportRequest.MaxEmailResendsPerRequest}/{SupportRequest.MaxEmailResendsPerRequest}) reached."
                    : isSupportNotification ? "Support chat notification emails are excluded from manual resend."
                    : !isLinked ? "Legacy email has no verified order/request link (view only)."
                    : isInFlight ? "Email is currently being sent."
                    : inCooldown ? "Email was just sent; please wait a moment."
                    : null);

                var orderRef = escrow is not null && e.RelatedEntityId == escrow.Id
                    ? escrow.PaymentReference
                    : null;

                return new StaffSupportEmailRecordDto(
                    Id: e.Id,
                    RecipientEmail: e.RecipientEmail,
                    MaskedRecipientEmail: SupportMapper.MaskEmail(e.RecipientEmail),
                    Subject: e.Subject,
                    Category: e.Category,
                    OrderReference: orderRef,
                    Status: e.Status.ToString(),
                    AttemptCount: e.AttemptCount,
                    MaxAttempts: e.MaxAttempts,
                    LastError: e.LastError,
                    NextRetryAt: e.NextRetryAt,
                    SentAt: e.SentAt,
                    CreatedAt: e.CreatedAt,
                    IsLinked: isLinked,
                    CanResend: itemDisabledReason is null,
                    ResendDisabledReason: itemDisabledReason);
            })
            .ToList();

        StaffSupportIssuedTicketTargetDto? issuedTicketTarget = null;
        if (escrow is not null
            && escrow.BuyerId == entity.UserId
            && !string.IsNullOrWhiteSpace(escrow.NewTicketCode))
        {
            var ticketRecipient = !string.IsNullOrWhiteSpace(escrow.RecipientEmail)
                ? escrow.RecipientEmail.Trim()
                : escrow.Buyer?.Email ?? entity.User?.Email ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(ticketRecipient))
            {
                issuedTicketTarget = new StaffSupportIssuedTicketTargetDto(
                    EscrowId: escrow.Id,
                    PaymentReference: escrow.PaymentReference,
                    TicketCode: escrow.NewTicketCode,
                    MaskedRecipientEmail: SupportMapper.MaskEmail(ticketRecipient));
            }
        }

        // 4. Active verification sessions owned by customer (if seller) with per-ticket blocking checks
        var activeVerifications = new List<StaffSupportVerificationDto>();
        var verificationServiceUnavailable = false;
        if (verificationService is not null)
        {
            try
            {
                var sessions = await verificationService.GetActiveSessions(entity.UserId.ToString("D"), cancellationToken);
                foreach (var s in sessions)
                {
                    var ageMin = Math.Max(0, (int)(now - s.UpdatedAt).TotalMinutes);
                    string? sessionDisabledReason = statusBlockedReason;
                    if (sessionDisabledReason is null && !SupportVerificationGuard.IsUnlockableState(s.State))
                    {
                        sessionDisabledReason = $"Session is already in {s.State} state.";
                    }
                    if (sessionDisabledReason is null)
                    {
                        sessionDisabledReason = await SupportVerificationGuard.GetBlockingReasonForTicketAsync(
                            db, entity, s.TicketCode, cancellationToken);
                    }

                    activeVerifications.Add(new StaffSupportVerificationDto(
                        VerificationId: s.VerificationId,
                        TicketCode: s.TicketCode,
                        State: s.State,
                        AgeMinutes: ageMin,
                        MinutesUntilAutoRelease: Math.Max(0, 30 - ageMin),
                        CanUnlock: sessionDisabledReason is null,
                        UnlockDisabledReason: sessionDisabledReason));
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                verificationServiceUnavailable = true;
                logger?.LogWarning(ex, "Verification service unavailable while loading support context for request {RequestId}.", entity.Id);
            }
        }

        // 5. Related Dispute & unified conversion eligibility
        var disputeEligibility = await SupportOrderLookup.EvaluateDisputeConversionAsync(
            db, entity, preloadedEscrow: escrow, preloadedDispute: escrow?.Dispute, cancellationToken);
        var relatedDispute = disputeEligibility.ExistingDispute;

        var disputeDto = relatedDispute is null
            ? null
            : new StaffSupportDisputeSummaryDto(
                relatedDispute.Id,
                relatedDispute.DisputeCode,
                relatedDispute.Status.ToString(),
                relatedDispute.Resolution?.ToString(),
                relatedDispute.CreatedAt);

        // 6. Unified order timeline
        var timeline = BuildTimeline(escrow, incomingEntities, relatedDispute);

        var unlockSoonWarning = escrow is not null
            && escrow.Status == EscrowStatus.Locked
            && escrow.UnlockAt.HasValue
            && escrow.UnlockAt.Value > now
            && (escrow.UnlockAt.Value - now) <= TimeSpan.FromHours(6);

        var escrowDto = escrow is null
            ? null
            : new StaffSupportEscrowSummaryDto(
                EscrowId: escrow.Id,
                ListingId: escrow.ListingId,
                EventName: escrow.Listing?.Event?.Name ?? string.Empty,
                Status: escrow.Status.ToString(),
                PaymentReference: escrow.PaymentReference,
                TotalBuyerPaid: escrow.TotalBuyerPaid,
                NetSellerPayout: escrow.NetSellerPayout,
                UnlockAt: escrow.UnlockAt,
                TransferredAt: escrow.TransferredAt,
                TransferReviewNote: escrow.TransferReviewNote,
                NewTicketCode: escrow.NewTicketCode,
                PayoutStatus: escrow.PayoutTransaction?.Status.ToString(),
                PayoutRetryCount: escrow.PayoutTransaction?.RetryCount ?? 0,
                PayoutLastError: escrow.PayoutTransaction?.LastErrorMessage,
                MaskedPayoutAccount: SupportMapper.MaskAccount(escrow.PayoutTransaction?.RecipientAccountNumber),
                PayoutAccountName: escrow.PayoutTransaction?.RecipientAccountName,
                IsUnlockSoonWarning: unlockSoonWarning);

        // 7. Customer history metrics
        var totalOrders = await db.EscrowTransactions.AsNoTracking()
            .CountAsync(e => e.BuyerId == entity.UserId || e.SellerId == entity.UserId, cancellationToken);
        var totalSupport = await db.SupportRequests.AsNoTracking()
            .CountAsync(r => r.UserId == entity.UserId, cancellationToken);
        var totalDisputes = await db.Disputes.AsNoTracking()
            .CountAsync(d => d.BuyerId == entity.UserId, cancellationToken);

        // 8. Action eligibility with explicit reasons (consistent with command handlers)
        var resendableEmailCount = emailDtos.Count(e => e.CanResend);
        var canResend = isActionableStatus && !resendCapReached && resendableEmailCount > 0;
        var resendReason = statusBlockedReason
            ?? (resendCapReached ? $"Resend limit ({SupportRequest.MaxEmailResendsPerRequest}/{SupportRequest.MaxEmailResendsPerRequest}) reached."
            : resendableEmailCount > 0 ? null
            : escrow is null && emailDtos.Count == 0 ? "No order linked to this request."
            : emailDtos.Count > 0 ? "Only unlinked legacy emails found (view only)."
            : "No linked email records found for this order or request.");

        var canSendIssuedTicket = isActionableStatus && !resendCapReached && issuedTicketTarget is not null;
        var sendIssuedTicketReason = statusBlockedReason
            ?? (resendCapReached ? $"Resend limit ({SupportRequest.MaxEmailResendsPerRequest}/{SupportRequest.MaxEmailResendsPerRequest}) reached."
            : escrow is null ? "No order linked to this request."
            : escrow.BuyerId != entity.UserId ? "Only the buyer's order can receive an issued ticket email."
            : string.IsNullOrWhiteSpace(escrow.NewTicketCode) ? "No issued ticket available on the linked order."
            : null);

        var unlockableCount = activeVerifications.Count(v => v.CanUnlock);
        var canUnlock = isActionableStatus && !verificationServiceUnavailable && unlockableCount > 0;
        var unlockReason = statusBlockedReason
            ?? (verificationServiceUnavailable ? "Ticket verification service is temporarily unavailable."
            : activeVerifications.Count == 0 ? "No active verification lock found for this customer."
            : unlockableCount == 0 ? activeVerifications.First().UnlockDisabledReason ?? "All active sessions are currently blocked."
            : null);

        var context = new StaffSupportContext360Dto(
            Timeline: timeline,
            Escrow: escrowDto,
            IncomingTransfers: incomingDtos,
            RecentEmails: emailDtos,
            ActiveVerifications: activeVerifications,
            RelatedDispute: disputeDto,
            CustomerTotalOrders: totalOrders,
            CustomerTotalSupportRequests: totalSupport,
            CustomerTotalDisputes: totalDisputes,
            Eligibility: new StaffSupportActionEligibilityDto(
                CanResendEmail: canResend,
                ResendEmailDisabledReason: resendReason,
                CanSendIssuedTicketEmail: canSendIssuedTicket,
                SendIssuedTicketEmailDisabledReason: sendIssuedTicketReason,
                IssuedTicketEmailTarget: issuedTicketTarget,
                CanUnlockTicket: canUnlock,
                UnlockTicketDisabledReason: unlockReason,
                VerificationServiceUnavailable: verificationServiceUnavailable,
                CanConvertToDispute: disputeEligibility.CanStaffConvert,
                ConvertToDisputeDisabledReason: disputeEligibility.StaffDisabledReason));

        return ApiResponse<StaffSupportDetailDto>.SuccessResponse(
            new StaffSupportDetailDto(
                SupportMapper.ToDetail(
                    entity,
                    includeInternal: true,
                    after: request.After,
                    afterId: request.AfterId,
                    now: now,
                    autoClosePolicy: _autoClosePolicy,
                    canApproveDisputeConversion: disputeEligibility.CanBuyerApprove,
                    relatedDisputeCode: relatedDispute?.DisputeCode),
                context),
            "Staff support detail retrieved successfully.");
    }

    private static List<StaffSupportTimelineStepDto> BuildTimeline(
        EscrowTransaction? escrow,
        List<IncomingTransfer> transfers,
        Dispute? dispute)
    {
        var steps = new List<StaffSupportTimelineStepDto>();
        if (escrow is null) return steps;

        steps.Add(new StaffSupportTimelineStepDto("Order Hold Created", "Done", escrow.CreatedAt, escrow.PaymentReference));

        var firstTransfer = transfers.OrderBy(t => t.CreatedAt).FirstOrDefault();
        if (firstTransfer is not null)
        {
            steps.Add(new StaffSupportTimelineStepDto(
                "SePay Bank Transfer",
                firstTransfer.MatchStatus.ToString(),
                firstTransfer.TransactionDate ?? firstTransfer.CreatedAt,
                $"{firstTransfer.Amount:N0} VND ({firstTransfer.BankReference})"));
        }

        steps.Add(new StaffSupportTimelineStepDto(
            "Ownership Transfer (Organizer)",
            escrow.TransferredAt.HasValue ? "Transferred" : escrow.Status.ToString(),
            escrow.TransferredAt,
            escrow.NewTicketCode ?? escrow.TransferReviewNote));

        if (dispute is not null)
        {
            steps.Add(new StaffSupportTimelineStepDto(
                $"Dispute {dispute.DisputeCode}",
                dispute.Status.ToString(),
                dispute.CreatedAt,
                dispute.Resolution?.ToString()));
        }

        if (escrow.PayoutTransaction is not null)
        {
            steps.Add(new StaffSupportTimelineStepDto(
                "Seller Payout",
                escrow.PayoutTransaction.Status.ToString(),
                escrow.PayoutTransaction.ProcessedAt ?? escrow.PayoutTransaction.UpdatedAt,
                escrow.PayoutTransaction.LastErrorMessage));
        }

        return steps;
    }
}
