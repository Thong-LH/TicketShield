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
    TimeProvider? clock = null)
    : IRequestHandler<UpdateStaffSupportStatusCommand, ApiResponse<SupportRequestDetailDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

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
        var action = (request.Action ?? string.Empty).Trim();

        SupportRequestMessage audit = action.ToLowerInvariant() switch
        {
            "claim" => entity.Claim(staffId, staffLabel, canReassign: true, now),
            "release" => entity.ReleaseAssignment(staffId, request.Reason ?? "Released by staff", now),
            "requestuserinfo" or "waitforuser" => entity.RequestUserInfo(staffId, request.Reason, now),
            "escalate" => entity.Escalate(staffId, request.Reason ?? string.Empty, now),
            "returnfromescalation" or "return" => isAdmin
                ? entity.ReturnFromEscalation(staffId, request.Reason ?? string.Empty, now)
                : throw new ForbiddenAccessException("Only Admin can return an escalated support request."),
            "resolve" => entity.Resolve(
                staffId,
                isAdmin,
                request.ResolutionCode ?? throw new BusinessRuleViolationException("ResolutionCode is required."),
                request.Reason ?? string.Empty,
                now),
            "close" => entity.Close(staffId, request.Reason ?? "Closed by staff", now),
            _ => throw new BusinessRuleViolationException($"Unsupported staff action '{request.Action}'.")
        };

        db.SupportRequestMessages.Add(audit);
        await db.SaveChangesAsync(cancellationToken);

        entity.Messages.Add(audit);

        if (entity.Status == SupportRequestStatus.Resolved && emailService is not null && !string.IsNullOrWhiteSpace(entity.User?.Email))
        {
            var safeCode = WebUtility.HtmlEncode(entity.Code);
            var safeSummary = WebUtility.HtmlEncode(entity.ResolutionSummary ?? string.Empty);
            var html = $"<p>Your support request <strong>{safeCode}</strong> has been marked as <strong>Resolved</strong>.</p>" +
                       $"<p>Summary: {safeSummary}</p>" +
                       "<p>Please open the Support page in TicketShield if you need further assistance.</p>";
            await emailService.SendEmailAsync(
                entity.User.Email,
                $"TicketShield Support — Request {entity.Code} Resolved",
                html,
                cancellationToken);
        }

        return ApiResponse<SupportRequestDetailDto>.SuccessResponse(
            SupportMapper.ToDetail(entity, includeInternal: true),
            "Support request status updated.");
    }
}
