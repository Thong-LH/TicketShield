using System.Net;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Staff.Commands.UpdateStaffSupportStatus;

public sealed class UpdateStaffSupportStatusCommandHandler(
    ITicketShieldDbContext db,
    ICurrentUserService? currentUser = null,
    IEmailService? emailService = null,
    TimeProvider? clock = null,
    ISupportRealtimeNotifier? realtimeNotifier = null,
    ISupportAutoClosePolicy? autoClosePolicy = null)
    : IRequestHandler<UpdateStaffSupportStatusCommand, ApiResponse<SupportRequestDetailDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISupportAutoClosePolicy _autoClosePolicy = autoClosePolicy ?? SupportAutoClosePolicy.Default;

    public async Task<ApiResponse<SupportRequestDetailDto>> Handle(
        UpdateStaffSupportStatusCommand request,
        CancellationToken cancellationToken)
    {
        var staffId = currentUser?.UserId ?? Guid.Empty;
        if (staffId == Guid.Empty)
        {
            throw new UnauthorizedException("Staff sign-in required.");
        }

        var isAdmin = string.Equals(currentUser?.Role, "Admin", StringComparison.OrdinalIgnoreCase);
        var isModerator = string.Equals(currentUser?.Role, "Moderator", StringComparison.OrdinalIgnoreCase);
        if (!isAdmin && !isModerator)
        {
            throw new ForbiddenAccessException("Moderator or Admin role is required.");
        }

        var entity = await db.SupportRequests
            .Include(r => r.User)
            .Include(r => r.AssignedStaff)
            .Include(r => r.Messages)
                .ThenInclude(m => m.Sender)
            .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
            ?? throw new NotFoundException("Support request", request.RequestId);

        var now = _clock.GetUtcNow();
        var staffLabel = currentUser?.FullName ?? currentUser?.Email ?? (isAdmin ? "Admin" : "Moderator");
        var normalizedAction = (request.Action ?? string.Empty).Trim().ToLowerInvariant();

        SupportRequestMessage audit;
        SupportRequestMessage? publicReply = null;

        switch (normalizedAction)
        {
            case "claim":
                audit = entity.Claim(staffId, staffLabel, now);
                break;
            case "release":
                audit = entity.ReleaseAssignment(staffId, request.Reason ?? "Released by staff", now);
                break;
            case "escalate":
                audit = entity.Escalate(staffId, request.Reason ?? string.Empty, now);
                break;
            case "returnfromescalation":
                audit = isAdmin
                    ? entity.ReturnFromEscalation(staffId, request.Reason ?? string.Empty, now)
                    : throw new ForbiddenAccessException("Only Admin can return an escalated support request.");
                break;
            case "resolve":
                var resolved = entity.Resolve(
                    staffId,
                    isAdmin,
                    request.ResolutionCode ?? throw new BusinessRuleViolationException("ResolutionCode is required."),
                    request.Reason ?? string.Empty,
                    now);
                audit = resolved.AuditLog;
                publicReply = resolved.PublicReply;
                break;
            default:
                throw new BusinessRuleViolationException($"Unsupported staff action '{request.Action}'.");
        }

        db.SupportRequestMessages.Add(audit);
        if (publicReply is not null)
        {
            db.SupportRequestMessages.Add(publicReply);
        }
        await db.SaveChangesAsync(cancellationToken);

        entity.Messages.Add(audit);
        if (publicReply is not null)
        {
            publicReply.Sender = await db.ShadowUsers
                .FirstOrDefaultAsync(u => u.Id == staffId, cancellationToken);
            entity.Messages.Add(publicReply);
        }

        var notifyCustomer = normalizedAction == "resolve";
        if (realtimeNotifier is not null)
        {
            await realtimeNotifier.NotifyRequestUpdatedAsync(entity.Id, entity.UserId, notifyCustomer, cancellationToken);
        }

        if (entity.Status == SupportRequestStatus.Resolved && emailService is not null && !string.IsNullOrWhiteSpace(entity.User?.Email))
        {
            var safeCode = WebUtility.HtmlEncode(entity.Code);
            var safeSummary = WebUtility.HtmlEncode(entity.ResolutionSummary ?? string.Empty);
            var windowLabel = WebUtility.HtmlEncode(_autoClosePolicy.FormatWindowLabel());
            var html = $"<p>Your support request <strong>{safeCode}</strong> has been marked as <strong>Resolved</strong>.</p>" +
                       $"<p>Summary: {safeSummary}</p>" +
                       $"<p>Please open the Support page in TicketShield to confirm or reopen if you still need help. If no action is taken, this request will close automatically after {windowLabel}.</p>";
            await SendSupportNotificationEmailAsync(
                emailService,
                entity.User.Email,
                $"TicketShield Support — Request {entity.Code} Resolved",
                html,
                "SupportResolved",
                entity.Id,
                cancellationToken);
        }

        return ApiResponse<SupportRequestDetailDto>.SuccessResponse(
            SupportMapper.ToDetail(entity, includeInternal: true, now: now, autoClosePolicy: _autoClosePolicy),
            "Support request status updated.");
    }

    private static Task SendSupportNotificationEmailAsync(
        IEmailService emailService,
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid relatedEntityId,
        CancellationToken cancellationToken)
    {
        if (emailService is ITrackedEmailService tracked)
        {
            return tracked.SendTrackedEmailAsync(toEmail, subject, htmlBody, category, relatedEntityId, cancellationToken);
        }

        return emailService.SendEmailAsync(toEmail, subject, htmlBody, cancellationToken);
    }
}
