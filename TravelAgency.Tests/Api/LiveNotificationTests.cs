using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TravelAgency.Api.Bookings;
using TravelAgency.Api.Notifications;
using TravelAgency.Api.Payments;
using TravelAgency.Core.Data.Entities;

namespace TravelAgency.Tests.Api;

/// <summary>Booking changes reach the right people live: the booking's client and the agents, nobody else.</summary>
public class LiveNotificationTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task An_approval_reaches_the_client_and_the_agents_but_not_other_clients()
    {
        var bookingId = await AddBookingAsync("client", "Pending");
        await using var client = await ListenAsync(ApiTestHost.ClientEmail);
        await using var agent = await ListenAsync(ApiTestHost.AgentEmail);
        await using var other = await ListenAsync(ApiTestHost.OtherClientEmail);

        var result = await host.Services.GetRequiredService<BookingActions>().ApproveAsync(bookingId, dryRun: false);
        Assert.True(result.Success, result.Message);

        var toClient = await client.NextAsync(m => m.BookingId == bookingId);
        await agent.NextAsync(m => m.BookingId == bookingId);
        Assert.Equal(("Pending", "Confirmed"), (toClient.OldStatus, toClient.Status));
        Assert.Equal("client", toClient.ClientUsername);
        Assert.Equal("Santorini Sunset", toClient.PackageName);
        Assert.False(await other.AnyAsync(m => m.BookingId == bookingId));
    }

    [Fact]
    public async Task A_new_request_reaches_the_agents()
    {
        await using var agent = await ListenAsync(ApiTestHost.AgentEmail);

        var result = await host.Services.GetRequiredService<BookingActions>().SubmitAsync("other", 1, null, dryRun: false);

        var message = await agent.NextAsync(m => m.BookingId == result.BookingId);
        Assert.Equal(("", "Pending", "other"), (message.OldStatus, message.Status, message.ClientUsername));
    }

    [Fact]
    public async Task A_payment_reaches_the_client()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed");
        await using var client = await ListenAsync(ApiTestHost.ClientEmail);
        var payments = host.Services.GetRequiredService<BookingPayments>();
        await payments.StartCheckoutAsync("client", bookingId, dryRun: false);
        var sessionId = (await BookingAsync(bookingId)).StripeCheckoutSessionId!;
        host.Payments.Pay(sessionId);

        await payments.RecordSessionAsync(sessionId);

        var message = await client.NextAsync(m => m.BookingId == bookingId);
        Assert.Equal(("Confirmed", "Paid"), (message.Status, message.PaymentStatus));
    }

    [Fact]
    public async Task Changes_made_in_the_desktop_app_are_announced_from_the_database()
    {
        var bookingId = await AddBookingAsync("client", "Pending");
        await using var client = await ListenAsync(ApiTestHost.ClientEmail);

        // The agent's desktop app rejects the request directly in the database, then reports it.
        using (var db = host.CreateDbContext())
            await db.Bookings.Where(b => b.Id == bookingId).ExecuteUpdateAsync(s => s.SetProperty(b => b.StatusName, "Rejected"));
        using var http = host.CreateClient(await host.TokenAsync(ApiTestHost.AgentEmail));
        var response = await http.PostAsJsonAsync($"/api/bookings/{bookingId}/announce", new { oldStatus = "Pending" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var message = await client.NextAsync(m => m.BookingId == bookingId);
        Assert.Equal(("Pending", "Rejected"), (message.OldStatus, message.Status));
    }

    [Fact]
    public async Task Clients_cannot_announce_other_clients_bookings()
    {
        var bookingId = await AddBookingAsync("other", "Pending");
        using var http = host.CreateClient(await host.TokenAsync(ApiTestHost.ClientEmail));

        var response = await http.PostAsJsonAsync($"/api/bookings/{bookingId}/announce", new { oldStatus = "" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task The_hub_requires_sign_in()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() => host.HubAsync(token: null));
    }

    [Fact]
    public async Task Admins_cannot_listen()
    {
        var token = await host.TokenAsync(ApiTestHost.AdminEmail);
        await Assert.ThrowsAsync<HttpRequestException>(() => host.HubAsync(token));
    }

    private async Task<Listener> ListenAsync(string email) =>
        new(await host.HubAsync(await host.TokenAsync(email)));

    private async Task<int> AddBookingAsync(string client, string status)
    {
        using var db = host.CreateDbContext();
        var booking = new BookingEntity
        {
            TripPackageId = 1, TripPackageName = "Santorini Sunset", ClientUsername = client, StatusName = status,
            BasePrice = 640, TotalPrice = 640, BookingDate = DateTime.UtcNow
        };
        db.Bookings.Add(booking);
        await db.SaveChangesAsync();
        return booking.Id;
    }

    private async Task<BookingEntity> BookingAsync(int id)
    {
        using var db = host.CreateDbContext();
        return await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == id);
    }

    /// <summary>Collects what one user's connection receives.</summary>
    private sealed class Listener : IAsyncDisposable
    {
        private readonly HubConnection _connection;
        private readonly Channel<BookingChangeMessage> _received = Channel.CreateUnbounded<BookingChangeMessage>();
        private readonly List<BookingChangeMessage> _seen = [];

        public Listener(HubConnection connection)
        {
            _connection = connection;
            connection.On<BookingChangeMessage>("BookingChanged", m => _received.Writer.TryWrite(m));
        }

        public async Task<BookingChangeMessage> NextAsync(Func<BookingChangeMessage, bool> match)
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (true)
            {
                var message = await _received.Reader.ReadAsync(timeout.Token);
                _seen.Add(message);
                if (match(message))
                    return message;
            }
        }

        /// <summary>Whether anything matching arrived (waits briefly, since delivery is asynchronous).</summary>
        public async Task<bool> AnyAsync(Func<BookingChangeMessage, bool> match)
        {
            await Task.Delay(500);
            while (_received.Reader.TryRead(out var message))
                _seen.Add(message);
            return _seen.Any(match);
        }

        public ValueTask DisposeAsync() => _connection.DisposeAsync();
    }
}
