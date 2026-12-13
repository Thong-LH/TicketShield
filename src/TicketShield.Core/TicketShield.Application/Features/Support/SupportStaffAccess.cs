using TicketShield.Domain.Entities;
using TicketShield.Domain.Enums;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Support;

internal static class SupportStaffAccess
{
    public static bool IsAdmin(string? role) =>
        string.Equals(role, "Admin", StringComparison.OrdinalIgnoreCase);

    public static bool IsStaff(string? role) =>
        IsAdmin(role) || string.Equals(role, "Moderator", StringComparison.OrdinalIgnoreCase);

    public static string? PublicActionBlockedReason(SupportRequest request, Guid actorId, string? role)
    {
        if (actorId == Guid.Empty || !IsStaff(role))
            return "Staff access is required.";

        return request.Status switch
        {
            SupportRequestStatus.Open => "Claim this request before taking action.",
            SupportRequestStatus.InProgress when request.AssignedStaffId == actorId => null,
            SupportRequestStatus.InProgress => "Only the assigned staff member can take this action.",
            SupportRequestStatus.EscalatedToAdmin when IsAdmin(role) => null,
            SupportRequestStatus.EscalatedToAdmin => "Only Admin can take this action while the request is escalated.",
            _ => "This request is resolved or closed."
        };
    }

    public static void EnsurePublicActionAllowed(SupportRequest request, Guid actorId, string? role)
    {
        var reason = PublicActionBlockedReason(request, actorId, role);
        if (reason is null) return;

        if (request.Status is SupportRequestStatus.Resolved or SupportRequestStatus.Closed)
            throw new BusinessRuleViolationException(reason);

        throw new ForbiddenAccessException(reason);
    }
}
