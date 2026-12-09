using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TravelAgency.Api.Bookings;
using TravelAgency.Core.Data.Entities;

namespace TravelAgency.Tests.Api;

/// <summary>
/// The assistant's tools may only propose a booking change; it happens only when the same user confirms it.
/// These go through the real MCP server and the confirm endpoint.
/// </summary>
public class AssistantActionsTests : IClassFixture<ApiTestHost>
{
    private readonly ApiTestHost host;

    public AssistantActionsTests(ApiTestHost host)
    {
        this.host = host;
        // These tests add pending requests to package 1; give it room so their order does not matter.
        using var db = host.CreateDbContext();
        db.TripPackages.Where(p => p.Id == 1).ExecuteUpdate(s => s.SetProperty(p => p.AvailableSeats, 100));
    }

    [Fact]
    public async Task Proposing_a_booking_changes_nothing_until_the_client_confirms()
    {
        var token = await host.TokenAsync(ApiTestHost.ClientEmail);
        var before = await CountBookingsAsync("client");

        var proposal = await ProposeAsync(token, "propose_booking", new() { ["packageId"] = 1, ["extras"] = new[] { "Insurance" } });

        Assert.Equal("awaiting_user_confirmation", proposal.GetProperty("status").GetString());
        Assert.Contains("660.00 EUR", proposal.GetProperty("summary").GetString());
        Assert.Equal(before, await CountBookingsAsync("client"));

        using var http = host.CreateClient(token);
        var response = await http.PostAsync($"/api/assistant/actions/{Id(proposal)}/confirm", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before + 1, await CountBookingsAsync("client"));
        using var db = host.CreateDbContext();
        var created = await db.Bookings.OrderBy(b => b.Id).LastAsync();
        Assert.Equal(("client", "Pending", 660.0), (created.ClientUsername, created.StatusName, created.TotalPrice));
    }

    [Fact]
    public async Task A_confirmation_id_works_once_and_only_for_its_owner()
    {
        var proposal = await ProposeAsync(await host.TokenAsync(ApiTestHost.ClientEmail), "propose_booking", new() { ["packageId"] = 1 });
        using var other = host.CreateClient(await host.TokenAsync(ApiTestHost.OtherClientEmail));
        using var owner = host.CreateClient(await host.TokenAsync(ApiTestHost.ClientEmail));

        var byOther = await other.PostAsync($"/api/assistant/actions/{Id(proposal)}/confirm", null);
        var byOwner = await owner.PostAsync($"/api/assistant/actions/{Id(proposal)}/confirm", null);
        var replay = await owner.PostAsync($"/api/assistant/actions/{Id(proposal)}/confirm", null);

        Assert.Equal(HttpStatusCode.NotFound, byOther.StatusCode);
        Assert.Equal(HttpStatusCode.OK, byOwner.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, replay.StatusCode);
    }

    [Fact]
    public async Task A_dismissed_proposal_cannot_be_confirmed()
    {
        var token = await host.TokenAsync(ApiTestHost.ClientEmail);
        var proposal = await ProposeAsync(token, "propose_booking", new() { ["packageId"] = 1 });
        using var http = host.CreateClient(token);

        await http.DeleteAsync($"/api/assistant/actions/{Id(proposal)}");
        var response = await http.PostAsync($"/api/assistant/actions/{Id(proposal)}/confirm", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Agent_approval_runs_only_after_confirmation_and_takes_a_seat()
    {
        var bookingId = await AddPendingBookingAsync("other");
        var token = await host.TokenAsync(ApiTestHost.AgentEmail);
        var seatsBefore = await SeatsAsync(1);

        var proposal = await ProposeAsync(token, "propose_approve_booking", new() { ["bookingId"] = bookingId });
        Assert.Equal("Pending", await StatusAsync(bookingId));

        using var http = host.CreateClient(token);
        var response = await http.PostAsync($"/api/assistant/actions/{Id(proposal)}/confirm", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Confirmed", await StatusAsync(bookingId));
        Assert.Equal(seatsBefore - 1, await SeatsAsync(1));
    }

    [Fact]
    public async Task Rules_are_checked_again_at_confirmation()
    {
        var bookingId = await AddPendingBookingAsync("other");
        var token = await host.TokenAsync(ApiTestHost.AgentEmail);
        var proposal = await ProposeAsync(token, "propose_reject_booking", new() { ["bookingId"] = bookingId });

        // The booking is handled elsewhere (e.g. in the desktop app) before the agent confirms.
        using (var db = host.CreateDbContext())
        {
            await db.Bookings.Where(b => b.Id == bookingId).ExecuteUpdateAsync(s => s.SetProperty(b => b.StatusName, "Confirmed"));
        }

        using var http = host.CreateClient(token);
        var response = await http.PostAsync($"/api/assistant/actions/{Id(proposal)}/confirm", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Confirmed", await StatusAsync(bookingId));
    }

    [Fact]
    public async Task Proposals_that_break_the_rules_get_no_confirmation_id()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));

        var draft = await TextAsync(mcp, "propose_booking", new() { ["packageId"] = 2 });
        var foreign = await TextAsync(mcp, "propose_cancel_booking", new() { ["bookingId"] = await AddPendingBookingAsync("other") });

        Assert.Contains("draft", draft);
        Assert.DoesNotContain("confirmationId", draft);
        Assert.Contains("no booking with id", foreign);
        Assert.DoesNotContain("confirmationId", foreign);
    }

    [Fact]
    public async Task Clients_cannot_propose_agent_actions()
    {
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));
        var bookingId = await AddPendingBookingAsync("client");

        bool denied;
        try
        {
            var result = await mcp.CallToolAsync("propose_approve_booking", new Dictionary<string, object?> { ["bookingId"] = bookingId });
            denied = result.IsError == true;
        }
        catch (McpException)
        {
            denied = true;
        }

        Assert.True(denied);
        Assert.Equal("Pending", await StatusAsync(bookingId));
    }

    [Fact]
    public async Task Confirming_requires_sign_in()
    {
        using var http = host.CreateClient();
        var response = await http.PostAsync("/api/assistant/actions/anything/confirm", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---- The proposal store on its own ----

    [Fact]
    public void Proposals_expire()
    {
        var clock = new ManualClock();
        var store = new PendingActions(clock);
        var action = store.Add(User(1, "Client"), PendingActionKind.SubmitBooking, 1, null, "Book");

        clock.Advance(PendingActions.Lifetime + TimeSpan.FromSeconds(1));

        Assert.Null(store.Take(User(1, "Client"), action.Id));
    }

    [Fact]
    public void Proposals_need_the_same_user_and_role()
    {
        var store = new PendingActions(new ManualClock());
        var action = store.Add(User(1, "Agent"), PendingActionKind.ApproveBooking, 7, null, "Approve");

        Assert.Null(store.Find(User(2, "Agent"), action.Id));
        Assert.Null(store.Take(User(1, "Client"), action.Id)); // role changed since the proposal
        Assert.Null(store.Take(User(1, "Agent"), action.Id));  // and the attempt used it up
    }

    [Fact]
    public void Each_user_keeps_a_bounded_number_of_proposals()
    {
        var store = new PendingActions(new ManualClock());
        var ids = Enumerable.Range(0, 15)
            .Select(i => store.Add(User(1, "Client"), PendingActionKind.SubmitBooking, i, null, "Book").Id)
            .ToList();

        Assert.Null(store.Find(User(1, "Client"), ids[0]));
        Assert.NotNull(store.Find(User(1, "Client"), ids[^1]));
        Assert.Equal(10, ids.Count(id => store.Find(User(1, "Client"), id) != null));
    }

    private async Task<JsonElement> ProposeAsync(string token, string tool, Dictionary<string, object?> args)
    {
        await using var mcp = await host.McpAsync(token);
        var text = await TextAsync(mcp, tool, args);
        using var doc = JsonDocument.Parse(text);
        Assert.True(doc.RootElement.TryGetProperty("confirmationId", out _), text);
        return doc.RootElement.Clone();
    }

    private static async Task<string> TextAsync(McpClient mcp, string tool, Dictionary<string, object?> args)
    {
        var result = await mcp.CallToolAsync(tool, args);
        Assert.NotEqual(true, result.IsError);
        return string.Join("", result.Content.OfType<TextContentBlock>().Select(t => t.Text));
    }

    private static string Id(JsonElement proposal) => proposal.GetProperty("confirmationId").GetString()!;

    private async Task<int> AddPendingBookingAsync(string client)
    {
        using var db = host.CreateDbContext();
        var booking = new BookingEntity
        {
            TripPackageId = 1, TripPackageName = "Santorini Sunset", ClientUsername = client, StatusName = "Pending",
            BasePrice = 640, TotalPrice = 640, BookingDate = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        return booking.Id;
    }

    private async Task<int> CountBookingsAsync(string client)
    {
        using var db = host.CreateDbContext();
        return await db.Bookings.CountAsync(b => b.ClientUsername == client);
    }

    private async Task<string> StatusAsync(int bookingId)
    {
        using var db = host.CreateDbContext();
        return (await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == bookingId)).StatusName;
    }

    private async Task<int> SeatsAsync(int packageId)
    {
        using var db = host.CreateDbContext();
        return (await db.TripPackages.AsNoTracking().SingleAsync(p => p.Id == packageId)).AvailableSeats;
    }

    private static ClaimsPrincipal User(int id, string role) => new(new ClaimsIdentity(
    [
        new Claim("sub", id.ToString()),
        new Claim("unique_name", "user" + id),
        new Claim("role", role)
    ], "test"));

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
