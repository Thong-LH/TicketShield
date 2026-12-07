using Microsoft.AspNetCore.SignalR;
using TicketShield.API.Hubs;

namespace TicketShield.API.Services;

public sealed class DisputeRealtimeNotifier(IHubContext<DisputeHub> hub, ILogger<DisputeRealtimeNotifier> logger)
{
    public async Task NotifyChangedAsync(Guid disputeId)
    {
        try
        {
            // Send only an invalidation hint. Staff fetch the authorized, current dossier through the API.
            await hub.Clients.Group(DisputeHub.StaffGroup)
                .SendAsync("DisputeChanged", new { disputeId });
        }
        catch (Exception ex)
        {
            // The mutation is already committed. A socket failure must not make the organizer retry it.
            logger.LogWarning(ex, "Could not notify staff of dispute {DisputeId} update", disputeId);
        }
    }
}
