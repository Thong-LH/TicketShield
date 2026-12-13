using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;

namespace TicketShield.Application.Features.Support.Queries.GetSupportRequestDetail;

public sealed record GetSupportRequestDetailQuery(Guid RequestId, DateTimeOffset? After = null, Guid? AfterId = null)
    : IRequest<ApiResponse<SupportRequestDetailDto>>;
