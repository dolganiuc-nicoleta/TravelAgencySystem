using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Microsoft.EntityFrameworkCore;
using TravelAgency.Core.Data.Entities;

namespace TravelAgency.Tests.Api;

/// <summary>Paying for bookings: who may pay, for what, and when a booking counts as paid.</summary>
public class PaymentTests(ApiTestHost host) : IClassFixture<ApiTestHost>
{
    [Fact]
    public async Task A_confirmed_booking_opens_a_checkout_for_its_exact_total()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed", total: 700.5);

        var (status, body) = await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.StartsWith("https://checkout.test/", body.CheckoutUrl);
        Assert.Equal(70050, host.Payments.LastRequest!.AmountCents);
        Assert.Equal(bookingId, host.Payments.LastRequest.BookingId);
        var booking = await BookingAsync(bookingId);
        Assert.Equal("Unpaid", booking.PaymentStatus); // opening the page is not paying
        Assert.NotNull(booking.StripeCheckoutSessionId);
    }

    [Theory]
    [InlineData("Pending", "waiting for an agent")]
    [InlineData("Rejected", "cannot be paid")]
    [InlineData("Cancelled", "cannot be paid")]
    public async Task Only_confirmed_bookings_can_be_paid(string status, string reason)
    {
        var bookingId = await AddBookingAsync("client", status);

        var (code, body) = await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);

        Assert.Equal(HttpStatusCode.Conflict, code);
        Assert.Contains(reason, body.Error);
    }

    [Fact]
    public async Task Clients_cannot_pay_for_someone_elses_booking()
    {
        var bookingId = await AddBookingAsync("other", "Confirmed");

        var (code, body) = await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);

        Assert.Equal(HttpStatusCode.Conflict, code);
        Assert.Contains("no booking with id", body.Error);
    }

    [Fact]
    public async Task Agents_do_not_use_the_payment_endpoints()
    {
        using var http = host.CreateClient(await host.TokenAsync(ApiTestHost.AgentEmail));
        var response = await http.PostAsync("/api/payments/bookings/1/checkout", null);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_booking_is_paid_only_when_the_provider_says_so()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed");
        await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);
        var sessionId = (await BookingAsync(bookingId)).StripeCheckoutSessionId!;
        using var browser = host.CreateClient();

        // Landing on the success page without paying changes nothing.
        await browser.GetAsync("/payments/success?session_id=" + sessionId);
        Assert.Equal("Unpaid", (await BookingAsync(bookingId)).PaymentStatus);

        host.Payments.Pay(sessionId);
        var page = await browser.GetStringAsync("/payments/success?session_id=" + sessionId);

        var booking = await BookingAsync(bookingId);
        Assert.Equal("Paid", booking.PaymentStatus);
        Assert.NotNull(booking.PaidAtUtc);
        Assert.Contains("Mulțumim", page);
    }

    [Fact]
    public async Task A_paid_booking_cannot_be_paid_again()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed");
        await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);
        host.Payments.Pay((await BookingAsync(bookingId)).StripeCheckoutSessionId!);

        // The app asks for a new checkout before learning about the payment: the old one is checked first.
        var (code, body) = await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);

        Assert.Equal(HttpStatusCode.Conflict, code);
        Assert.Contains("already paid", body.Error);
        Assert.Equal("Paid", (await BookingAsync(bookingId)).PaymentStatus);
    }

    [Fact]
    public async Task Opening_a_new_checkout_closes_the_previous_one()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed");
        await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);
        var first = (await BookingAsync(bookingId)).StripeCheckoutSessionId!;

        await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);

        Assert.False(host.Payments.IsOpen(first));
        Assert.NotEqual(first, (await BookingAsync(bookingId)).StripeCheckoutSessionId);
    }

    [Fact]
    public async Task A_payment_for_the_wrong_amount_is_not_recorded()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed", total: 640);
        await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);
        var sessionId = (await BookingAsync(bookingId)).StripeCheckoutSessionId!;
        host.Payments.Pay(sessionId, amountCents: 100);

        using var browser = host.CreateClient();
        await browser.GetAsync("/payments/success?session_id=" + sessionId);

        Assert.Equal("Unpaid", (await BookingAsync(bookingId)).PaymentStatus);
    }

    [Fact]
    public async Task Refresh_picks_up_a_payment_when_the_browser_never_came_back()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed");
        await CheckoutAsync(ApiTestHost.ClientEmail, bookingId);
        host.Payments.Pay((await BookingAsync(bookingId)).StripeCheckoutSessionId!);

        using var http = host.CreateClient(await host.TokenAsync(ApiTestHost.ClientEmail));
        var response = await http.PostAsync($"/api/payments/bookings/{bookingId}/refresh", null);
        var body = await response.Content.ReadFromJsonAsync<RefreshBody>();

        Assert.Equal("Paid", body!.PaymentStatus);
        Assert.Equal("Paid", (await BookingAsync(bookingId)).PaymentStatus);
    }

    [Fact]
    public async Task The_assistant_can_prepare_a_payment_which_opens_checkout_only_when_confirmed()
    {
        var bookingId = await AddBookingAsync("client", "Confirmed");
        var token = await host.TokenAsync(ApiTestHost.ClientEmail);

        await using var mcp = await host.McpAsync(token);
        var result = await mcp.CallToolAsync("propose_payment", new Dictionary<string, object?> { ["bookingId"] = bookingId });
        using var proposal = JsonDocument.Parse(string.Join("", result.Content.OfType<TextContentBlock>().Select(t => t.Text)));
        var confirmationId = proposal.RootElement.GetProperty("confirmationId").GetString();
        Assert.Null((await BookingAsync(bookingId)).StripeCheckoutSessionId); // proposing opens nothing

        using var http = host.CreateClient(token);
        var response = await http.PostAsync($"/api/assistant/actions/{confirmationId}/confirm", null);
        var body = await response.Content.ReadFromJsonAsync<CheckoutBody>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("https://checkout.test/", body!.CheckoutUrl);
        Assert.Equal("Unpaid", (await BookingAsync(bookingId)).PaymentStatus);
    }

    [Fact]
    public async Task The_assistant_cannot_prepare_a_payment_for_a_pending_booking()
    {
        var bookingId = await AddBookingAsync("client", "Pending");

        await using var mcp = await host.McpAsync(await host.TokenAsync(ApiTestHost.ClientEmail));
        var result = await mcp.CallToolAsync("propose_payment", new Dictionary<string, object?> { ["bookingId"] = bookingId });
        var text = string.Join("", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

        Assert.Contains("waiting for an agent", text);
        Assert.DoesNotContain("confirmationId", text);
    }

    [Fact]
    public async Task The_webhook_is_off_without_a_signing_secret()
    {
        using var http = host.CreateClient();
        var response = await http.PostAsync("/api/payments/stripe-webhook", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<(HttpStatusCode Status, CheckoutBody Body)> CheckoutAsync(string email, int bookingId)
    {
        using var http = host.CreateClient(await host.TokenAsync(email));
        var response = await http.PostAsync($"/api/payments/bookings/{bookingId}/checkout", null);
        var body = await response.Content.ReadFromJsonAsync<CheckoutBody>() ?? new CheckoutBody(null, null);
        return (response.StatusCode, body);
    }

    private async Task<int> AddBookingAsync(string client, string status, double total = 640)
    {
        using var db = host.CreateDbContext();
        var booking = new BookingEntity
        {
            TripPackageId = 1, TripPackageName = "Santorini Sunset", ClientUsername = client, StatusName = status,
            BasePrice = total, TotalPrice = total, BookingDate = DateTime.UtcNow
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

    private sealed record CheckoutBody(string? CheckoutUrl, string? Error);
    private sealed record RefreshBody(string PaymentStatus);
}
