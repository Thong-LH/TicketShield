using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Services;

/// <summary>Emails every active admin plus Alerts:AdminEmail (the payout-failure channel of BR-E06).</summary>
public sealed class AdminAlertService(
    ITicketShieldDbContext db,
    IConfiguration configuration,
    ILogger<AdminAlertService> logger,
    IEmailService? emailService = null) : IAdminAlertService
{
    public async Task NotifyAdminsAsync(string subject, string html, CancellationToken cancellationToken = default)
    {
        if (emailService is null)
        {
            logger.LogWarning("Admin alert not emailed (no email service): {Subject}", subject);
            return;
        }

        try
        {
            var adminEmails = await db.ShadowUsers
                .AsNoTracking()
                .Where(user => user.Role == UserRole.Admin && user.IsActive && user.Email != "")
                .Select(user => user.Email)
                .ToListAsync(cancellationToken);
            var configured = configuration["Alerts:AdminEmail"];
            if (!string.IsNullOrWhiteSpace(configured))
            {
                adminEmails.Add(configured.Trim());
            }

            foreach (var adminEmail in adminEmails.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await emailService.SendEmailAsync(adminEmail, subject, html, cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to send the admin alert: {Subject}", subject);
        }
    }
}
