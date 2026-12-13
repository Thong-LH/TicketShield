using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Commands.CustomerSupportAction;

public sealed class CustomerSupportActionCommandHandler(
    ITicketShieldDbContext db,
    ICurrentUserService? currentUser = null,
    TimeProvider? clock = null,
    ISupportRealtimeNotifier? realtimeNotifier = null,
    ISupportAutoClosePolicy? autoClosePolicy = null)
    : IRequestHandler<CustomerSupportActionCommand, ApiResponse<SupportRequestDetailDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISupportAutoClosePolicy _autoClosePolicy = autoClosePolicy ?? SupportAutoClosePolicy.Default;

    public async Task<ApiResponse<SupportRequestDetailDto>> Handle(
        CustomerSupportActionCommand request,
        CancellationToken cancellationToken)
    {
        var userId = currentUser?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in.");
        }

        SupportRequest entity;
        DateTimeOffset now;
        await using (await SupportRequestMutation.AcquireAsync(db, request.RequestId, cancellationToken))
        {
            entity = await db.SupportRequests
                .Include(r => r.User)
                .Include(r => r.AssignedStaff)
                .Include(r => r.Messages)
                    .ThenInclude(m => m.Sender)
                .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
                ?? throw new NotFoundException("Support request", request.RequestId);

            if (entity.UserId != userId)
            {
                throw new ForbiddenAccessException("You do not have permission to modify this support request.");
            }

            now = _clock.GetUtcNow();
            var action = (request.Action ?? string.Empty).Trim();
            SupportRequestMessage? audit;

            if (action.Equals("Cancel", StringComparison.OrdinalIgnoreCase))
            {
                audit = entity.CancelByCustomer(userId, request.Reason, now);
            }
            else if (action.Equals("ConfirmClosed", StringComparison.OrdinalIgnoreCase))
            {
                audit = entity.ConfirmResolved(userId, now);
            }
            else if (action.Equals("Reopen", StringComparison.OrdinalIgnoreCase))
            {
                audit = entity.Reopen(userId, request.Reason ?? "Customer requested reopen", now);
            }
            else
            {
                throw new BusinessRuleViolationException($"Unsupported action '{request.Action}'.");
            }

            db.SupportRequestMessages.Add(audit);
            await db.SaveChangesAsync(cancellationToken);
        }

        if (realtimeNotifier is not null)
        {
            await realtimeNotifier.NotifyRequestUpdatedAsync(entity.Id, entity.UserId, notifyCustomer: true, cancellationToken);
        }

        var related = await SupportOrderLookup.FindRelatedDisputeAsync(
            db, entity, preloadedEscrow: null, preloadedDispute: null, cancellationToken);
        return ApiResponse<SupportRequestDetailDto>.SuccessResponse(
            SupportMapper.ToDetail(
                entity,
                includeInternal: false,
                now: now,
                autoClosePolicy: _autoClosePolicy,
                relatedDisputeCode: related.ExistingDispute?.DisputeCode),
            "Support request updated.");
    }
}
