namespace TicketShield.Application.Features.Support.Models;

public sealed record StaffSupportTimelineStepDto(
    string Label,
    string Status,
    DateTimeOffset? Timestamp,
    string? Detail);

public sealed record StaffSupportEscrowSummaryDto(
    Guid EscrowId,
    Guid ListingId,
    string EventName,
    string Status,
    string? PaymentReference,
    decimal TotalBuyerPaid,
    decimal NetSellerPayout,
    DateTimeOffset? UnlockAt,
    DateTimeOffset? TransferredAt,
    string? TransferReviewNote,
    string? NewTicketCode,
    string? PayoutStatus,
    int PayoutRetryCount,
    string? PayoutLastError,
    string? MaskedPayoutAccount,
    string? PayoutAccountName,
    bool IsUnlockSoonWarning);

public sealed record StaffSupportIncomingTransferDto(
    Guid Id,
    long SePayTransactionId,
    string BankReference,
    decimal Amount,
    decimal AmountDelta,
    string Content,
    string MatchStatus,
    string RefundStatus,
    DateTimeOffset? TransactionDate);

public sealed record StaffSupportEmailRecordDto(
    Guid Id,
    string RecipientEmail,
    string Subject,
    string Status,
    int AttemptCount,
    int MaxAttempts,
    string? LastError,
    DateTimeOffset? NextRetryAt,
    DateTimeOffset? SentAt);

public sealed record StaffSupportVerificationDto(
    string VerificationId,
    string TicketCode,
    string State,
    int AgeMinutes,
    int MinutesUntilAutoRelease);

public sealed record StaffSupportDisputeSummaryDto(
    Guid DisputeId,
    string DisputeCode,
    string Status,
    string? Resolution,
    DateTimeOffset CreatedAt);

public sealed record StaffSupportActionEligibilityDto(
    bool CanResendEmail,
    string? ResendEmailDisabledReason,
    bool CanUnlockTicket,
    string? UnlockTicketDisabledReason,
    bool CanConvertToDispute,
    string? ConvertToDisputeDisabledReason);

public sealed record StaffSupportContext360Dto(
    IReadOnlyList<StaffSupportTimelineStepDto> Timeline,
    StaffSupportEscrowSummaryDto? Escrow,
    IReadOnlyList<StaffSupportIncomingTransferDto> IncomingTransfers,
    IReadOnlyList<StaffSupportEmailRecordDto> RecentEmails,
    IReadOnlyList<StaffSupportVerificationDto> ActiveVerifications,
    StaffSupportDisputeSummaryDto? RelatedDispute,
    int CustomerTotalOrders,
    int CustomerTotalSupportRequests,
    int CustomerTotalDisputes,
    StaffSupportActionEligibilityDto Eligibility);
