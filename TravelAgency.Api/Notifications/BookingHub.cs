using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using TravelAgency.Api.Auth;

namespace TravelAgency.Api.Notifications;

/// <summary>
/// Pushes booking changes to the desktop app as they happen. Listen-only: the server decides who gets what.
/// A client is only ever in their own group; agents share one group.
/// </summary>
[Authorize(Roles = ApiAuth.AssistantRoles)]
public sealed class BookingHub : Hub
{
    public const string Path = "/hubs/bookings";
    public const string ChangedMethod = "BookingChanged";
    public const string AgentsGroup = "agents";

    public static string ClientGroup(string username) => "client:" + username;

    public override async Task OnConnectedAsync()
    {
        var user = Context.User!;
        var group = user.GetRole() == "Agent" ? AgentsGroup : ClientGroup(user.GetUsername());
        await Groups.AddToGroupAsync(Context.ConnectionId, group);
        await base.OnConnectedAsync();
    }
}
