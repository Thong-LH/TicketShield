using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Staff.Commands.ForceReleaseSupportVerification;

public sealed class ForceReleaseSupportVerificationCommandHandler(
    ITicketShieldDbContext db,
    ITicketVerificationService verificationService,
    ICurrentUserService? currentUser = null,
    TimeProvider? clock = null)
    : IRequestHandler<ForceReleaseSupportVerificationCommand, ApiResponse<string>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<string>> Handle(
        ForceReleaseSupportVerificationCommand request,
        CancellationToken cancellationToken)
    {
        var staffId = currentUser?.UserId ?? Guid.Empty;
        if (staffId == Guid.Empty) throw new UnauthorizedException("Staff sign-in required.");

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new BusinessRuleViolationException("A reason is required to force-unlock a ticket verification.");
        }

        var entity = await db.SupportRequests
            .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
            ?? throw new NotFoundException("Support request", request.RequestId);

        if (entity.Status is SupportRequestStatus.Resolved or SupportRequestStatus.Closed)
        {
            throw new BusinessRuleViolationException("Cannot unlock ticket on a resolved or closed support request.");
        }

        // Guard against double-sale: refuse if any active listing or escrow exists for this request
        if (entity.RelatedEscrowId.HasValue)
        {
            var activeEscrow = await db.EscrowTransactions.AsNoTracking()
                .FirstOrDefaultAsync(e => e.Id == entity.RelatedEscrowId.Value, cancellationToken);
            if (activeEscrow is not null && activeEscrow.Status is EscrowStatus.Pending or EscrowStatus.Locked or EscrowStatus.TransferNeedsReview or EscrowStatus.Releasing)
            {
                throw new BusinessRuleViolationException($"Cannot force-unlock while linked escrow is active ({activeEscrow.Status}).");
            }
        }

        if (entity.RelatedListingId.HasValue)
        {
            var listing = await db.ResaleListings.AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == entity.RelatedListingId.Value, cancellationToken);
            if (listing is not null && listing.ListingStatus is ListingStatus.Transacting or ListingStatus.Sold)
            {
                throw new BusinessRuleViolationException($"Cannot force-unlock while listing is in {listing.ListingStatus} status.");
            }
        }

        var targetVerificationId = !string.IsNullOrWhiteSpace(request.VerificationId)
            ? request.VerificationId.Trim()
            : entity.RelatedVerificationId;

        if (string.IsNullOrWhiteSpace(targetVerificationId))
        {
            var sessions = await verificationService.GetActiveSessions(entity.UserId.ToString("D"), cancellationToken);
            if (sessions.Count > 1)
            {
                throw new BusinessRuleViolationException(
                    "Multiple active verification sessions found for this user. Please select the exact ticket to unlock.");
            }
            targetVerificationId = sessions.FirstOrDefault()?.VerificationId;
        }

        if (string.IsNullOrWhiteSpace(targetVerificationId))
        {
            throw new BusinessRuleViolationException("No active verification session found to unlock.");
        }

        await verificationService.ForceCloseByStaffAsync(targetVerificationId, staffId.ToString("D"), cancellationToken);

        var now = _clock.GetUtcNow();
        entity.RelatedVerificationId = targetVerificationId;
        entity.UpdatedAt = now;
        entity.Version++;

        db.SupportRequestMessages.Add(new SupportRequestMessage
        {
            Id = Guid.NewGuid(),
            SupportRequestId = entity.Id,
            SenderId = staffId,
            SenderRole = "System",
            Content = $"Force-unlocked verification session {targetVerificationId}. Reason: {request.Reason.Trim()}",
            IsInternal = false,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);

        return ApiResponse<string>.SuccessResponse(targetVerificationId, "Verification session unlocked.");
    }
}
