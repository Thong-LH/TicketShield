namespace TicketShield.Application.Common.Interfaces;

public enum OrganizerTransferState
{
    /// <summary>The organizer could not be asked or gave no usable answer; ask again later.</summary>
    Unknown,
    /// <summary>The ticket is with the buyer.</summary>
    Transferred,
    /// <summary>The ticket never moved (or was revoked), and the organizer will refuse any late transfer.</summary>
    NotTransferred
}

public sealed record OrganizerTransferCheck(
    OrganizerTransferState State,
    string? NewTicketCode = null,
    string? QrCodeData = null,
    string? Error = null);

public enum OrganizerRevokeState
{
    /// <summary>The organizer could not be asked; ask again later.</summary>
    Unknown,
    /// <summary>The buyer holds no ticket from this order any more (revoked, or never transferred).</summary>
    Done,
    /// <summary>The ticket was already used at the gate and can no longer be revoked: an admin must step in.</summary>
    Impossible
}

public sealed record OrganizerRevokeResult(OrganizerRevokeState State, string? Error = null);

/// <summary>
/// BR-E08: settles a ticket transfer whose first answer was unclear by asking the organizer what really
/// happened, and undoes a transfer the buyer was refunded for.
/// </summary>
public interface IOrganizerTransferReconciler
{
    /// <param name="includeLegacyOperation">
    /// Also ask about the operation id used before transfers were scoped to one order (rows that entered
    /// review before the upgrade).
    /// </param>
    Task<OrganizerTransferCheck> CheckAsync(Guid listingId, Guid buyerId, Guid escrowId, bool includeLegacyOperation, CancellationToken ct);

    Task<OrganizerRevokeResult> RevokeAsync(Guid listingId, Guid buyerId, Guid escrowId, bool includeLegacyOperation, CancellationToken ct);
}

/// <summary>BR-E08: re-asks the organizer about orders in TransferNeedsReview and decides them.</summary>
public interface ITransferReviewService
{
    /// <summary>One pass over every order waiting for a transfer decision or a revoke. Returns how many changed.</summary>
    Task<int> ReviewDueAsync(CancellationToken ct);

    /// <summary>Asks the organizer about one order and decides it if the answer (or the deadline) allows.</summary>
    Task<TransferReviewOutcome> ReviewAsync(Guid escrowId, CancellationToken ct);
}

public enum TransferReviewOutcome
{
    NothingToDo,
    StillWaiting,
    Completed,
    Refunded,
    RefundedAfterDeadline,
    RevokeConfirmed,
    RevokeStillPending,
    RevokeImpossible
}
