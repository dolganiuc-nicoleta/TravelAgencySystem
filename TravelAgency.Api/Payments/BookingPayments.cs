using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TravelAgency.Api.Notifications;
using TravelAgency.Core.Data;
using TravelAgency.Core.Data.Mappers;

namespace TravelAgency.Api.Payments;

public sealed record PaymentResult(bool Success, string Message, string? CheckoutUrl = null, string? Summary = null)
{
    public static PaymentResult Fail(string message) => new(false, message);
}

/// <summary>
/// Paying for a booking. A client pays only for their own booking, only once an agent has confirmed it,
/// and the amount is always the booking's total from the database. A booking is marked paid only when
/// Stripe itself reports the session as paid for that booking and that amount.
/// </summary>
public sealed class BookingPayments(
    IDbContextFactory<TravelAgencyDbContext> dbFactory,
    IPaymentGateway gateway,
    IConfiguration config,
    ILogger<BookingPayments> logger,
    IBookingEvents? events = null)
{
    public const string Unpaid = "Unpaid";
    public const string Paid = "Paid";
    public const string Refunded = "Refunded";

    public bool IsConfigured => gateway.IsConfigured;

    private string PublicBaseUrl => (config["Payments:PublicBaseUrl"] ?? "http://localhost:5280").TrimEnd('/');

    /// <summary>Opens a Stripe Checkout page for the booking (or, with <paramref name="dryRun"/>, only checks it can be paid).</summary>
    public async Task<PaymentResult> StartCheckoutAsync(string clientUsername, int bookingId, bool dryRun, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var booking = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (booking == null || booking.ClientUsername != clientUsername)
            return PaymentResult.Fail($"You have no booking with id {bookingId}.");
        if (booking.PaymentStatus == Paid)
            return PaymentResult.Fail("This booking is already paid.");
        if (booking.StatusName != "Confirmed")
            return PaymentResult.Fail(booking.StatusName == "Pending"
                ? "This booking is still waiting for an agent's approval. You can pay once it is confirmed."
                : $"This booking is {booking.StatusName} and cannot be paid.");

        var amountCents = ToCents(booking.TotalPrice);
        if (amountCents <= 0)
            return PaymentResult.Fail("This booking has no amount to pay.");
        if (!gateway.IsConfigured)
            return PaymentResult.Fail("Online payments are not set up on the server yet.");

        var summary = string.Create(CultureInfo.InvariantCulture,
            $"Pay {booking.TotalPrice:0.00} EUR for booking #{booking.Id} (\"{booking.TripPackageName}\")");
        if (dryRun)
            return new PaymentResult(true, "Ready to pay.", Summary: summary);

        // Only one checkout page per booking may be open, so it cannot be paid twice.
        if (!string.IsNullOrEmpty(booking.StripeCheckoutSessionId))
        {
            var previous = await gateway.GetCheckoutAsync(booking.StripeCheckoutSessionId, ct);
            if (await RecordIfPaidAsync(previous, ct))
                return PaymentResult.Fail("This booking is already paid.");
            if (previous.IsOpen)
                await gateway.ExpireCheckoutAsync(previous.Id, ct);
        }

        var email = await db.Users.AsNoTracking()
            .Where(u => u.Username == clientUsername).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var session = await gateway.CreateCheckoutAsync(new CheckoutRequest(
            booking.Id, clientUsername, email, booking.TripPackageName, amountCents,
            SuccessUrl: PublicBaseUrl + "/payments/success?session_id={CHECKOUT_SESSION_ID}",
            CancelUrl: PublicBaseUrl + "/payments/cancelled"), ct);

        await db.Bookings.Where(b => b.Id == booking.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.StripeCheckoutSessionId, session.Id), ct);

        return new PaymentResult(true, "Checkout opened.", session.Url, summary);
    }

    /// <summary>Asks Stripe about the booking's latest checkout and records the payment if it went through.</summary>
    public async Task<string?> RefreshAsync(string clientUsername, int bookingId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var booking = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (booking == null || booking.ClientUsername != clientUsername)
            return null;

        if (booking.PaymentStatus != Paid && !string.IsNullOrEmpty(booking.StripeCheckoutSessionId) && gateway.IsConfigured)
        {
            var session = await gateway.GetCheckoutAsync(booking.StripeCheckoutSessionId, ct);
            if (await RecordIfPaidAsync(session, ct))
                return Paid;
        }
        return booking.PaymentStatus;
    }

    /// <summary>
    /// An agent cancels a paid booking: the full amount goes back to the client's card through Stripe, then the
    /// booking is cancelled (state machine) and its seat freed. The refund comes first, so a booking is never shown
    /// as refunded unless Stripe accepted the refund; retrying after a failure cannot refund twice.
    /// </summary>
    public async Task<PaymentResult> RefundAndCancelAsync(int bookingId, bool dryRun, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (entity == null)
            return PaymentResult.Fail($"No booking with id {bookingId}.");
        if (entity.PaymentStatus != Paid || string.IsNullOrEmpty(entity.StripeCheckoutSessionId))
            return PaymentResult.Fail(entity.PaymentStatus == Refunded
                ? "This booking was already refunded."
                : "This booking has not been paid, so there is nothing to refund.");

        var booking = BookingMapper.FromEntity(entity);
        try
        {
            booking.CancelBooking(); // Confirmed -> Cancelled; anything else is refused by the state machine
        }
        catch (InvalidOperationException ex)
        {
            return PaymentResult.Fail(ex.Message);
        }
        if (!gateway.IsConfigured)
            return PaymentResult.Fail("Online payments are not set up on the server.");

        var summary = string.Create(CultureInfo.InvariantCulture,
            $"Cancel booking #{entity.Id} ({entity.ClientUsername}, \"{entity.TripPackageName}\") and refund {entity.TotalPrice:0.00} EUR");
        if (dryRun)
            return new PaymentResult(true, "Ready to refund.", Summary: summary);

        await gateway.RefundCheckoutAsync(entity.StripeCheckoutSessionId, entity.Id, ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var updated = await db.Bookings
            .Where(b => b.Id == entity.Id && b.StatusName == "Confirmed" && b.PaymentStatus == Paid)
            .ExecuteUpdateAsync(s => s
                .SetProperty(b => b.StatusName, booking.StatusName)
                .SetProperty(b => b.PaymentStatus, Refunded), ct);
        if (updated == 0)
            return PaymentResult.Fail("This booking was changed in the meantime. Please check it again.");

        // A confirmed booking held a seat; give it back.
        await db.TripPackages.Where(p => p.Id == entity.TripPackageId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.AvailableSeats, p => p.AvailableSeats + 1), ct);
        await tx.CommitAsync(ct);

        logger.LogInformation("Booking {Booking} cancelled and refunded", entity.Id);
        if (events != null)
            await events.PublishAsync(entity.Id, entity.StatusName, ct);
        return new PaymentResult(true, "Booking cancelled and the payment refunded to the client's card.", Summary: summary);
    }

    /// <summary>Records a payment from a session id Stripe sent back (success page or webhook).</summary>
    public async Task<bool> RecordSessionAsync(string sessionId, CancellationToken ct = default) =>
        await RecordIfPaidAsync(await gateway.GetCheckoutAsync(sessionId, ct), ct);

    private async Task<bool> RecordIfPaidAsync(CheckoutSessionInfo session, CancellationToken ct)
    {
        if (!session.IsPaid || session.BookingId is not { } bookingId)
            return false;

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var booking = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (booking == null)
            return false;
        if (booking.PaymentStatus == Paid)
            return true;

        if (session.AmountTotal != ToCents(booking.TotalPrice) || !string.Equals(session.Currency, "eur", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("Stripe session {Session} paid {Amount} {Currency}, which does not match booking {Booking}",
                session.Id, session.AmountTotal, session.Currency, bookingId);
            return false;
        }

        await db.Bookings.Where(b => b.Id == bookingId && b.PaymentStatus != Paid)
            .ExecuteUpdateAsync(s => s
                .SetProperty(b => b.PaymentStatus, Paid)
                .SetProperty(b => b.PaidAtUtc, DateTime.UtcNow)
                .SetProperty(b => b.StripeCheckoutSessionId, session.Id), ct);
        logger.LogInformation("Booking {Booking} paid through Stripe session {Session}", bookingId, session.Id);
        if (events != null)
            await events.PublishAsync(bookingId, booking.StatusName, ct);
        return true;
    }

    private static long ToCents(double eur) => (long)Math.Round(eur * 100, MidpointRounding.AwayFromZero);
}
