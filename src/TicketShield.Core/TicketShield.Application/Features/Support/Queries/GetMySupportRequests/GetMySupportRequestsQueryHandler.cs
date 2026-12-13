using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support.Queries.GetMySupportRequests;

public sealed class GetMySupportRequestsQueryHandler(
    ITicketShieldDbContext db,
    ICurrentUserService? currentUser = null)
    : IRequestHandler<GetMySupportRequestsQuery, ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>>
{
    public async Task<ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>> Handle(
        GetMySupportRequestsQuery request,
        CancellationToken cancellationToken)
    {
        var userId = currentUser?.UserId ?? Guid.Empty;
        if (userId == Guid.Empty)
        {
            throw new UnauthorizedException("You must be signed in to view your support requests.");
        }

        var rows = await db.SupportRequests.AsNoTracking()
            .Include(r => r.User)
            .Include(r => r.Messages)
            .Where(r => r.UserId == userId)
            .ToListAsync(cancellationToken);

        var items = rows
            .Select(r => SupportMapper.ToSummary(r, includeInternal: false))
            .OrderByDescending(r => r.UpdatedAt)
            .ToList();

        return ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>.SuccessResponse(
            items,
            "Support requests retrieved successfully.");
    }
}
