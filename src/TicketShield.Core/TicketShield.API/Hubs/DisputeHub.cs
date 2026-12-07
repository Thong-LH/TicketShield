using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace TicketShield.API.Hubs;

[Authorize(Roles = "Admin,Cskh,Moderator")]
public sealed class DisputeHub : Hub
{
    public const string StaffGroup = "dispute-staff";

    public override async Task OnConnectedAsync()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, StaffGroup);
        await base.OnConnectedAsync();
    }
}
