using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace TicketShield.API.Hubs;

[Authorize]
public sealed class SupportHub : Hub
{
    public const string StaffGroup = "support_staff";

    public static string UserGroup(Guid userId) => $"support_user_{userId:D}";

    public override async Task OnConnectedAsync()
    {
        var rawUserId = Context.UserIdentifier
                        ?? Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                        ?? Context.User?.FindFirst("sub")?.Value;

        if (!Guid.TryParse(rawUserId, out var userId) || userId == Guid.Empty)
        {
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));

        if (Context.User?.IsInRole("Admin") == true || Context.User?.IsInRole("Moderator") == true)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, StaffGroup);
        }

        await base.OnConnectedAsync();
    }
}
