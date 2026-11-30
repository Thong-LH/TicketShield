using Moq;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Contracts.Organizer.V1;

namespace TicketShield.UnitTests.Features.Disputes;

internal static class DisputeOrganizerGatewayStub
{
    public static IOrganizerGateway Create(InvalidateOutcome outcome = InvalidateOutcome.Revoked)
    {
        var gateway = new Mock<IOrganizerGateway>(MockBehavior.Strict);
        gateway.Setup(x => x.InvalidateTicket(It.IsAny<InvalidateTicketRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((InvalidateTicketRequest request, CancellationToken _) => new InvalidateTicketResponse
            {
                Outcome = outcome,
                Ticket = request.Ticket.Clone()
            });
        return gateway.Object;
    }
}
