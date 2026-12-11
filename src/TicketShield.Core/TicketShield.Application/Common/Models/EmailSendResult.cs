namespace TicketShield.Application.Common.Models;

public sealed record EmailSendResult(bool Sent, string? ErrorMessage = null);
