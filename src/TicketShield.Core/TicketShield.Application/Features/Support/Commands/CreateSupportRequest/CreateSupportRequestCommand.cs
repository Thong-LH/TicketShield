using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support.Commands.CreateSupportRequest;

public sealed class CreateSupportRequestCommand : IRequest<ApiResponse<SupportRequestDetailDto>>
{
    public SupportRequestCategory Category { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public Guid? RelatedEscrowId { get; set; }
    public Guid? RelatedListingId { get; set; }
    public string? RelatedVerificationId { get; set; }
    public string? PaymentReference { get; set; }
    public string? AttachmentUrl { get; set; }
}
