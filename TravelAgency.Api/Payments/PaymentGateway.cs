using Stripe;
using Stripe.Checkout;

namespace TravelAgency.Api.Payments;

public sealed record CheckoutRequest(
    int BookingId, string ClientUsername, string? ClientEmail, string Description, long AmountCents,
    string SuccessUrl, string CancelUrl);

/// <summary>What the payment provider says about a checkout session. Only this is trusted as proof of payment.</summary>
public sealed record CheckoutSessionInfo(
    string Id, string? Url, bool IsPaid, bool IsOpen, long? AmountTotal, string? Currency, int? BookingId);

/// <summary>The payment provider, behind an interface so tests can run without Stripe.</summary>
public interface IPaymentGateway
{
    bool IsConfigured { get; }
    Task<CheckoutSessionInfo> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct);
    Task<CheckoutSessionInfo> GetCheckoutAsync(string sessionId, CancellationToken ct);
    Task ExpireCheckoutAsync(string sessionId, CancellationToken ct);

    /// <summary>Refunds the full payment of a paid checkout. Safe to retry: the same booking is never refunded twice.</summary>
    Task RefundCheckoutAsync(string sessionId, int bookingId, CancellationToken ct);
}

/// <summary>
/// Stripe Checkout: the client pays on Stripe's own page, so card details never reach this app.
/// The secret key comes from configuration (<c>Stripe:SecretKey</c> or <c>STRIPE_SECRET_KEY</c>) and stays on the server.
/// </summary>
public sealed class StripePaymentGateway : IPaymentGateway
{
    private const string BookingIdKey = "bookingId";
    private readonly StripeClient? _client;
    private readonly SessionService? _sessions;

    public StripePaymentGateway(IConfiguration config)
    {
        var key = config["Stripe:SecretKey"];
        if (string.IsNullOrWhiteSpace(key))
            key = Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY");
        if (!string.IsNullOrWhiteSpace(key))
        {
            _client = new StripeClient(key);
            _sessions = new SessionService(_client);
        }
    }

    public bool IsConfigured => _sessions != null;

    private SessionService Sessions =>
        _sessions ?? throw new InvalidOperationException("Stripe is not configured (missing Stripe:SecretKey).");

    public async Task<CheckoutSessionInfo> CreateCheckoutAsync(CheckoutRequest request, CancellationToken ct)
    {
        var bookingId = request.BookingId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var session = await Sessions.CreateAsync(new SessionCreateOptions
        {
            Mode = "payment",
            ClientReferenceId = bookingId,
            CustomerEmail = string.IsNullOrWhiteSpace(request.ClientEmail) ? null : request.ClientEmail,
            LineItems =
            [
                new SessionLineItemOptions
                {
                    Quantity = 1,
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = "eur",
                        UnitAmount = request.AmountCents,
                        ProductData = new SessionLineItemPriceDataProductDataOptions
                        {
                            Name = request.Description,
                            Description = $"Booking #{bookingId} for {request.ClientUsername}"
                        }
                    }
                }
            ],
            Metadata = new Dictionary<string, string> { [BookingIdKey] = bookingId },
            PaymentIntentData = new SessionPaymentIntentDataOptions
            {
                Metadata = new Dictionary<string, string> { [BookingIdKey] = bookingId }
            },
            SuccessUrl = request.SuccessUrl,
            CancelUrl = request.CancelUrl,
            ExpiresAt = DateTime.UtcNow.AddMinutes(30)
        }, cancellationToken: ct);
        return ToInfo(session);
    }

    public async Task<CheckoutSessionInfo> GetCheckoutAsync(string sessionId, CancellationToken ct) =>
        ToInfo(await Sessions.GetAsync(sessionId, cancellationToken: ct));

    public Task ExpireCheckoutAsync(string sessionId, CancellationToken ct) =>
        Sessions.ExpireAsync(sessionId, cancellationToken: ct);

    public async Task RefundCheckoutAsync(string sessionId, int bookingId, CancellationToken ct)
    {
        var session = await Sessions.GetAsync(sessionId, cancellationToken: ct);
        if (string.IsNullOrEmpty(session.PaymentIntentId))
            throw new InvalidOperationException("This checkout has no payment to refund.");

        // The idempotency key makes a retried request (timeout, double click) return the first refund.
        await new RefundService(_client).CreateAsync(new RefundCreateOptions
        {
            PaymentIntent = session.PaymentIntentId,
            Reason = "requested_by_customer",
            Metadata = new Dictionary<string, string> { [BookingIdKey] = bookingId.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        }, new RequestOptions { IdempotencyKey = $"refund-booking-{bookingId}-{session.PaymentIntentId}" }, ct);
    }

    private static CheckoutSessionInfo ToInfo(Session s) => new(
        s.Id,
        s.Url,
        IsPaid: s.Status == "complete" && s.PaymentStatus == "paid",
        IsOpen: s.Status == "open",
        s.AmountTotal,
        s.Currency,
        s.Metadata != null && s.Metadata.TryGetValue(BookingIdKey, out var id) && int.TryParse(id, out var parsed) ? parsed : null);
}
