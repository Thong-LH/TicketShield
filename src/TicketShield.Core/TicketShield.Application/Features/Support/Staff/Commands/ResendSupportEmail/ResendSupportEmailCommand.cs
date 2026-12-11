using MediatR;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;

public sealed record ResendSupportEmailCommand(Guid RequestId, Guid? EmailRecordId = null)
    : IRequest<ApiResponse<ResendSupportEmailResponse>>;
