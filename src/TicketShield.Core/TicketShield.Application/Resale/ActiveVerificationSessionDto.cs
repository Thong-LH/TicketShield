namespace TicketShield.Application.Resale;

public sealed record ActiveVerificationSessionDto(
    string VerificationId,
    string TicketCode,
    string State,
    string? OrganizerId,
    long? OriginalPrice,
    long? PriceCeiling,
    decimal? MarkupPercent,
    string? EventName,
    string? EventVenue,
    DateTimeOffset? EventStartAt,
    string? TierName,
    string? SeatZone,
    string? OrganizerName,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset UpdatedAt);
