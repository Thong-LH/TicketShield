namespace TicketShield.Domain.Enums;

public enum SupportRequestStatus
{
    Open = 0,
    InProgress = 1,
    EscalatedToAdmin = 3,
    Resolved = 4,
    Closed = 5
}
