using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support.Models;

public sealed record SupportRequestSummaryDto(
    Guid Id,
    string Code,
    SupportRequestCategory Category,
    SupportRequestStatus Status,
    string Subject,
    string? PaymentReference,
    Guid? RelatedEscrowId,
    Guid? RelatedListingId,
    string? RelatedVerificationId,
    Guid? RelatedDisputeId,
    Guid UserId,
    string CustomerName,
    string CustomerEmail,
    Guid? AssignedStaffId,
    string? AssignedStaffName,
    bool EscalatedToAdmin,
    SupportResolutionCode? ResolutionCode,
    int EmailResendCount,
    int ReopenCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastPublicStaffActivityAt = null);
