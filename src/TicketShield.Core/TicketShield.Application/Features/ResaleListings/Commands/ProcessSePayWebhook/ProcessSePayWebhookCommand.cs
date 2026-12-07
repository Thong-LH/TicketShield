using MediatR;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.ResaleListings.Commands.ProcessSePayWebhook;

public class ProcessSePayWebhookCommand : IRequest<ApiResponse<ProcessSePayWebhookResponse>>
{
    public SePayWebhookRequest Payload { get; }

    public ProcessSePayWebhookCommand(SePayWebhookRequest payload)
    {
        Payload = payload ?? throw new ArgumentNullException(nameof(payload));
    }

    /// <summary>
    /// BR-E07: replay of a ledger row already recorded (the SePay check is retried, or an admin matched it).
    /// The row is processed again instead of being answered as a duplicate.
    /// </summary>
    public Guid? IncomingTransferId { get; init; }

    /// <summary>The payment code an admin matched an unmatched transfer to; used instead of the transfer content.</summary>
    public string? ManualPaymentReference { get; init; }

    /// <summary>Who matched it by hand (admin id), recorded on the ledger row.</summary>
    public Guid? MatchedBy { get; init; }

    /// <summary>The development "simulate payment" button: no real transfer, so SePay is not asked.</summary>
    public bool IsSimulated { get; init; }
}
