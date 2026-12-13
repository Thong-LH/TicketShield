using System.Net;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Commands.ReplySupportRequest;

public sealed class ReplySupportRequestCommandHandler(
    ITicketShieldDbContext db,
    ICurrentUserService? currentUser = null,
    IEmailService? emailService = null,
    TimeProvider? clock = null,
    ISupportRealtimeNotifier? realtimeNotifier = null,
    IServiceScopeFactory? scopeFactory = null)
    : IRequestHandler<ReplySupportRequestCommand, ApiResponse<SupportRequestMessageDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<SupportRequestMessageDto>> Handle(
        ReplySupportRequestCommand request,
        CancellationToken cancellationToken)
    {
        var actorId = currentUser?.UserId ?? Guid.Empty;
        if (actorId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to reply.");
        }

        if (string.IsNullOrWhiteSpace(request.Content) || request.Content.Trim().Length > 4000)
        {
            throw new BusinessRuleViolationException("Message content is required and must be at most 4000 characters.");
        }

        SupportRequest entity;
        SupportRequestMessage msg;
        var isInternal = request.AsStaff && request.IsInternal;
        await using (await SupportRequestMutation.AcquireAsync(db, request.RequestId, cancellationToken))
        {
            entity = await db.SupportRequests
                .Include(r => r.User)
                .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
                ?? throw new NotFoundException("Support request", request.RequestId);

            var isStaffRole = SupportStaffAccess.IsStaff(currentUser?.Role);

            if (request.AsStaff)
            {
                if (!isStaffRole)
                {
                    throw new ForbiddenAccessException("Staff role is required.");
                }
            }
            else if (entity.UserId != actorId)
            {
                throw new ForbiddenAccessException("You do not have permission to reply to this support request.");
            }

            var now = _clock.GetUtcNow();
            var senderRole = request.AsStaff
                ? (string.Equals(currentUser?.Role, "Admin", StringComparison.OrdinalIgnoreCase) ? "Admin" : "Moderator")
                : "Customer";

            if (!isInternal)
            {
                if (request.AsStaff)
                    SupportStaffAccess.EnsurePublicActionAllowed(entity, actorId, currentUser?.Role);
                entity.OnPublicReply(now);
            }

            msg = new SupportRequestMessage
            {
                Id = Guid.NewGuid(),
                SupportRequestId = entity.Id,
                SenderId = actorId,
                SenderRole = senderRole,
                Content = request.Content.Trim(),
                AttachmentUrl = string.IsNullOrWhiteSpace(request.AttachmentUrl) ? null : request.AttachmentUrl.Trim(),
                IsInternal = isInternal,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.SupportRequestMessages.Add(msg);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (realtimeNotifier is not null)
        {
            await realtimeNotifier.NotifyMessageAddedAsync(entity.Id, entity.UserId, isInternal, cancellationToken);
        }

        // Send safe summary email notification (no financial/bank details) when staff sends a public reply
        if (request.AsStaff && !isInternal && emailService is not null && !string.IsNullOrWhiteSpace(entity.User?.Email))
        {
            var safeCode = WebUtility.HtmlEncode(entity.Code);
            var safeSubject = WebUtility.HtmlEncode(entity.Subject);
            var html = $"<p>Your support request <strong>{safeCode}</strong> ({safeSubject}) has a new reply from TicketShield Support.</p>" +
                       "<p>Please sign in and open the Support page to view the full message and reply (do not reply directly to this email).</p>";
            await SupportOrderLookup.SendTrackedOrFallbackAsync(
                emailService,
                entity.User.Email,
                $"TicketShield Support — Update on {entity.Code}",
                html,
                "SupportReply",
                entity.Id,
                cancellationToken,
                scopeFactory);
        }

        var senderName = currentUser?.FullName ?? msg.SenderRole;
        return ApiResponse<SupportRequestMessageDto>.SuccessResponse(
            new SupportRequestMessageDto(msg.Id, msg.SenderId, senderName, msg.SenderRole, msg.Content, msg.AttachmentUrl, msg.IsInternal, msg.CreatedAt),
            "Message sent.");
    }
}
