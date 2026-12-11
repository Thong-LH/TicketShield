using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;

namespace TicketShield.Application.Features.Support.Queries.GetMySupportRequests;

public sealed record GetMySupportRequestsQuery : IRequest<ApiResponse<IReadOnlyList<SupportRequestSummaryDto>>>;
