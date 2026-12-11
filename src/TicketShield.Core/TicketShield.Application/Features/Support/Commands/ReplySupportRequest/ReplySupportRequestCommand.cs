using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;

namespace TicketShield.Application.Features.Support.Commands.ReplySupportRequest;

public sealed class ReplySupportRequestCommand : IRequest<ApiResponse<SupportRequestMessageDto>>
{
    public Guid RequestId { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? AttachmentUrl { get; set; }
    public bool IsInternal { get; set; }
    public bool AsStaff { get; set; }
    public bool ConfirmDisputeConvert { get; set; }
}
