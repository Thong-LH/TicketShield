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
    TimeProvider? clock = null)
    : IRequestHandler<CustomerSupportActionCommand, ApiResponse<SupportRequestDetailDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<ApiResponse<SupportRequestDetailDto>> Handle(
        CustomerSupportActionCommand request,
        CancellationToken cancellationToken)
    {
        var userId = currentUser?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in.");
        }

        var entity = await db.SupportRequests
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

        var now = _clock.GetUtcNow();
        var action = (request.Action ?? string.Empty).Trim();
        SupportRequestMessage? audit;

        if (action.Equals("Cancel", StringComparison.OrdinalIgnoreCase))
        {
            audit = entity.Close(userId, string.IsNullOrWhiteSpace(request.Reason) ? "Cancelled by customer" : request.Reason!, now);
        }
        else if (action.Equals("ConfirmClosed", StringComparison.OrdinalIgnoreCase))
        {
            audit = entity.Close(userId, "Confirmed resolved by customer", now);
        }
        else if (action.Equals("Reopen", StringComparison.OrdinalIgnoreCase))
        {
            audit = entity.Reopen(userId, request.Reason ?? "Customer requested reopen", now);
        }
        else if (action.Equals("ConfirmDisputeConvert", StringComparison.OrdinalIgnoreCase))
        {
            entity.BuyerConfirmedDisputeConvert = true;
            entity.UpdatedAt = now;
            entity.Version++;
            audit = new SupportRequestMessage
            {
                Id = Guid.NewGuid(),
                SupportRequestId = entity.Id,
                SenderId = userId,
                SenderRole = "System",
                Content = "Customer confirmed request to convert this order into a formal Dispute.",
                IsInternal = false,
                CreatedAt = now,
                UpdatedAt = now
            };
        }
        else
        {
            throw new BusinessRuleViolationException($"Unsupported action '{request.Action}'.");
        }

        db.SupportRequestMessages.Add(audit);
        await db.SaveChangesAsync(cancellationToken);

        entity.Messages.Add(audit);
        return ApiResponse<SupportRequestDetailDto>.SuccessResponse(
            SupportMapper.ToDetail(entity, includeInternal: false),
            "Support request updated.");
    }
}
