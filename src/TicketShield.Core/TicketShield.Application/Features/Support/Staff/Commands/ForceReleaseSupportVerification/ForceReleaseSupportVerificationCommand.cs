using MediatR;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.Support.Staff.Commands.ForceReleaseSupportVerification;

public sealed record ForceReleaseSupportVerificationCommand(Guid RequestId, string? VerificationId, string Reason)
    : IRequest<ApiResponse<string>>;
