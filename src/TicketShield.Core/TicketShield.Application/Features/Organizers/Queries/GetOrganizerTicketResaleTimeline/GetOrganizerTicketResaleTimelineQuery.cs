using MediatR;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.Organizers.Queries.GetOrganizerTicketResaleTimeline;

public sealed record GetOrganizerTicketResaleTimelineQuery(string TicketCode)
    : IRequest<ApiResponse<OrganizerTicketResaleTimelineDto>>;
