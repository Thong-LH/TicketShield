using MediatR;
using Microsoft.EntityFrameworkCore;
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
    TimeProvider? clock = null)
    : IRequestHandler<GetStaffSupportDetailQuery, ApiResponse<StaffSupportDetailDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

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

        // 1. Resolve related Escrow (by RelatedEscrowId, PaymentReference, or RelatedListingId)
        EscrowTransaction? escrow = null;
        if (entity.RelatedEscrowId.HasValue)
        {
            escrow = await db.EscrowTransactions.AsNoTracking()
                .Include(e => e.Listing).ThenInclude(l => l.Event)
                .Include(e => e.PayoutTransaction)
                .Include(e => e.Dispute)
                .FirstOrDefaultAsync(e => e.Id == entity.RelatedEscrowId.Value, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(entity.PaymentReference))
        {
            var payRef = entity.PaymentReference.Trim();
            escrow = await db.EscrowTransactions.AsNoTracking()
                .Include(e => e.Listing).ThenInclude(l => l.Event)
                .Include(e => e.PayoutTransaction)
                .Include(e => e.Dispute)
                .FirstOrDefaultAsync(e => e.PaymentReference == payRef, cancellationToken);
        }
        else if (entity.RelatedListingId.HasValue)
        {
            var escrows = await db.EscrowTransactions.AsNoTracking()
                .Include(e => e.Listing).ThenInclude(l => l.Event)
                .Include(e => e.PayoutTransaction)
                .Include(e => e.Dispute)
                .Where(e => e.ListingId == entity.RelatedListingId.Value)
                .ToListAsync(cancellationToken);
            escrow = escrows.OrderByDescending(e => e.CreatedAt).FirstOrDefault();
        }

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

        // 3. Recent Email Outbox records for customer
        var customerEmail = entity.User?.Email?.Trim().ToLowerInvariant();
        var emailDtos = string.IsNullOrWhiteSpace(customerEmail)
            ? new List<StaffSupportEmailRecordDto>()
            : (await db.EmailDeliveryRecords.AsNoTracking()
                    .Where(e => e.RecipientEmail.ToLower() == customerEmail)
                    .ToListAsync(cancellationToken))
                .OrderByDescending(e => e.CreatedAt)
                .Take(10)
                .Select(e => new StaffSupportEmailRecordDto(
                    Id: e.Id,
                    RecipientEmail: e.RecipientEmail,
                    Subject: e.Subject,
                    Status: e.Status.ToString(),
                    AttemptCount: e.AttemptCount,
                    MaxAttempts: e.MaxAttempts,
                    LastError: e.LastError,
                    NextRetryAt: e.NextRetryAt,
                    SentAt: e.SentAt))
                .ToList();

        // 4. Active verification sessions owned by customer (if seller)
        var activeVerifications = new List<StaffSupportVerificationDto>();
        if (verificationService is not null)
        {
            try
            {
                var sessions = await verificationService.GetActiveSessions(entity.UserId.ToString("D"), cancellationToken);
                activeVerifications = sessions.Select(s =>
                {
                    var ageMin = Math.Max(0, (int)(now - s.UpdatedAt).TotalMinutes);
                    return new StaffSupportVerificationDto(
                        VerificationId: s.VerificationId,
                        TicketCode: s.TicketCode,
                        State: s.State,
                        AgeMinutes: ageMin,
                        MinutesUntilAutoRelease: Math.Max(0, 30 - ageMin));
                }).ToList();
            }
            catch
            {
                // Ignore if organizer verification service is disabled in current environment
            }
        }

        // 5. Related Dispute
        Dispute? relatedDispute = escrow?.Dispute;
        if (relatedDispute is null && entity.RelatedDisputeId.HasValue)
        {
            relatedDispute = await db.Disputes.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Id == entity.RelatedDisputeId.Value, cancellationToken);
        }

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

        // 8. Action eligibility with clear disabled reasons
        var isClosedOrResolved = entity.Status is SupportRequestStatus.Resolved or SupportRequestStatus.Closed;
        var canResend = !isClosedOrResolved
            && entity.EmailResendCount < SupportRequest.MaxEmailResendsPerRequest
            && (emailDtos.Count > 0 || (escrow is not null && !string.IsNullOrWhiteSpace(escrow.NewTicketCode)));
        var resendReason = isClosedOrResolved ? "Ticket is already resolved or closed."
            : entity.EmailResendCount >= SupportRequest.MaxEmailResendsPerRequest ? "Resend limit (3) reached."
            : (emailDtos.Count == 0 && (escrow is null || string.IsNullOrWhiteSpace(escrow.NewTicketCode))) ? "No failed email or issued ticket found to resend."
            : null;

        var hasUnlockTarget = !string.IsNullOrWhiteSpace(entity.RelatedVerificationId) || activeVerifications.Count > 0;
        var hasBlockingEscrow = escrow is not null && escrow.Status is EscrowStatus.Pending or EscrowStatus.Locked or EscrowStatus.TransferNeedsReview;
        var canUnlock = !isClosedOrResolved && hasUnlockTarget && !hasBlockingEscrow;
        var unlockReason = isClosedOrResolved ? "Ticket is already resolved or closed."
            : !hasUnlockTarget ? "No active verification lock found for this customer."
            : hasBlockingEscrow ? $"Blocked: active order is in {escrow!.Status} state."
            : null;

        var canConvert = !isClosedOrResolved
            && escrow is not null
            && escrow.Status == EscrowStatus.Locked
            && relatedDispute is null
            && entity.BuyerConfirmedDisputeConvert;
        var convertReason = isClosedOrResolved ? "Ticket is already resolved or closed."
            : escrow is null ? "No linked order found."
            : relatedDispute is not null ? $"Dispute {relatedDispute.DisputeCode} already exists."
            : escrow.Status != EscrowStatus.Locked ? $"Order status is {escrow.Status} (must be Locked)."
            : !entity.BuyerConfirmedDisputeConvert ? "Waiting for customer confirmation before converting to Dispute."
            : null;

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
                canResend, resendReason,
                canUnlock, unlockReason,
                canConvert, convertReason));

        return ApiResponse<StaffSupportDetailDto>.SuccessResponse(
            new StaffSupportDetailDto(SupportMapper.ToDetail(entity, includeInternal: true, after: request.After), context),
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
