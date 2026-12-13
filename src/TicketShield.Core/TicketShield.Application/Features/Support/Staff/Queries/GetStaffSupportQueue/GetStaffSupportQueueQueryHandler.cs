using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportQueue;

public sealed class GetStaffSupportQueueQueryHandler(ITicketShieldDbContext db)
    : IRequestHandler<GetStaffSupportQueueQuery, ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>>
{
    public async Task<ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>> Handle(
        GetStaffSupportQueueQuery request,
        CancellationToken cancellationToken)
    {
        var query = db.SupportRequests.AsNoTracking()
            .Include(r => r.User)
            .Include(r => r.AssignedStaff)
            .AsQueryable();

        if (request.Status.HasValue)
        {
            query = query.Where(r => r.Status == request.Status.Value);
        }

        if (request.Category.HasValue)
        {
            query = query.Where(r => r.Category == request.Category.Value);
        }

        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var term = request.Search.Trim().ToLowerInvariant();
            query = query.Where(r =>
                r.Code.ToLower().Contains(term)
                || r.Subject.ToLower().Contains(term)
                || (r.PaymentReference != null && r.PaymentReference.ToLower().Contains(term))
                || (r.User != null && (r.User.Email.ToLower().Contains(term) || r.User.FullName.ToLower().Contains(term))));
        }

        var rows = await query.ToListAsync(cancellationToken);

        // Prioritize escalated and money-related tickets at the top of the queue
        var ordered = rows
            .OrderByDescending(r => r.Status == SupportRequestStatus.EscalatedToAdmin)
            .ThenByDescending(r => r.Category is SupportRequestCategory.PaymentNotReflected or SupportRequestCategory.SellerPayoutInquiry or SupportRequestCategory.BuyerRefundInquiry)
            .ThenByDescending(r => r.UpdatedAt)
            .Select(r => SupportMapper.ToSummary(r, includeInternal: true))
            .ToList();

        return ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>.SuccessResponse(
            ordered,
            "Support queue retrieved successfully.");
    }
}
