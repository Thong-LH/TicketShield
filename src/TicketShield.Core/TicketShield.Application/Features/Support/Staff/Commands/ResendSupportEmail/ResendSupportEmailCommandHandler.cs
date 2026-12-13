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
    TimeProvider? clock = null,
    ISupportRealtimeNotifier? realtimeNotifier = null)
    : IRequestHandler<ResendSupportEmailCommand, ApiResponse<ResendSupportEmailResponse>>
{
    private static readonly TimeSpan DuplicateSendCooldown = TimeSpan.FromSeconds(15);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<ResendSupportEmailResponse>> Handle(
        ResendSupportEmailCommand request,
        CancellationToken cancellationToken)
    {
        var staffId = currentUser?.UserId ?? Guid.Empty;
        if (staffId == Guid.Empty) throw new UnauthorizedException("Staff sign-in required.");

        var isStaff = string.Equals(currentUser?.Role, "Admin", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(currentUser?.Role, "Moderator", StringComparison.OrdinalIgnoreCase);
        if (!isStaff)
        {
            throw new ForbiddenAccessException("Moderator or Admin role is required.");
        }

        await using var requestLock = await db.AcquireResourceLockAsync($"support-email:{request.RequestId:D}", cancellationToken);

        var entity = await db.SupportRequests
            .Include(r => r.User)
            .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
            ?? throw new NotFoundException("Support request", request.RequestId);

        if (!SupportOrderLookup.IsStaffActionableStatus(entity.Status))
        {
            throw new BusinessRuleViolationException(
                SupportOrderLookup.GetNonActionableReason(entity.Status)
                ?? "Cannot send email in the current support request status.");
        }

        if (entity.EmailResendCount >= SupportRequest.MaxEmailResendsPerRequest)
        {
            throw new BusinessRuleViolationException(
                $"Email resend limit ({SupportRequest.MaxEmailResendsPerRequest}) reached for this support request.");
        }

        var mode = (request.Mode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(mode))
        {
            throw new BusinessRuleViolationException(
                $"Email mode is required ('{SupportEmailActionModes.ResendRecord}' or '{SupportEmailActionModes.SendIssuedTicket}').");
        }

        var now = _clock.GetUtcNow();
        var includeOrderDetails = mode.Equals(SupportEmailActionModes.SendIssuedTicket, StringComparison.OrdinalIgnoreCase);
        var linkedEscrow = await SupportOrderLookup.FindLinkedEscrowAsync(db, entity, includeDetails: includeOrderDetails, cancellationToken);
        var validRecipients = SupportOrderLookup.GetValidCustomerEmailRecipients(entity, linkedEscrow);

        if (mode.Equals(SupportEmailActionModes.ResendRecord, StringComparison.OrdinalIgnoreCase))
        {
            return await HandleResendExistingRecordAsync(entity, linkedEscrow, validRecipients, request.EmailRecordId, staffId, now, cancellationToken);
        }

        if (mode.Equals(SupportEmailActionModes.SendIssuedTicket, StringComparison.OrdinalIgnoreCase))
        {
            return await HandleSendIssuedTicketAsync(entity, linkedEscrow, request.EscrowId, staffId, now, cancellationToken);
        }

        throw new BusinessRuleViolationException($"Unsupported email action mode '{request.Mode}'.");
    }

    private async Task<ApiResponse<ResendSupportEmailResponse>> HandleResendExistingRecordAsync(
        SupportRequest entity,
        EscrowTransaction? linkedEscrow,
        HashSet<string> validRecipients,
        Guid? emailRecordId,
        Guid staffId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (!emailRecordId.HasValue || emailRecordId.Value == Guid.Empty)
        {
            throw new BusinessRuleViolationException("An explicit emailRecordId is required to resend an email.");
        }

        await using var recordLock = await db.AcquireResourceLockAsync($"email-record:{emailRecordId.Value:D}", cancellationToken);

        var emailRecord = await db.EmailDeliveryRecords
            .FirstOrDefaultAsync(e => e.Id == emailRecordId.Value, cancellationToken)
            ?? throw new NotFoundException("Email delivery record", emailRecordId.Value);

        if (!emailRecord.RelatedEntityId.HasValue)
        {
            throw new BusinessRuleViolationException("Legacy email has no verified order or request link and is view-only.");
        }

        if (!SupportOrderLookup.IsEmailRecordLinkedToRequest(emailRecord, entity, linkedEscrow))
        {
            throw new ForbiddenAccessException("Selected email record does not belong to this support request or its linked order.");
        }

        var targetEmail = emailRecord.RecipientEmail.Trim();
        if (string.IsNullOrWhiteSpace(targetEmail) || !validRecipients.Contains(targetEmail))
        {
            throw new ForbiddenAccessException("Selected email recipient does not belong to this customer.");
        }

        if (emailRecord.Status == EmailDeliveryStatus.Pending)
        {
            throw new BusinessRuleViolationException("This email is already being sent. Please wait for the current attempt to finish.");
        }

        if (emailRecord.Status == EmailDeliveryStatus.Sent
            && emailRecord.SentAt.HasValue
            && now - emailRecord.SentAt.Value < DuplicateSendCooldown)
        {
            throw new BusinessRuleViolationException("This email was just sent. Please wait a few seconds before sending again.");
        }

        // Hold off EmailRetryWorker while staff actively sends this record.
        emailRecord.Status = EmailDeliveryStatus.Pending;
        emailRecord.NextRetryAt = null;
        emailRecord.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        var sendResult = await emailService.TrySendEmailAsync(
            targetEmail,
            emailRecord.Subject,
            emailRecord.HtmlBody,
            persistFailureToOutbox: false,
            cancellationToken);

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

        var audit = entity.RecordEmailResend(staffId, SupportMapper.MaskEmail(targetEmail), now, sendResult.Sent, sendResult.ErrorMessage);
        db.SupportRequestMessages.Add(audit);
        await db.SaveChangesAsync(cancellationToken);

        if (realtimeNotifier is not null)
        {
            await realtimeNotifier.NotifyRequestUpdatedAsync(entity.Id, entity.UserId, notifyCustomer: false, cancellationToken);
        }

        var masked = SupportMapper.MaskEmail(targetEmail);
        var payload = new ResendSupportEmailResponse(
            masked,
            Delivered: sendResult.Sent,
            QueuedForRetry: !sendResult.Sent,
            ErrorMessage: sendResult.ErrorMessage);

        var message = sendResult.Sent
            ? $"Email delivered to {masked}."
            : $"SMTP delivery failed for {masked}; queued for automatic retry.";

        return ApiResponse<ResendSupportEmailResponse>.SuccessResponse(payload, message);
    }

    private async Task<ApiResponse<ResendSupportEmailResponse>> HandleSendIssuedTicketAsync(
        SupportRequest entity,
        EscrowTransaction? linkedEscrow,
        Guid? explicitEscrowId,
        Guid staffId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (linkedEscrow is null)
        {
            throw new BusinessRuleViolationException("No order linked to this request.");
        }

        if (explicitEscrowId.HasValue && explicitEscrowId.Value != linkedEscrow.Id)
        {
            throw new ForbiddenAccessException("Target order does not match this support request.");
        }

        if (linkedEscrow.BuyerId != entity.UserId)
        {
            throw new ForbiddenAccessException("Issued ticket email can only be sent for the buyer's order.");
        }

        if (string.IsNullOrWhiteSpace(linkedEscrow.NewTicketCode))
        {
            throw new BusinessRuleViolationException("No issued ticket code is available on this order.");
        }

        var targetEmail = (!string.IsNullOrWhiteSpace(linkedEscrow.RecipientEmail)
                ? linkedEscrow.RecipientEmail
                : linkedEscrow.Buyer?.Email ?? entity.User?.Email ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(targetEmail))
        {
            throw new BusinessRuleViolationException("No valid buyer recipient email found for this order.");
        }

        await using var ticketLock = await db.AcquireResourceLockAsync($"email-issued-ticket:{linkedEscrow.Id:D}", cancellationToken);

        var existingTicketEmails = await db.EmailDeliveryRecords.AsNoTracking()
            .Where(e => e.RelatedEntityId == linkedEscrow.Id && e.Category == "BuyerTicketIssued")
            .ToListAsync(cancellationToken);

        var matchingRecipientRecords = existingTicketEmails
            .Where(e => string.Equals(e.RecipientEmail.Trim(), targetEmail, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.UpdatedAt)
            .ToList();

        if (matchingRecipientRecords.Any(e => e.Status == EmailDeliveryStatus.Pending))
        {
            throw new BusinessRuleViolationException("Ticket email is already being sent. Please wait.");
        }

        if (matchingRecipientRecords.Any(e => e.Status == EmailDeliveryStatus.Sent
            && e.SentAt.HasValue
            && now - e.SentAt.Value < DuplicateSendCooldown))
        {
            throw new BusinessRuleViolationException("Ticket email was just sent. Please wait a few seconds before sending again.");
        }

        var subject = "TicketShield — Ticket Payment Confirmation (Resent)";
        var qrUrl = $"https://api.qrserver.com/v1/create-qr-code/?size=200x200&data={Uri.EscapeDataString(linkedEscrow.NewTicketCode)}";
        var htmlBody = emailTemplates is not null && linkedEscrow.Listing?.Event is not null
            ? emailTemplates.GetBuyerTicketIssuedEmailHtml(
                linkedEscrow.RecipientName ?? linkedEscrow.Buyer?.FullName ?? "Buyer",
                linkedEscrow.Listing.Event.Name,
                linkedEscrow.Listing.Event.EventStartAt.ToString("dd/MM/yyyy HH:mm"),
                linkedEscrow.Listing.Event.Venue,
                linkedEscrow.Listing.Tier?.TierName ?? string.Empty,
                linkedEscrow.Listing.SeatZone ?? string.Empty,
                linkedEscrow.NewTicketCode,
                qrUrl,
                linkedEscrow.PaymentReference ?? string.Empty,
                linkedEscrow.TotalBuyerPaid)
            : $"<p>Your TicketShield ticket pass code: <strong>{linkedEscrow.NewTicketCode}</strong></p>";

        var previous = matchingRecipientRecords.FirstOrDefault(e =>
            e.Status is EmailDeliveryStatus.Failed or EmailDeliveryStatus.Exhausted);
        var recordId = previous?.Id ?? Guid.NewGuid();
        await using var recordLock = await db.AcquireResourceLockAsync($"email-record:{recordId:D}", cancellationToken);
        EmailDeliveryRecord record;
        if (previous is null)
        {
            record = new EmailDeliveryRecord
            {
                Id = recordId, RecipientEmail = targetEmail, Category = "BuyerTicketIssued",
                RelatedEntityId = linkedEscrow.Id, CreatedAt = now
            };
            db.EmailDeliveryRecords.Add(record);
        }
        else
        {
            record = await db.EmailDeliveryRecords.SingleAsync(e => e.Id == recordId, cancellationToken);
            if (record.Status is not (EmailDeliveryStatus.Failed or EmailDeliveryStatus.Exhausted))
            {
                throw new BusinessRuleViolationException("Email delivery status changed. Refresh before sending again.");
            }
        }

        record.Subject = subject;
        record.HtmlBody = htmlBody;
        record.Status = EmailDeliveryStatus.Pending;
        record.NextRetryAt = null;
        record.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        var sendResult = await emailService.TrySendEmailAsync(
            targetEmail, subject, htmlBody, persistFailureToOutbox: false, cancellationToken);

        record.AttemptCount++;
        record.UpdatedAt = _clock.GetUtcNow();
        record.LastError = sendResult.ErrorMessage;
        if (sendResult.Sent)
        {
            record.Status = EmailDeliveryStatus.Sent;
            record.SentAt = record.UpdatedAt;
        }
        else
        {
            record.Status = EmailDeliveryStatus.Failed;
            record.MaxAttempts = Math.Max(record.MaxAttempts, record.AttemptCount + 1);
            record.NextRetryAt = record.UpdatedAt.AddSeconds(30);
        }

        var masked = SupportMapper.MaskEmail(targetEmail);
        var audit = entity.RecordEmailResend(staffId, masked, now, sendResult.Sent, sendResult.ErrorMessage);
        db.SupportRequestMessages.Add(audit);
        await db.SaveChangesAsync(cancellationToken);

        if (realtimeNotifier is not null)
        {
            await realtimeNotifier.NotifyRequestUpdatedAsync(entity.Id, entity.UserId, notifyCustomer: false, cancellationToken);
        }

        var payload = new ResendSupportEmailResponse(
            masked,
            Delivered: sendResult.Sent,
            QueuedForRetry: !sendResult.Sent,
            ErrorMessage: sendResult.ErrorMessage);

        var message = sendResult.Sent
            ? $"Ticket email delivered to {masked}."
            : $"SMTP delivery failed for {masked}; queued for automatic retry.";

        return ApiResponse<ResendSupportEmailResponse>.SuccessResponse(payload, message);
    }
}
