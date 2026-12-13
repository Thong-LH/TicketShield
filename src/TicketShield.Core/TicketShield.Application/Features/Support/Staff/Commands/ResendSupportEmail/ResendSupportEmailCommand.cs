using MediatR;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;

public static class SupportEmailActionModes
{
    public const string ResendRecord = "ResendRecord";
    public const string SendIssuedTicket = "SendIssuedTicket";
}

public sealed record ResendSupportEmailCommand(
    Guid RequestId,
    string Mode = SupportEmailActionModes.ResendRecord,
    Guid? EmailRecordId = null,
    Guid? EscrowId = null)
    : IRequest<ApiResponse<ResendSupportEmailResponse>>;
