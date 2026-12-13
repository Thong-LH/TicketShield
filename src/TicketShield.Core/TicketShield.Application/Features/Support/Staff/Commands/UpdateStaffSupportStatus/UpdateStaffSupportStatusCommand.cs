using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support.Staff.Commands.UpdateStaffSupportStatus;

public sealed class UpdateStaffSupportStatusCommand : IRequest<ApiResponse<SupportRequestDetailDto>>
{
    public Guid RequestId { get; set; }
    public string Action { get; set; } = string.Empty; // Claim, Release, Escalate, ReturnFromEscalation, Resolve
    public string? Reason { get; set; }
    public SupportResolutionCode? ResolutionCode { get; set; }
}
