namespace TicketShield.Domain.Enums;

public enum ListingStatus
{
    Draft,
    Verified,
    Transacting,
    Sold,
    Cancelled,
    Expired
}

public enum VerificationStatus
{
    PendingOtp,
    Verified,
    Rejected
}

public enum EscrowStatus
{
    Pending,
    Locked,
    Releasing,
    Released,
    Refunded,
    Disputed,
    RefundQueued,
    Expired,
    Cancelled,
    TransferNeedsReview
}

public enum PayoutStatus
{
    Pending,
    Processing,
    Success,
    Failed
}

public enum DisputeStatus
{
    Open,
    UnderReview,
    Resolved,
    Rejected
}

public enum DisputeResolution
{
    RefundBuyer,
    ReleaseSeller
}

public enum DisputeReasonCode
{
    TicketInvalid,
    DuplicateEntry,
    FakeTicket
}

public enum UserRole
{
    User,
    Admin,
    Moderator,
    Organizer
}

public enum TicketStatus
{
    Valid,
    LockedForResale,
    Transferred,
    Used,
    Cancelled
}

public enum GateScanResult
{
    Success,
    DuplicateEntry,
    InvalidTicket,
    Revoked
}

/// <summary>BR-E07: what a transfer reported by SePay turned out to be.</summary>
public enum IncomingTransferStatus
{
    /// <summary>Being processed.</summary>
    Received,
    /// <summary>Paid one open order with the exact amount.</summary>
    Matched,
    /// <summary>Paid one open order; the amount above it is returned to the sender.</summary>
    Overpaid,
    /// <summary>The order was already paid: the whole transfer is returned.</summary>
    Duplicate,
    /// <summary>Less than the order amount: the order is not confirmed and the transfer is returned.</summary>
    Underpaid,
    /// <summary>Arrived after the hold ended (by the bank's time): the order is refunded, any extra too.</summary>
    Late,
    /// <summary>No order found for the content: waits for an admin to match it, returned after 72 hours.</summary>
    Unmatched,
    /// <summary>SePay could not be asked yet: retried before the money is accepted.</summary>
    PendingVerification,
    /// <summary>SePay says this transfer does not exist or has another amount: no money, nothing happens.</summary>
    Rejected
}

public enum IncomingRefundStatus
{
    None,
    Queued,
    Refunded
}
