using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TravelAgency.Api.Payments;
using TravelAgency.Core.Data.Entities;

namespace TravelAgency.Tests.Api;

/// <summary>Agents cancelling paid bookings: the money goes back first, then the booking is cancelled and the seat freed.</summary>
public class RefundTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task Cancel_and_refund_returns_the_money_cancels_and_frees_the_seat()
    {
        var bookingId = await AddPaidBookingAsync();
        var seatsBefore = await SeatsAsync();

        var response = await RefundAsync(ApiTestHost.AgentEmail, bookingId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(bookingId, host.Payments.RefundedBookings);
        var booking = await BookingAsync(bookingId);
        Assert.Equal(("Cancelled", "Refunded"), (booking.StatusName, booking.PaymentStatus));
        Assert.Equal(seatsBefore + 1, await SeatsAsync());
    }

    [Fact]
    public async Task A_refund_happens_once()
    {
        var bookingId = await AddPaidBookingAsync();
        await RefundAsync(ApiTestHost.AgentEmail, bookingId);
        var seats = await SeatsAsync();

        var again = await RefundAsync(ApiTestHost.AgentEmail, bookingId);

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("already refunded", await again.Content.ReadAsStringAsync());
        Assert.Equal(seats, await SeatsAsync());
    }

    [Fact]
    public async Task Unpaid_bookings_have_nothing_to_refund()
    {
        var bookingId = await AddBookingAsync("Confirmed");

        var response = await RefundAsync(ApiTestHost.AgentEmail, bookingId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Confirmed", (await BookingAsync(bookingId)).StatusName);
    }

    [Fact]
    public async Task If_Stripe_refuses_the_refund_the_booking_stays_as_it_was()
    {
        var bookingId = await AddPaidBookingAsync();
        host.Payments.FailRefunds = true;
        try
        {
            var response = await RefundAsync(ApiTestHost.AgentEmail, bookingId);

            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            var booking = await BookingAsync(bookingId);
            Assert.Equal(("Confirmed", "Paid"), (booking.StatusName, booking.PaymentStatus));
        }
        finally
        {
            host.Payments.FailRefunds = false;
        }
    }

    [Fact]
    public async Task Clients_cannot_refund()
    {
        var bookingId = await AddPaidBookingAsync();

        var response = await RefundAsync(ApiTestHost.ClientEmail, bookingId);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("Paid", (await BookingAsync(bookingId)).PaymentStatus);
    }

    [Fact]
    public async Task The_assistant_can_prepare_a_refund_that_runs_only_when_confirmed()
    {
        var bookingId = await AddPaidBookingAsync();
        var token = await host.TokenAsync(ApiTestHost.AgentEmail);

        await using var mcp = await host.McpAsync(token);
        var proposal = await CallAsync(mcp, "propose_refund_booking", new() { ["bookingId"] = bookingId });
        Assert.Equal("Paid", (await BookingAsync(bookingId)).PaymentStatus);

        using var http = host.CreateClient(token);
        var response = await http.PostAsync($"/api/assistant/actions/{proposal.GetProperty("confirmationId").GetString()}/confirm", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Refunded", (await BookingAsync(bookingId)).PaymentStatus);
    }

    [Fact]
    public async Task Agents_see_who_has_paid()
    {
        var paidId = await AddPaidBookingAsync();
        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.AgentEmail));

        var list = await CallAsync(mcp, "list_bookings", new() { ["payment"] = "paid" });
        var overview = await CallAsync(mcp, "get_agency_overview", new());

        var ids = list.GetProperty("bookings").EnumerateArray().Select(b => b.GetProperty("booking").GetProperty("bookingId").GetInt32());
        Assert.Contains(paidId, ids);
        Assert.All(list.GetProperty("bookings").EnumerateArray(),
            b => Assert.Equal("Paid", b.GetProperty("booking").GetProperty("payment").GetString()));
        Assert.True(overview.GetProperty("payments").GetProperty("paid").GetProperty("count").GetInt32() >= 1);
    }

    private async Task<HttpResponseMessage> RefundAsync(string email, int bookingId)
    {
        using var http = host.CreateClient(await host.TokenAsync(email));
        return await http.PostAsync($"/api/payments/bookings/{bookingId}/refund", null);
    }

    private async Task<int> AddPaidBookingAsync()
    {
        var bookingId = await AddBookingAsync("Confirmed");
        var payments = host.Services.GetRequiredService<BookingPayments>();
        await payments.StartCheckoutAsync("client", bookingId, dryRun: false);
        var sessionId = (await BookingAsync(bookingId)).StripeCheckoutSessionId!;
        host.Payments.Pay(sessionId);
        Assert.True(await payments.RecordSessionAsync(sessionId));
        return bookingId;
    }

    private async Task<int> AddBookingAsync(string status)
    {
        using var db = host.CreateDbContext();
        var booking = new BookingEntity
        {
            TripPackageId = 1, TripPackageName = "Santorini Sunset", ClientUsername = "client", StatusName = status,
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

    private async Task<int> SeatsAsync()
    {
        using var db = host.CreateDbContext();
        return (await db.TripPackages.AsNoTracking().SingleAsync(p => p.Id == 1)).AvailableSeats;
    }

    private static async Task<JsonElement> CallAsync(McpClient mcp, string tool, Dictionary<string, object?> args)
    {
        var result = await mcp.CallToolAsync(tool, args);
        Assert.NotEqual(true, result.IsError);
        using var doc = JsonDocument.Parse(string.Join("", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        return doc.RootElement.Clone();
    }
}
