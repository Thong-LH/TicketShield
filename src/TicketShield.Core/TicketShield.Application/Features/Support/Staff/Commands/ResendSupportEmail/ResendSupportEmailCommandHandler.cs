using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;

public sealed class ResendSupportEmailCommandHandler(
    ITicketShieldDbContext db,
    IEmailService emailService,
    IEmailTemplateService? emailTemplates = null,
    ICurrentUserService? currentUser = null,
    TimeProvider? clock = null)
    : IRequestHandler<ResendSupportEmailCommand, ApiResponse<string>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<string>> Handle(ResendSupportEmailCommand request, CancellationToken cancellationToken)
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

        var audit = entity.RecordEmailResend(staffId, targetEmail, now);
        db.SupportRequestMessages.Add(audit);

        await emailService.SendEmailAsync(targetEmail, subject, htmlBody, cancellationToken);

        if (emailRecord is not null)
        {
            emailRecord.Status = EmailDeliveryStatus.Sent;
            emailRecord.SentAt = now;
            emailRecord.NextRetryAt = null;
            emailRecord.LastError = null;
            emailRecord.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        return ApiResponse<string>.SuccessResponse(targetEmail, $"Email resent to {targetEmail}.");
    }
}
