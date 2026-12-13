using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Common.Interfaces;

/// <summary>
/// Extension over IEmailService that records both Sent and Failed transactional email attempts
/// into EmailDeliveryRecords with an explicit category and linked entity ID (e.g. EscrowId or SupportRequestId).
/// </summary>
public interface ITrackedEmailService
{
    Task SendTrackedEmailAsync(
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid? relatedEntityId,
        CancellationToken cancellationToken = default);

    Task<EmailSendResult> TrySendTrackedEmailAsync(
        string toEmail,
        string subject,
        string htmlBody,
        string category,
        Guid? relatedEntityId,
        bool persistOutcomeToOutbox = true,
        CancellationToken cancellationToken = default);
}
