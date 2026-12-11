namespace TicketShield.Domain.Enums;

public enum SupportRequestStatus
{
    Open,
    InProgress,
    WaitingForUser,
    EscalatedToAdmin,
    Resolved,
    Closed
}
