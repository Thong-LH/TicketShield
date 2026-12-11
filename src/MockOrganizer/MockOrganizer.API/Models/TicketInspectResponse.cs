namespace MockOrganizer.API.Models;

public sealed record TicketInspectResponse(
    TicketInspectSummary Ticket,
    IReadOnlyList<TicketOwnershipNode> OwnershipChain,
    PrimaryOrderSummary? PrimaryOrder,
    IReadOnlyList<TicketLockHistoryItem> LockHistory,
    IReadOnlyList<TicketGateScanItem> GateAccessLogs);

public sealed record TicketInspectSummary(
    Guid Id,
    Guid OrganizerId,
    string TicketCode,
    string EventName,
    DateTimeOffset? EventStartAt,
    string SeatZone,
    decimal OriginalPrice,
    string OwnerName,
    string OwnerEmail,
    string? OwnerPhone,
    string Status,
    string? PreviousTicketCode,
    DateTimeOffset? TransferredAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record TicketOwnershipNode(
    string Generation,
    string TicketCode,
    string OwnerName,
    string OwnerEmail,
    string? OwnerPhone,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? TransferredAt,
    bool IsCurrent);

public sealed record PrimaryOrderSummary(
    Guid OrderId,
    string EventId,
    string TierName,
    int Quantity,
    decimal TotalAmount,
    string Status,
    DateTimeOffset PaidAt);

public sealed record TicketLockHistoryItem(
    string TicketCode,
    string LockId,
    string State,
    DateTimeOffset AcquiredAt,
    DateTimeOffset? ReleasedAt);

public sealed record TicketGateScanItem(
    Guid Id,
    string TicketCode,
    string GateName,
    string Result,
    DateTimeOffset ScannedAt);
