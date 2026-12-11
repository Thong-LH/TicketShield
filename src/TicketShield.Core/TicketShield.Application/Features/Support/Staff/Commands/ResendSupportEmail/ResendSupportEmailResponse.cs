namespace TicketShield.Application.Features.Support.Staff.Commands.ResendSupportEmail;

public sealed record ResendSupportEmailResponse(
    string TargetEmail,
    bool Delivered,
    bool QueuedForRetry,
    string? ErrorMessage);
