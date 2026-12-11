using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Common.Interfaces;

public interface IEmailService
{
    Task SendEmailAsync(string toEmail, string subject, string htmlBody, CancellationToken cancellationToken = default);

    Task<EmailSendResult> TrySendEmailAsync(
        string toEmail,
        string subject,
        string htmlBody,
        bool persistFailureToOutbox = true,
        CancellationToken cancellationToken = default);
}
