using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;

public sealed class ResendSupportEmailCommandHandler(
    ITicketShieldDbContext db,
    IEmailService emailService,
    IEmailTemplateService? emailTemplates = null,
    ICurrentUserService? currentUser = null,
    TimeProvider? clock = null)
    : IRequestHandler<ResendSupportEmailCommand, ApiResponse<ResendSupportEmailResponse>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<ResendSupportEmailResponse>> Handle(ResendSupportEmailCommand request, CancellationToken cancellationToken)
    {
        var staffId = currentUser?.UserId ?? Guid.Empty;
        if (staffId == Guid.Empty) throw new UnauthorizedException("Staff sign-in required.");

        var entity = await db.SupportRequests
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
            ?? throw new NotFoundException("Support request", request.RequestId);

        var now = _clock.GetUtcNow();
        var customerEmail = entity.User?.Email?.Trim();

        // 1. Prefer an explicit or latest failed EmailDeliveryRecord for this customer
        Domain.Entities.EmailDeliveryRecord? emailRecord = null;
        if (request.EmailRecordId.HasValue)
        {
            emailRecord = await db.EmailDeliveryRecords
                .FirstOrDefaultAsync(e => e.Id == request.EmailRecordId.Value, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(customerEmail))
        {
            var lower = customerEmail.ToLowerInvariant();
            var candidates = await db.EmailDeliveryRecords
                .Where(e => e.RecipientEmail.ToLower() == lower)
                .ToListAsync(cancellationToken);
            emailRecord = candidates
                .OrderByDescending(e => e.Status is EmailDeliveryStatus.Failed or EmailDeliveryStatus.Exhausted)
                .ThenByDescending(e => e.CreatedAt)
                .FirstOrDefault();
        }

        string targetEmail;
        string subject;
        string htmlBody;

        if (emailRecord is not null)
        {
            targetEmail = emailRecord.RecipientEmail;
            subject = emailRecord.Subject;
            htmlBody = emailRecord.HtmlBody;
        }
        else if (entity.RelatedEscrowId.HasValue)
        {
            var escrow = await db.EscrowTransactions.AsNoTracking()
                .Include(e => e.Listing).ThenInclude(l => l.Event)
                .Include(e => e.Listing).ThenInclude(l => l.Tier)
                .Include(e => e.Buyer)
                .FirstOrDefaultAsync(e => e.Id == entity.RelatedEscrowId.Value, cancellationToken);

            if (escrow is null || string.IsNullOrWhiteSpace(escrow.NewTicketCode))
            {
                throw new BusinessRuleViolationException("No failed email record or issued ticket available to resend.");
            }

            targetEmail = !string.IsNullOrWhiteSpace(escrow.RecipientEmail) ? escrow.RecipientEmail : escrow.Buyer?.Email ?? customerEmail ?? string.Empty;
            subject = "TicketShield — Ticket Payment Confirmation (Resent)";
            var qrUrl = $"https://api.qrserver.com/v1/create-qr-code/?size=200x200&data={Uri.EscapeDataString(escrow.NewTicketCode)}";
            htmlBody = emailTemplates is not null && escrow.Listing?.Event is not null
                ? emailTemplates.GetBuyerTicketIssuedEmailHtml(
                    escrow.RecipientName ?? escrow.Buyer?.FullName ?? "Buyer",
                    escrow.Listing.Event.Name,
                    escrow.Listing.Event.EventStartAt.ToString("dd/MM/yyyy HH:mm"),
                    escrow.Listing.Event.Venue,
                    escrow.Listing.Tier?.TierName ?? string.Empty,
                    escrow.Listing.SeatZone ?? string.Empty,
                    escrow.NewTicketCode,
                    qrUrl,
                    escrow.PaymentReference ?? string.Empty,
                    escrow.TotalBuyerPaid)
                : $"<p>Your TicketShield ticket pass code: <strong>{escrow.NewTicketCode}</strong></p>";
        }
        else
        {
            throw new BusinessRuleViolationException("No failed email record or issued ticket available to resend.");
        }

        if (entity.Status is SupportRequestStatus.Resolved or SupportRequestStatus.Closed)
        {
            throw new BusinessRuleViolationException("Cannot resend email on a resolved or closed support request.");
        }

        if (entity.EmailResendCount >= SupportRequest.MaxEmailResendsPerRequest)
        {
            throw new BusinessRuleViolationException($"Email resend limit ({SupportRequest.MaxEmailResendsPerRequest}) reached for this support request.");
        }

        var sendResult = await emailService.TrySendEmailAsync(
            targetEmail,
            subject,
            htmlBody,
            persistFailureToOutbox: emailRecord is null,
            cancellationToken);

        var audit = entity.RecordEmailResend(staffId, targetEmail, now, sendResult.Sent, sendResult.ErrorMessage);
        db.SupportRequestMessages.Add(audit);

        if (emailRecord is not null)
        {
            emailRecord.AttemptCount++;
            emailRecord.UpdatedAt = now;
            if (sendResult.Sent)
            {
                emailRecord.Status = EmailDeliveryStatus.Sent;
                emailRecord.SentAt = now;
                emailRecord.NextRetryAt = null;
                emailRecord.LastError = null;
            }
            else
            {
                emailRecord.Status = EmailDeliveryStatus.Failed;
                emailRecord.MaxAttempts = Math.Max(emailRecord.MaxAttempts, emailRecord.AttemptCount + 1);
                emailRecord.NextRetryAt = now.AddSeconds(30);
                emailRecord.LastError = sendResult.ErrorMessage;
            }
        }

        await db.SaveChangesAsync(cancellationToken);

        var payload = new ResendSupportEmailResponse(
            targetEmail,
            Delivered: sendResult.Sent,
            QueuedForRetry: !sendResult.Sent,
            ErrorMessage: sendResult.ErrorMessage);

        var message = sendResult.Sent
            ? $"Email delivered to {targetEmail}."
            : $"SMTP delivery failed for {targetEmail}; queued for automatic retry.";

        return ApiResponse<ResendSupportEmailResponse>.SuccessResponse(payload, message);
    }
}
