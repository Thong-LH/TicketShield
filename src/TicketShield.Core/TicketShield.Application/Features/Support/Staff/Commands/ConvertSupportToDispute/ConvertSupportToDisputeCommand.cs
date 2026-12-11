using MediatR;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.Support.Staff.Commands.ConvertSupportToDispute;

public sealed record ConvertSupportToDisputeCommand(Guid RequestId, string Reason)
    : IRequest<ApiResponse<ConvertSupportToDisputeResponse>>;

public sealed record ConvertSupportToDisputeResponse(Guid DisputeId, string DisputeCode);
