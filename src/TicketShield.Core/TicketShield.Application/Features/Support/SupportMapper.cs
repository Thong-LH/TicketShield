using System.Text.RegularExpressions;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;

namespace TicketShield.Application.Features.Support;

internal static partial class SupportMapper
{
    [GeneratedRegex(@"\bDP-[A-Z0-9]+\b", RegexOptions.IgnoreCase)]
    private static partial Regex DisputeCodePattern();

    public static SupportRequestStatus ProjectStatus(SupportRequestStatus status, bool includeInternal) =>
        !includeInternal && status == SupportRequestStatus.EscalatedToAdmin
            ? SupportRequestStatus.InProgress
            : status;

    public static DateTimeOffset ComputePublicUpdatedAt(SupportRequest r)
    {
        var latest = r.CreatedAt;
        if (r.ResolvedAt.HasValue && r.ResolvedAt.Value > latest) latest = r.ResolvedAt.Value;
        if (r.ClosedAt.HasValue && r.ClosedAt.Value > latest) latest = r.ClosedAt.Value;

        if (r.Messages is { Count: > 0 })
        {
            foreach (var msg in r.Messages)
            {
                if (IsPublicMessage(msg) && msg.CreatedAt > latest)
                {
                    latest = msg.CreatedAt;
                }
            }
        }

        return latest;
    }

    public static DateTimeOffset? ComputeLastPublicStaffActivityAt(SupportRequest r)
    {
        DateTimeOffset? latest = r.ResolvedAt;

        if (r.Messages is { Count: > 0 })
        {
            foreach (var msg in r.Messages)
            {
                if (IsPublicMessage(msg)
                    && !string.Equals(msg.SenderRole, "Customer", StringComparison.OrdinalIgnoreCase)
                    && (!latest.HasValue || msg.CreatedAt > latest.Value))
                {
                    latest = msg.CreatedAt;
                }
            }
        }

        return latest;
    }

    public static string? BuildPublicResolutionSummary(SupportRequest r, string? relatedDisputeCode = null)
    {
        if (r.ResolutionCode == SupportResolutionCode.ConvertedToDispute || r.RelatedDisputeId.HasValue)
        {
            var code = !string.IsNullOrWhiteSpace(relatedDisputeCode)
                ? relatedDisputeCode.Trim()
                : ExtractDisputeCode(r.ResolutionSummary);
            return !string.IsNullOrWhiteSpace(code)
                ? $"Converted to Dispute {code}."
                : "Converted to formal Dispute.";
        }

        return r.ResolutionSummary;
    }

    public static SupportRequestSummaryDto ToSummary(SupportRequest r, bool includeInternal = true) => new(
        Id: r.Id,
        Code: r.Code,
        Category: r.Category,
        Status: ProjectStatus(r.Status, includeInternal),
        Subject: r.Subject,
        PaymentReference: r.PaymentReference,
        RelatedEscrowId: r.RelatedEscrowId,
        RelatedListingId: r.RelatedListingId,
        RelatedVerificationId: includeInternal ? r.RelatedVerificationId : null,
        RelatedDisputeId: r.RelatedDisputeId,
        UserId: r.UserId,
        CustomerName: r.User?.FullName ?? string.Empty,
        CustomerEmail: r.User?.Email ?? string.Empty,
        AssignedStaffId: includeInternal ? r.AssignedStaffId : null,
        AssignedStaffName: includeInternal ? r.AssignedStaff?.FullName : null,
        EscalatedToAdmin: includeInternal && r.EscalatedToAdmin,
        ResolutionCode: includeInternal ? r.ResolutionCode : null,
        EmailResendCount: r.EmailResendCount,
        ReopenCount: r.ReopenCount,
        CreatedAt: r.CreatedAt,
        UpdatedAt: includeInternal ? r.UpdatedAt : ComputePublicUpdatedAt(r),
        LastPublicStaffActivityAt: ComputeLastPublicStaffActivityAt(r));

    public static SupportRequestDetailDto ToDetail(
        SupportRequest r,
        bool includeInternal,
        DateTimeOffset? after = null,
        Guid? afterId = null,
        DateTimeOffset? now = null,
        ISupportAutoClosePolicy? autoClosePolicy = null,
        bool canApproveDisputeConversion = false,
        string? relatedDisputeCode = null)
    {
        var currentTime = now ?? DateTimeOffset.UtcNow;
        var policy = autoClosePolicy ?? SupportAutoClosePolicy.Default;

        var filtered = r.Messages
            .Where(m => includeInternal || IsPublicMessage(m))
            .OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.Id)
            .Where(m => !after.HasValue
                || m.CreatedAt > after.Value
                || (m.CreatedAt == after.Value && (!afterId.HasValue || m.Id.CompareTo(afterId.Value) > 0)));

        var messages = filtered
            .Select(m =>
            {
                var isCustomer = string.Equals(m.SenderRole, "Customer", StringComparison.OrdinalIgnoreCase);
                var isSystem = string.Equals(m.SenderRole, "System", StringComparison.OrdinalIgnoreCase);
                if (!includeInternal && !isCustomer)
                {
                    return new SupportRequestMessageDto(
                        Id: m.Id,
                        SenderId: null,
                        SenderName: "Support",
                        SenderRole: "Support",
                        Content: m.Content,
                        AttachmentUrl: m.AttachmentUrl,
                        IsInternal: false,
                        CreatedAt: m.CreatedAt);
                }

                return new SupportRequestMessageDto(
                    Id: m.Id,
                    SenderId: m.SenderId,
                    SenderName: isSystem ? "System" : (m.Sender?.FullName ?? m.SenderRole),
                    SenderRole: m.SenderRole,
                    Content: m.Content,
                    AttachmentUrl: m.AttachmentUrl,
                    IsInternal: m.IsInternal,
                    CreatedAt: m.CreatedAt);
            })
            .ToList();

        return new SupportRequestDetailDto(
            Id: r.Id,
            Code: r.Code,
            Category: r.Category,
            Status: ProjectStatus(r.Status, includeInternal),
            Subject: r.Subject,
            Description: r.Description,
            PaymentReference: r.PaymentReference,
            RelatedEscrowId: r.RelatedEscrowId,
            RelatedListingId: r.RelatedListingId,
            RelatedVerificationId: includeInternal ? r.RelatedVerificationId : null,
            RelatedDisputeId: r.RelatedDisputeId,
            AttachmentUrl: r.AttachmentUrl,
            UserId: r.UserId,
            CustomerName: r.User?.FullName ?? string.Empty,
            CustomerEmail: r.User?.Email ?? string.Empty,
            CustomerPhone: r.User?.PhoneNumber,
            AssignedStaffId: includeInternal ? r.AssignedStaffId : null,
            AssignedStaffName: includeInternal ? r.AssignedStaff?.FullName : null,
            EscalatedToAdmin: includeInternal && r.EscalatedToAdmin,
            EscalatedByStaffId: includeInternal ? r.EscalatedByStaffId : null,
            ResolutionCode: includeInternal ? r.ResolutionCode : null,
            ResolutionSummary: includeInternal ? r.ResolutionSummary : BuildPublicResolutionSummary(r, relatedDisputeCode),
            ClosedReason: includeInternal ? r.ClosedReason : null,
            ResolvedAt: r.ResolvedAt,
            ClosedAt: r.ClosedAt,
            AutoCloseAt: policy.ComputeAutoCloseAt(r),
            CanReopen: r.CanReopenAt(currentTime),
            EmailResendCount: r.EmailResendCount,
            ReopenCount: r.ReopenCount,
            BuyerConfirmedDisputeConvert: r.BuyerConfirmedDisputeConvert,
            CanApproveDisputeConversion: canApproveDisputeConversion,
            CreatedAt: r.CreatedAt,
            UpdatedAt: includeInternal ? r.UpdatedAt : ComputePublicUpdatedAt(r),
            Messages: messages);
    }

    public static bool IsPublicMessage(SupportRequestMessage m) =>
        !m.IsInternal && !string.Equals(m.SenderRole, "System", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractDisputeCode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = DisputeCodePattern().Match(text);
        return match.Success ? match.Value.ToUpperInvariant() : null;
    }

    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return string.Empty;
        var trimmed = email.Trim();
        var at = trimmed.IndexOf('@');
        if (at <= 0) return "***";
        var local = trimmed[..at];
        var domain = trimmed[(at + 1)..];
        var visible = local.Length <= 2 ? local[..1] : local[..2];
        return $"{visible}***@{domain}";
    }

    public static string MaskAccount(string? accountNumber)
    {
        if (string.IsNullOrWhiteSpace(accountNumber)) return string.Empty;
        var clean = accountNumber.Trim();
        return clean.Length <= 4 ? clean : new string('*', clean.Length - 4) + clean[^4..];
    }
}
