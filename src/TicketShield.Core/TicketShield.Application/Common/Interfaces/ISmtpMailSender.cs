namespace TicketShield.Application.Common.Interfaces;

public interface ISmtpMailSender
{
    Task SendAsync(string toEmail, string subject, string htmlBody, CancellationToken cancellationToken = default);
}
