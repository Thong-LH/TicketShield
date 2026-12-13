using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Staff.Commands.ForceReleaseSupportVerification;

public sealed class ForceReleaseSupportVerificationCommandHandler(
    ITicketShieldDbContext db,
    ITicketVerificationService verificationService,
    ICurrentUserService? currentUser = null,
    TimeProvider? clock = null,
    ISupportRealtimeNotifier? realtimeNotifier = null)
    : IRequestHandler<ForceReleaseSupportVerificationCommand, ApiResponse<string>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<string>> Handle(
        ForceReleaseSupportVerificationCommand request,
        CancellationToken cancellationToken)
    {
        var staffId = currentUser?.UserId ?? Guid.Empty;
        if (staffId == Guid.Empty) throw new UnauthorizedException("Staff sign-in required.");

        if (!SupportStaffAccess.IsStaff(currentUser?.Role))
        {
            throw new ForbiddenAccessException("Moderator or Admin role is required.");
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new BusinessRuleViolationException("A reason is required to force-unlock a ticket verification.");
        }

        SupportRequest entity;
        string verificationId;
        await using (await SupportRequestMutation.AcquireAsync(db, request.RequestId, cancellationToken))
        {
            entity = await db.SupportRequests
                .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
                ?? throw new NotFoundException("Support request", request.RequestId);

            SupportStaffAccess.EnsurePublicActionAllowed(entity, staffId, currentUser?.Role);

            // Always verify ownership and active status directly against the customer's sessions,
            // even when the client explicitly supplies a verificationId.
            var activeSessions = await verificationService.GetActiveSessions(entity.UserId.ToString("D"), cancellationToken);

            var requestedId = !string.IsNullOrWhiteSpace(request.VerificationId)
                ? request.VerificationId.Trim()
                : entity.RelatedVerificationId?.Trim();

            Application.Resale.ActiveVerificationSessionDto? targetSession;
            if (!string.IsNullOrWhiteSpace(requestedId))
            {
                targetSession = activeSessions.FirstOrDefault(
                    s => string.Equals(s.VerificationId, requestedId, StringComparison.OrdinalIgnoreCase));
                if (targetSession is null)
                {
                    throw new BusinessRuleViolationException(
                        "The selected verification session is not an active session owned by this customer.");
                }
            }
            else if (activeSessions.Count > 1)
            {
                throw new BusinessRuleViolationException(
                    "Multiple active verification sessions found for this user. Please select the exact ticket to unlock.");
            }
            else
            {
                targetSession = activeSessions.FirstOrDefault();
                if (targetSession is null)
                {
                    throw new BusinessRuleViolationException("No active verification session found to unlock.");
                }
            }

            if (!SupportVerificationGuard.IsUnlockableState(targetSession.State))
            {
                throw new BusinessRuleViolationException(
                    $"Verification session for ticket {targetSession.TicketCode} is already in {targetSession.State} state.");
            }

            // Guard against double-sale for THIS specific ticket (listing & escrow checks right before unlock).
            var blockingReason = await SupportVerificationGuard.GetBlockingReasonForTicketAsync(
                db, entity, targetSession.TicketCode, cancellationToken);
            if (blockingReason is not null)
            {
                throw new BusinessRuleViolationException(blockingReason);
            }

            await verificationService.ForceCloseByStaffAsync(
                targetSession.VerificationId,
                staffId.ToString("D"),
                cancellationToken);

            var now = _clock.GetUtcNow();
            entity.RelatedVerificationId = targetSession.VerificationId;
            entity.UpdatedAt = now;
            entity.Version++;

            db.SupportRequestMessages.Add(new SupportRequestMessage
            {
                Id = Guid.NewGuid(),
                SupportRequestId = entity.Id,
                SenderId = staffId,
                SenderRole = "System",
                Content = $"Force-unlocked verification session {targetSession.VerificationId} ({targetSession.TicketCode}). Reason: {request.Reason.Trim()}",
                IsInternal = true,
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync(CancellationToken.None);
            verificationId = targetSession.VerificationId;
        }

        if (realtimeNotifier is not null)
        {
            await realtimeNotifier.NotifyRequestUpdatedAsync(entity.Id, entity.UserId, notifyCustomer: true, cancellationToken);
        }

        return ApiResponse<string>.SuccessResponse(verificationId, "Verification session unlocked.");
    }
}
