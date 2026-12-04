using MediatR;
using TicketShield.Application.Common.Models;

namespace TicketShield.Application.Features.Events.Commands.CancelEvent;

/// <summary>
/// BR-L06: the organizer cancelled the event (organizer webhook) or an admin records the cancellation.
/// Who may send it is checked by the endpoint (admin role, or the organizer webhook secret).
/// </summary>
public class CancelEventCommand : IRequest<ApiResponse<CancelEventResponse>>
{
    public Guid EventId { get; set; }
    public string Reason { get; set; } = string.Empty;
    /// <summary>"admin" or "organizer"; written in the order notes.</summary>
    public string Source { get; set; } = "admin";
}

public class CancelEventResponse
{
    public Guid EventId { get; set; }
    public string EventName { get; set; } = string.Empty;
    public bool WasAlreadyCancelled { get; set; }
    public int UnlistedListings { get; set; }
    public int CancelledHolds { get; set; }
    /// <summary>Paid orders whose money was still held: refunded 100% (simulated refund).</summary>
    public List<CancelledEventOrderDto> RefundedOrders { get; set; } = new();
    /// <summary>
    /// Known limitation: orders whose seller was already paid (or is being paid). The platform no longer
    /// holds that money, so they are listed for the admin to handle by hand.
    /// </summary>
    public List<CancelledEventOrderDto> PaidOutOrders { get; set; } = new();
    /// <summary>Tickets the organizer did not confirm giving back (best effort).</summary>
    public List<string> OrganizerFailures { get; set; } = new();
}

public class CancelledEventOrderDto
{
    public Guid OrderId { get; set; }
    public string? PaymentReference { get; set; }
    public string Status { get; set; } = string.Empty;
    public decimal TotalBuyerPaid { get; set; }
    public decimal NetSellerPayout { get; set; }
    public string? PayoutStatus { get; set; }
    public string BuyerEmail { get; set; } = string.Empty;
    public string SellerEmail { get; set; } = string.Empty;
}
