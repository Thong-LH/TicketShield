namespace TicketShield.Domain.Exceptions;

public sealed class SupportRequestBusyException()
    : DomainException("This request is being updated. Try again in a moment.")
{
}
