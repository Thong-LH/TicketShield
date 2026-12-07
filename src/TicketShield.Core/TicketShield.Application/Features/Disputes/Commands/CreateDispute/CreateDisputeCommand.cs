using MediatR;
using TicketShield.Application.Common.Models;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Disputes.Commands.CreateDispute;

public class CreateDisputeCommand : IRequest<ApiResponse<CreateDisputeResponse>>
{
    public Guid EscrowId { get; set; }
    public string Reason { get; set; } = string.Empty;
    public DisputeReasonCode ReasonCode { get; set; } = DisputeReasonCode.TicketInvalid;
    public string? TicketCode { get; set; }
    public Guid? ListingId { get; set; }

    /// <summary>Các vé bị lỗi trong combo. Bỏ trống là khiếu nại cả đơn.</summary>
    public List<string>? TicketCodes { get; set; }
}

