using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Features.ResaleListings.Common;
using TicketShield.Contracts.Events;
using TicketShield.Domain.Enums;

namespace TicketShield.Infrastructure.Messaging.Consumers;

public class UserProfileUpdatedConsumer : IConsumer<IUserProfileUpdatedEvent>
{
    private readonly ITicketShieldDbContext _context;
    private readonly ILogger<UserProfileUpdatedConsumer> _logger;
    private readonly ITicketVerificationService? _verification;
    private readonly IAdminAlertService? _adminAlerts;

    public UserProfileUpdatedConsumer(
        ITicketShieldDbContext context,
        ILogger<UserProfileUpdatedConsumer> logger,
        ITicketVerificationService? verification = null,
        IAdminAlertService? adminAlerts = null)
    {
        _context = context;
        _logger = logger;
        _verification = verification;
        _adminAlerts = adminAlerts;
    }

    public async Task Consume(ConsumeContext<IUserProfileUpdatedEvent> context)
    {
        var msg = context.Message;
        _logger.LogInformation("[EventBus] Received UserProfileUpdatedEvent for UserId: {UserId}", msg.UserId);

        var existingShadowUser = await _context.ShadowUsers
            .FirstOrDefaultAsync(u => u.Id == msg.UserId, context.CancellationToken);

        var roleEnum = Enum.TryParse<UserRole>(msg.Role, true, out var r) ? r : UserRole.User;

        if (existingShadowUser != null)
        {
            var justSuspended = existingShadowUser.IsActive && !msg.IsActive;
            existingShadowUser.FullName = msg.FullName;
            existingShadowUser.PhoneNumber = msg.PhoneNumber;
            existingShadowUser.Role = roleEnum;
            existingShadowUser.IsActive = msg.IsActive;
            existingShadowUser.UpdatedAt = msg.UpdatedAt;

            await _context.SaveChangesAsync(context.CancellationToken);
            _logger.LogInformation("[EventBus] Successfully updated ShadowUser for UserId: {UserId}", msg.UserId);

            if (justSuspended)
            {
                // D8: a locked or banned seller's unpaid listings leave the market; paid orders keep their payout.
                var result = await SellerSuspension.UnlistAsync(_context, _verification, msg.UserId, _logger, context.CancellationToken);
                _logger.LogInformation("Seller {UserId} suspended: {Unlisted} listing(s) unlisted, {Holds} hold(s) cancelled.",
                    msg.UserId, result.Unlisted, result.CancelledHolds);
                if (result.OrganizerFailures.Count > 0 && _adminAlerts != null)
                {
                    await _adminAlerts.NotifyAdminsAsync(
                        $"[TicketShield] Organizer did not return {result.OrganizerFailures.Count} ticket(s) of a suspended seller",
                        $"<p>Seller {System.Net.WebUtility.HtmlEncode(existingShadowUser.Email)} was suspended. Their listings were removed from " +
                        $"the market, but the organizer did not unlock these tickets: {System.Net.WebUtility.HtmlEncode(string.Join(", ", result.OrganizerFailures))}.</p>",
                        context.CancellationToken);
                }
            }
        }
        else
        {
            _logger.LogWarning("[EventBus] ShadowUser not found for UserId: {UserId} to update profile", msg.UserId);
        }
    }
}
