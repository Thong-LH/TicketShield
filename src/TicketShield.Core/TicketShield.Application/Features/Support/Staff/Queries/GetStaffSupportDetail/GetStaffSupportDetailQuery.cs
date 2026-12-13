using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;

namespace TicketShield.Application.Features.Support.Staff.Queries.GetStaffSupportDetail;

public sealed record GetStaffSupportDetailQuery(Guid RequestId, DateTimeOffset? After = null, Guid? AfterId = null)
    : IRequest<ApiResponse<StaffSupportDetailDto>>;
