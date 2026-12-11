namespace TicketShield.Application.Features.Support.Models;

public sealed record SupportRequestMessageDto(
    Guid Id,
    Guid? SenderId,
    string SenderName,
    string SenderRole,
    string Content,
    string? AttachmentUrl,
    bool IsInternal,
    DateTimeOffset CreatedAt);
