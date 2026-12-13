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
    public static readonly TimeSpan AutoCloseAfterResolution = TimeSpan.FromHours(72);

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

    public SupportRequestMessage Claim(Guid staffId, string staffLabel, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.Open || AssignedStaffId.HasValue)
        {
            throw new BusinessRuleViolationException("Only an unassigned Open support request can be claimed.");
        }

        var prev = Status;
        AssignedStaffId = staffId;
        Status = SupportRequestStatus.InProgress;
        Touch(now);

        return CreateSystemMessage(staffId, $"Assigned to {staffLabel} ({prev} -> {Status}).", now);
    }

    public SupportRequestMessage ReleaseAssignment(Guid actorId, string reason, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.InProgress)
        {
            throw new BusinessRuleViolationException("Only an InProgress support request can be released back to Open.");
        }

        if (!AssignedStaffId.HasValue || AssignedStaffId.Value != actorId)
        {
            throw new ForbiddenAccessException("Only the staff member currently assigned to this request can release it back to the queue.");
        }

        var prev = Status;
        AssignedStaffId = null;
        Status = SupportRequestStatus.Open;
        Touch(now);

        var note = string.IsNullOrWhiteSpace(reason) ? "Unassigned" : reason.Trim();
        return CreateSystemMessage(actorId, $"Released back to queue ({prev} -> Open). Reason: {note}", now);
    }

    public void OnCustomerReply(DateTimeOffset now)
    {
        if (Status is SupportRequestStatus.Closed or SupportRequestStatus.Resolved)
        {
            throw new BusinessRuleViolationException("Cannot reply to a resolved or closed support request. Reopen it first if eligible.");
        }

        Touch(now);
    }

    public SupportRequestMessage Escalate(Guid staffId, string reason, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.InProgress)
        {
            throw new BusinessRuleViolationException("Only an active InProgress request can be escalated to Admin.");
        }

        if (!AssignedStaffId.HasValue || AssignedStaffId.Value != staffId)
        {
            throw new ForbiddenAccessException("Only the staff member assigned to this request can escalate it to Admin.");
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

    public (SupportRequestMessage AuditLog, SupportRequestMessage PublicReply) Resolve(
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
        else if (Status is not (SupportRequestStatus.InProgress or SupportRequestStatus.EscalatedToAdmin))
        {
            throw new BusinessRuleViolationException($"Cannot resolve a support request from {Status} status.");
        }

        if (Status == SupportRequestStatus.EscalatedToAdmin && !isAdmin)
        {
            throw new ForbiddenAccessException("Only Admin can resolve an EscalatedToAdmin request.");
        }

        if (Status == SupportRequestStatus.InProgress && (!AssignedStaffId.HasValue || AssignedStaffId.Value != actorId))
        {
            throw new ForbiddenAccessException("Only the staff member assigned to this request can resolve it from InProgress.");
        }

        var trimmed = summary.Trim();
        var prev = Status;
        Status = SupportRequestStatus.Resolved;
        ResolutionCode = code;
        ResolutionSummary = trimmed;
        ResolvedAt = now;
        Touch(now);

        var auditLog = CreateSystemMessage(actorId, $"Resolved ({prev} -> Resolved) [{code}]: {trimmed}", now);
        var publicReply = new SupportRequestMessage
        {
            Id = Guid.NewGuid(),
            SupportRequestId = Id,
            SenderId = actorId,
            SenderRole = isAdmin ? "Admin" : "Moderator",
            Content = trimmed,
            IsInternal = false,
            CreatedAt = now,
            UpdatedAt = now
        };
        return (auditLog, publicReply);
    }

    public SupportRequestMessage ConfirmResolved(Guid customerId, DateTimeOffset now)
    {
        if (Status != SupportRequestStatus.Resolved)
        {
            throw new BusinessRuleViolationException("Only a resolved support request can be confirmed closed.");
        }

        return Close(customerId, "Confirmed resolved by customer", now);
    }

    public SupportRequestMessage CancelByCustomer(Guid customerId, string? reason, DateTimeOffset now)
    {
        if (Status is not (SupportRequestStatus.Open or SupportRequestStatus.InProgress or SupportRequestStatus.EscalatedToAdmin))
        {
            throw new BusinessRuleViolationException("Only an active support request can be cancelled.");
        }

        var note = string.IsNullOrWhiteSpace(reason) ? "Cancelled by customer" : reason.Trim();
        return Close(customerId, note, now);
    }

    public SupportRequestMessage AutoClose(DateTimeOffset now, string? closedReason = null)
    {
        if (Status != SupportRequestStatus.Resolved)
        {
            throw new BusinessRuleViolationException("Only a resolved support request can be auto-closed.");
        }

        var prev = Status;
        Status = SupportRequestStatus.Closed;
        ClosedReason = string.IsNullOrWhiteSpace(closedReason)
            ? "Auto-closed after 72 hours without customer response"
            : closedReason.Trim();
        ClosedAt = now;
        Touch(now);

        return CreateSystemMessage(null, $"Auto-closed ({prev} -> Closed). Reason: {ClosedReason}", now);
    }

    private SupportRequestMessage Close(Guid? actorId, string reason, DateTimeOffset now)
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

    public bool CanReopenAt(DateTimeOffset now)
    {
        if (Status is not (SupportRequestStatus.Resolved or SupportRequestStatus.Closed))
        {
            return false;
        }

        if (ReopenCount >= MaxReopenCount)
        {
            return false;
        }

        var anchor = ClosedAt ?? ResolvedAt ?? UpdatedAt;
        return now - anchor <= ReopenWindow;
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
        ResolvedAt = null;
        ClosedAt = null;
        ClosedReason = null;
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

    public (SupportRequestMessage AuditLog, SupportRequestMessage PublicReply) LinkConvertedDispute(
        Guid staffId,
        bool isAdmin,
        Guid disputeId,
        string disputeCode,
        string reason,
        DateTimeOffset now)
    {
        RelatedDisputeId = disputeId;
        var prev = Status;
        Status = SupportRequestStatus.Resolved;
        ResolutionCode = SupportResolutionCode.ConvertedToDispute;
        ResolutionSummary = $"Converted to Dispute {disputeCode}.";
        ResolvedAt = now;
        Touch(now);

        var auditLog = CreateSystemMessage(staffId, $"Converted to Dispute {disputeCode} ({prev} -> Resolved). Reason: {reason.Trim()}", now);
        var publicReply = new SupportRequestMessage
        {
            Id = Guid.NewGuid(),
            SupportRequestId = Id,
            SenderId = staffId,
            SenderRole = isAdmin ? "Admin" : "Moderator",
            Content = $"Your support request has been converted into formal Dispute {disputeCode}.",
            IsInternal = false,
            CreatedAt = now,
            UpdatedAt = now
        };
        return (auditLog, publicReply);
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
        IsInternal = true,
        CreatedAt = now,
        UpdatedAt = now
    };
}
