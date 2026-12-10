using System.Collections.Concurrent;
using TravelAgency.Api.Payments;

namespace TravelAgency.Tests.Api;

/// <summary>An in-memory stand-in for Stripe Checkout.</summary>
public sealed class FakePaymentGateway : IPaymentGateway
{
    private readonly ConcurrentDictionary<string, CheckoutSessionInfo> _sessions = new();

    public bool IsConfigured => true;
    public CheckoutRequest? LastRequest { get; private set; }

    public Task<CheckoutSessionInfo> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct)
    {
        LastRequest = request;
        var id = "cs_test_" + Guid.NewGuid().ToString("N");
        var session = new CheckoutSessionInfo(id, "https://checkout.test/" + id, IsPaid: false, IsOpen: true,
            request.AmountCents, "eur", request.BookingId);
        _sessions[id] = session;
        return Task.FromResult(session);
    }

    public Task<CheckoutSessionInfo> GetCheckoutAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult(_sessions.TryGetValue(sessionId, out var s)
            ? s
            : new CheckoutSessionInfo(sessionId, null, false, false, null, null, null));

    public Task ExpireCheckoutAsync(string sessionId, CancellationToken ct)
    {
        _sessions.AddOrUpdate(sessionId, _ => throw new InvalidOperationException(), (_, s) => s with { IsOpen = false });
        return Task.CompletedTask;
    }

    public List<int> RefundedBookings { get; } = [];
    public bool FailRefunds { get; set; }

    public Task RefundCheckoutAsync(string sessionId, int bookingId, CancellationToken ct)
    {
        if (FailRefunds)
            throw new Stripe.StripeException("Refund declined (test).");
        if (!_sessions.TryGetValue(sessionId, out var s) || !s.IsPaid)
            throw new InvalidOperationException("Nothing to refund.");
        lock (RefundedBookings)
            if (!RefundedBookings.Contains(bookingId))
                RefundedBookings.Add(bookingId);
        return Task.CompletedTask;
    }

    /// <summary>Simulates the client completing the payment, optionally with a different amount.</summary>
    public void Pay(string sessionId, long? amountCents = null) =>
        _sessions.AddOrUpdate(sessionId, _ => throw new InvalidOperationException(),
            (_, s) => s with { IsPaid = true, IsOpen = false, AmountTotal = amountCents ?? s.AmountTotal });

    public bool IsOpen(string sessionId) => _sessions.TryGetValue(sessionId, out var s) && s.IsOpen;
}
