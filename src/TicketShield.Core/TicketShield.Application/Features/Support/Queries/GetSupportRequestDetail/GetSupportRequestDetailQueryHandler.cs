using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Queries.GetSupportRequestDetail;

public sealed class GetSupportRequestDetailQueryHandler(
    ITicketShieldDbContext db,
    ICurrentUserService? currentUser = null,
    TimeProvider? clock = null,
    ISupportAutoClosePolicy? autoClosePolicy = null)
    : IRequestHandler<GetSupportRequestDetailQuery, ApiResponse<SupportRequestDetailDto>>
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ISupportAutoClosePolicy _autoClosePolicy = autoClosePolicy ?? SupportAutoClosePolicy.Default;

    public async Task<ApiResponse<SupportRequestDetailDto>> Handle(
        GetSupportRequestDetailQuery request,
        CancellationToken cancellationToken)
    {
        var userId = currentUser?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to view this support request.");
        }

        var entity = await db.SupportRequests.AsNoTracking()
            .Include(r => r.User)
            .Include(r => r.AssignedStaff)
            .Include(r => r.Messages)
                .ThenInclude(m => m.Sender)
            .FirstOrDefaultAsync(r => r.Id == request.RequestId, cancellationToken)
            ?? throw new NotFoundException("Support request", request.RequestId);

        if (entity.UserId != userId)
        {
            throw new ForbiddenAccessException("You do not have permission to view this support request.");
        }

        var disputeEligibility = await SupportOrderLookup.EvaluateDisputeConversionAsync(
            db, entity, preloadedEscrow: null, preloadedDispute: null, cancellationToken);

        entity.RelatedEscrowId ??= disputeEligibility.Escrow?.Id;

        return ApiResponse<SupportRequestDetailDto>.SuccessResponse(
            SupportMapper.ToDetail(
                entity,
                includeInternal: false,
                after: request.After,
                afterId: request.AfterId,
                now: _clock.GetUtcNow(),
                autoClosePolicy: _autoClosePolicy,
                canApproveDisputeConversion: disputeEligibility.CanBuyerApprove,
                relatedDisputeCode: disputeEligibility.ExistingDispute?.DisputeCode),
            "Support request detail retrieved successfully.");
    }
}
