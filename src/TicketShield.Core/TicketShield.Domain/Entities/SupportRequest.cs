using TicketShield.Domain.Common;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Domain.Entities;

public class SupportRequest : BaseEntity
{
    public const int MaxOpenRequestsPerUser = 5;
    public const int MaxEmailResendsPerRequest = 3;
    public const int MaxReopenCount = 2;
    public static readonly TimeSpan ReopenWindow = TimeSpan.FromDays(7);

    public string Code { get; set; } = string.Empty;
    public Guid UserId { get; set; }
    public SupportRequestCategory Category { get; set; }
    public SupportRequestStatus Status { get; set; } = SupportRequestStatus.Open;
    public string Subject { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    public Guid? RelatedEscrowId { get; set; }
    public Guid? RelatedListingId { get; set; }
    public string? RelatedVerificationId { get; set; }
    public Guid? RelatedDisputeId { get; set; }
    public string? PaymentReference { get; set; }
    public string? AttachmentUrl { get; set; }

    public Guid? AssignedStaffId { get; set; }
    public Guid? EscalatedByStaffId { get; set; }
    public bool EscalatedToAdmin { get; set; }
    public SupportResolutionCode? ResolutionCode { get; set; }
    public string? ResolutionSummary { get; set; }
    public string? ClosedReason { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }

    public int EmailResendCount { get; set; }
    public int ReopenCount { get; set; }
    public bool BuyerConfirmedDisputeConvert { get; set; }
    public int Version { get; set; } = 1;

    // Navigation
    public ShadowUser User { get; set; } = null!;
    public ShadowUser? AssignedStaff { get; set; }
    public ICollection<SupportRequestMessage> Messages { get; set; } = new List<SupportRequestMessage>();

    public static bool IsMoneyResolution(SupportResolutionCode code) =>
        code is SupportResolutionCode.TransferMatched or SupportResolutionCode.RefundQueued;

    public SupportRequestMessage Claim(Guid staffId, string staffLabel, bool canReassign, DateTimeOffset now)
    {
        if (Status is SupportRequestStatus.Resolved or SupportRequestStatus.Closed)
        {
            throw new BusinessRuleViolationException("Cannot claim a resolved or closed support request.");
        }

        if (AssignedStaffId.HasValue && AssignedStaffId.Value != staffId && !canReassign)
        {
            throw new BusinessRuleViolationException("This support request is already assigned to another staff member.");
        }

        var prev = Status;
        AssignedStaffId = staffId;
        if (Status == SupportRequestStatus.Open)
        {
            Status = SupportRequestStatus.InProgress;
        }
        Touch(now);

        return CreateSystemMessage(staffId, $"Assigned to {staffLabel} ({prev} -> {Status}).", now);
    }

    public SupportRequestMessage ReleaseAssignment(Guid actorId, string reason, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.InProgress)
        {
            throw new BusinessRuleViolationException("Only an InProgress support request can be released back to Open.");
        }

        var prev = Status;
        AssignedStaffId = null;
        Status = SupportRequestStatus.Open;
        Touch(now);

        var note = string.IsNullOrWhiteSpace(reason) ? "Unassigned" : reason.Trim();
        return CreateSystemMessage(actorId, $"Released back to queue ({prev} -> Open). Reason: {note}", now);
    }

    public SupportRequestMessage RequestUserInfo(Guid staffId, string? reason, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.InProgress)
        {
            throw new BusinessRuleViolationException("Request must be InProgress to ask customer for more information.");
        }

        Status = SupportRequestStatus.WaitingForUser;
        Touch(now);
        var suffix = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" Note: {reason.Trim()}";
        return CreateSystemMessage(staffId, $"Status changed (InProgress -> WaitingForUser).{suffix}", now);
    }

    public SupportRequestMessage? OnCustomerReply(Guid customerId, DateTimeOffset now)
    {
        if (Status == SupportRequestStatus.Closed)
        {
            throw new BusinessRuleViolationException("Cannot reply to a closed support request. Reopen it first if eligible.");
        }

        if (Status == SupportRequestStatus.WaitingForUser)
        {
            Status = SupportRequestStatus.InProgress;
            Touch(now);
            return CreateSystemMessage(customerId, "Customer replied (WaitingForUser -> InProgress).", now);
        }

        Touch(now);
        return null;
    }

    public SupportRequestMessage Escalate(Guid staffId, string reason, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.InProgress && Status != SupportRequestStatus.WaitingForUser)
        {
            throw new BusinessRuleViolationException("Only an active InProgress or WaitingForUser request can be escalated to Admin.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new BusinessRuleViolationException("Escalation reason is required.");
        }

        var prev = Status;
        Status = SupportRequestStatus.EscalatedToAdmin;
        EscalatedToAdmin = true;
        EscalatedByStaffId = staffId;
        Touch(now);

        return CreateSystemMessage(staffId, $"Escalated to Admin ({prev} -> EscalatedToAdmin). Reason: {reason.Trim()}", now);
    }

    public SupportRequestMessage ReturnFromEscalation(Guid adminId, string guidance, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.EscalatedToAdmin)
        {
            throw new BusinessRuleViolationException("Only an EscalatedToAdmin request can be returned to staff.");
        }

        if (string.IsNullOrWhiteSpace(guidance))
        {
            throw new BusinessRuleViolationException("Guidance note is required when returning an escalated request.");
        }

        Status = SupportRequestStatus.InProgress;
        EscalatedToAdmin = false;
        Touch(now);

        return CreateSystemMessage(adminId, $"Returned by Admin (EscalatedToAdmin -> InProgress). Guidance: {guidance.Trim()}", now);
    }

    public SupportRequestMessage Resolve(
        Guid actorId,
        bool isAdmin,
        SupportResolutionCode code,
        string summary,
        DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(summary))
        {
            throw new BusinessRuleViolationException("Resolution summary is required.");
        }

        if (IsMoneyResolution(code))
        {
            if (!isAdmin)
            {
                throw new ForbiddenAccessException("Only Admin can resolve support requests with money-impacting outcomes.");
            }
            if (Status != SupportRequestStatus.EscalatedToAdmin)
            {
                throw new BusinessRuleViolationException("Money-impacting resolutions require the request to be in EscalatedToAdmin status.");
            }
            if (EscalatedByStaffId.HasValue && EscalatedByStaffId.Value == actorId)
            {
                throw new ForbiddenAccessException("An Admin cannot approve a money resolution on a request they escalated themselves.");
            }
        }
        else if (Status is not (SupportRequestStatus.InProgress or SupportRequestStatus.WaitingForUser or SupportRequestStatus.EscalatedToAdmin))
        {
            throw new BusinessRuleViolationException($"Cannot resolve a support request from {Status} status.");
        }

        if (Status == SupportRequestStatus.EscalatedToAdmin && !isAdmin)
        {
            throw new ForbiddenAccessException("Only Admin can resolve an EscalatedToAdmin request.");
        }

        var prev = Status;
        Status = SupportRequestStatus.Resolved;
        ResolutionCode = code;
        ResolutionSummary = summary.Trim();
        ResolvedAt = now;
        Touch(now);

        return CreateSystemMessage(actorId, $"Resolved ({prev} -> Resolved) [{code}]: {summary.Trim()}", now);
    }

    public SupportRequestMessage Close(Guid actorId, string reason, DateTimeOffset now)
    {
        if (Status == SupportRequestStatus.Closed)
        {
            throw new BusinessRuleViolationException("Support request is already closed.");
        }

        var prev = Status;
        Status = SupportRequestStatus.Closed;
        ClosedReason = string.IsNullOrWhiteSpace(reason) ? "Closed" : reason.Trim();
        ClosedAt = now;
        Touch(now);

        return CreateSystemMessage(actorId, $"Closed ({prev} -> Closed). Reason: {ClosedReason}", now);
    }

    public SupportRequestMessage Reopen(Guid customerId, string reason, DateTimeOffset now)
    {
        if (Status is not (SupportRequestStatus.Resolved or SupportRequestStatus.Closed))
        {
            throw new BusinessRuleViolationException("Only a Resolved or Closed support request can be reopened.");
        }

        if (ReopenCount >= MaxReopenCount)
        {
            throw new BusinessRuleViolationException($"Support request cannot be reopened more than {MaxReopenCount} times.");
        }

        var anchor = ClosedAt ?? ResolvedAt ?? UpdatedAt;
        if (now - anchor > ReopenWindow)
        {
            throw new BusinessRuleViolationException("Reopen window (7 days) has expired.");
        }

        var prev = Status;
        Status = SupportRequestStatus.Open;
        AssignedStaffId = null;
        EscalatedToAdmin = false;
        ReopenCount++;
        Touch(now);

        var note = string.IsNullOrWhiteSpace(reason) ? "Customer requested reopen" : reason.Trim();
        return CreateSystemMessage(customerId, $"Reopened by customer ({prev} -> Open, #{ReopenCount}/{MaxReopenCount}). Reason: {note}", now);
    }

    public SupportRequestMessage RecordEmailResend(
        Guid staffId,
        string targetEmail,
        DateTimeOffset now,
        bool delivered = true,
        string? errorMessage = null)
    {
        if (Status is SupportRequestStatus.Resolved or SupportRequestStatus.Closed)
        {
            throw new BusinessRuleViolationException("Cannot resend email on a resolved or closed support request.");
        }

        if (EmailResendCount >= MaxEmailResendsPerRequest)
        {
            throw new BusinessRuleViolationException($"Email resend limit ({MaxEmailResendsPerRequest}) reached for this support request.");
        }

        EmailResendCount++;
        Touch(now);
        var content = delivered
            ? $"Staff resent email to {targetEmail} ({EmailResendCount}/{MaxEmailResendsPerRequest}) — Delivered."
            : $"Staff attempted to resend email to {targetEmail} ({EmailResendCount}/{MaxEmailResendsPerRequest}) — Failed, queued for automatic retry{(string.IsNullOrWhiteSpace(errorMessage) ? string.Empty : $": {errorMessage.Trim()}")}.";
        return CreateSystemMessage(staffId, content, now);
    }

    public SupportRequestMessage LinkConvertedDispute(Guid staffId, Guid disputeId, string disputeCode, string reason, DateTimeOffset now)
    {
        RelatedDisputeId = disputeId;
        var prev = Status;
        Status = SupportRequestStatus.Resolved;
        ResolutionCode = SupportResolutionCode.ConvertedToDispute;
        ResolutionSummary = $"Converted to Dispute {disputeCode}: {reason.Trim()}";
        ResolvedAt = now;
        Touch(now);

        return CreateSystemMessage(staffId, $"Converted to Dispute {disputeCode} ({prev} -> Resolved). Reason: {reason.Trim()}", now);
    }

    private void Touch(DateTimeOffset now)
    {
        UpdatedAt = now;
        Version++;
    }

    private SupportRequestMessage CreateSystemMessage(Guid? actorId, string content, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        SupportRequestId = Id,
        SenderId = actorId,
        SenderRole = "System",
        Content = content,
        IsInternal = false,
        CreatedAt = now,
        UpdatedAt = now
    };
}
