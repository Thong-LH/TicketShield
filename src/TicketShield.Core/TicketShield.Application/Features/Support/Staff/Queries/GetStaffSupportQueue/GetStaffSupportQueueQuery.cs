using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportQueue;

public sealed class GetStaffSupportQueueQuery : IRequest<ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>>
{
    public SupportRequestStatus? Status { get; set; }
    public SupportRequestCategory? Category { get; set; }
    public string? Search { get; set; }
}
