namespace TicketShield.Application.Common.Interfaces;

/// <summary>
/// Emails every active admin (plus Alerts:AdminEmail when set), the same channel as payout failures (BR-E06).
/// Never throws: an alert that cannot be sent is logged.
/// </summary>
public interface IAdminAlertService
{
    Task NotifyAdminsAsync(string subject, string html, CancellationToken cancellationToken = default);
}
