using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;

namespace TicketShield.Application.Features.Support.Commands.CustomerSupportAction;

public sealed class CustomerSupportActionCommand : IRequest<ApiResponse<SupportRequestDetailDto>>
{
    public Guid RequestId { get; set; }
    public string Action { get; set; } = string.Empty; // Cancel, ConfirmClosed, Reopen, ConfirmDisputeConvert
    public string? Reason { get; set; }
}
