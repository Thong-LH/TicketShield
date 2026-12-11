namespace TicketShield.Application.Features.Organizers.Queries.GetOrganizerTicketResaleTimeline;

public sealed record OrganizerTicketResaleTimelineDto(
    string TicketCode,
    IReadOnlyList<OrganizerTicketResaleEntryDto> Transactions);

public sealed record OrganizerTicketResaleEntryDto(
    Guid EscrowId,
    Guid ListingId,
    string EventName,
    DateTimeOffset EventStartAt,
    string OriginalTicketCode,
    string? NewTicketCode,
    string SellerName,
    string SellerEmail,
    string BuyerName,
    string BuyerEmail,
    string? RecipientPhone,
    decimal ResalePrice,
    decimal TotalBuyerPaid,
    decimal NetSellerPayout,
    string EscrowStatus,
    string? PayoutStatus,
    string? PaymentReference,
    DateTimeOffset? BuyerPaidAt,
    DateTimeOffset? TransferredAt,
    DateTimeOffset? PayoutCompletedAt,
    DateTimeOffset CreatedAt);
