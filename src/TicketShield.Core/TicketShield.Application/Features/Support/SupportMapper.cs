using TicketShield.Application.Features.Support.Models;
using TicketShield.Domain.Entities;

namespace TicketShield.Application.Features.Support;

internal static class SupportMapper
{
    public static SupportRequestSummaryDto ToSummary(SupportRequest r) => new(
        Id: r.Id,
        Code: r.Code,
        Category: r.Category,
        Status: r.Status,
        Subject: r.Subject,
        PaymentReference: r.PaymentReference,
        RelatedEscrowId: r.RelatedEscrowId,
        RelatedListingId: r.RelatedListingId,
        RelatedVerificationId: r.RelatedVerificationId,
        RelatedDisputeId: r.RelatedDisputeId,
        UserId: r.UserId,
        CustomerName: r.User?.FullName ?? string.Empty,
        CustomerEmail: r.User?.Email ?? string.Empty,
        AssignedStaffId: r.AssignedStaffId,
        AssignedStaffName: r.AssignedStaff?.FullName,
        EscalatedToAdmin: r.EscalatedToAdmin,
        ResolutionCode: r.ResolutionCode,
        EmailResendCount: r.EmailResendCount,
        ReopenCount: r.ReopenCount,
        CreatedAt: r.CreatedAt,
        UpdatedAt: r.UpdatedAt);

    public static SupportRequestDetailDto ToDetail(SupportRequest r, bool includeInternal, DateTimeOffset? after = null)
    {
        var messages = r.Messages
            .Where(m => includeInternal || !m.IsInternal)
            .Where(m => !after.HasValue || m.CreatedAt > after.Value)
            .OrderBy(m => m.CreatedAt)
            .Select(m => new SupportRequestMessageDto(
                Id: m.Id,
                SenderId: m.SenderId,
                SenderName: m.SenderRole == "System" ? "System" : (m.Sender?.FullName ?? m.SenderRole),
                SenderRole: m.SenderRole,
                Content: m.Content,
                AttachmentUrl: m.AttachmentUrl,
                IsInternal: m.IsInternal,
                CreatedAt: m.CreatedAt))
            .ToList();

        return new SupportRequestDetailDto(
            Id: r.Id,
            Code: r.Code,
            Category: r.Category,
            Status: r.Status,
            Subject: r.Subject,
            Description: r.Description,
            PaymentReference: r.PaymentReference,
            RelatedEscrowId: r.RelatedEscrowId,
            RelatedListingId: r.RelatedListingId,
            RelatedVerificationId: r.RelatedVerificationId,
            RelatedDisputeId: r.RelatedDisputeId,
            AttachmentUrl: r.AttachmentUrl,
            UserId: r.UserId,
            CustomerName: r.User?.FullName ?? string.Empty,
            CustomerEmail: r.User?.Email ?? string.Empty,
            CustomerPhone: r.User?.PhoneNumber,
            AssignedStaffId: r.AssignedStaffId,
            AssignedStaffName: r.AssignedStaff?.FullName,
            EscalatedToAdmin: r.EscalatedToAdmin,
            EscalatedByStaffId: r.EscalatedByStaffId,
            ResolutionCode: r.ResolutionCode,
            ResolutionSummary: r.ResolutionSummary,
            ClosedReason: r.ClosedReason,
            ResolvedAt: r.ResolvedAt,
            ClosedAt: r.ClosedAt,
            EmailResendCount: r.EmailResendCount,
            ReopenCount: r.ReopenCount,
            BuyerConfirmedDisputeConvert: r.BuyerConfirmedDisputeConvert,
            CreatedAt: r.CreatedAt,
            UpdatedAt: r.UpdatedAt,
            Messages: messages);
    }

    public static string MaskAccount(string? accountNumber)
    {
        if (string.IsNullOrWhiteSpace(accountNumber)) return string.Empty;
        var clean = accountNumber.Trim();
        return clean.Length <= 4 ? clean : new string('*', clean.Length - 4) + clean[^4..];
    }
}
