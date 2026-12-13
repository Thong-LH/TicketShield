namespace TicketShield.Application.Common.Interfaces;

public interface ISupportRealtimeNotifier
{
    Task NotifyRequestCreatedAsync(Guid requestId, Guid customerId, CancellationToken ct = default);
    Task NotifyMessageAddedAsync(Guid requestId, Guid customerId, bool isInternal, CancellationToken ct = default);
    Task NotifyRequestUpdatedAsync(Guid requestId, Guid customerId, bool notifyCustomer = true, CancellationToken ct = default);
}

