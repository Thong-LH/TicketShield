using Microsoft.AspNetCore.SignalR;
using TicketShield.API.Hubs;
using TicketShield.Application.Common.Interfaces;

namespace TicketShield.API.Services;

public sealed class SignalRSupportRealtimeNotifier(
    IHubContext<SupportHub> hub,
    ILogger<SignalRSupportRealtimeNotifier> logger)
    : ISupportRealtimeNotifier
{
    private const string EventName = "SupportChanged";

    public Task NotifyRequestCreatedAsync(Guid requestId, Guid customerId, CancellationToken ct = default)
        => BroadcastAsync(requestId, customerId, kind: "created", notifyCustomer: true, ct);

    public Task NotifyMessageAddedAsync(Guid requestId, Guid customerId, bool isInternal, CancellationToken ct = default)
        => BroadcastAsync(requestId, customerId, kind: isInternal ? "internal_note" : "message", notifyCustomer: !isInternal, ct);

    public Task NotifyRequestUpdatedAsync(Guid requestId, Guid customerId, bool notifyCustomer = true, CancellationToken ct = default)
        => BroadcastAsync(requestId, customerId, kind: "updated", notifyCustomer, ct);

    private async Task BroadcastAsync(Guid requestId, Guid customerId, string kind, bool notifyCustomer, CancellationToken ct)
    {
        var payload = new
        {
            requestId,
            kind,
            occurredAt = DateTimeOffset.UtcNow
        };

        try
        {
            await hub.Clients.Group(SupportHub.StaffGroup)
                .SendAsync(EventName, payload, ct);

            if (notifyCustomer && customerId != Guid.Empty)
            {
                await hub.Clients.Group(SupportHub.UserGroup(customerId))
                    .SendAsync(EventName, payload, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Mutation is already committed; socket dispatch failures must not fail or roll back the request.
            logger.LogWarning(ex, "Could not push support realtime event ({Kind}) for request {RequestId}.", kind, requestId);
        }
    }
}
