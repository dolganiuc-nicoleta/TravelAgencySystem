using System.Net;
using Stripe;
using TravelAgency.Api.Auth;

namespace TravelAgency.Api.Payments;

public static class PaymentEndpoints
{
    public static void MapPaymentEndpoints(this WebApplication app)
    {
        var payments = app.MapGroup("/api/payments").RequireAuthorization(p => p.RequireRole("Client"));

        payments.MapGet("/status", (BookingPayments pay) => Results.Ok(new { configured = pay.IsConfigured }));

        // Opens a Stripe Checkout page for one of the client's confirmed bookings; the app opens the returned URL.
        payments.MapPost("/bookings/{id:int}/checkout", async (int id, HttpContext http, BookingPayments pay, CancellationToken ct) =>
        {
            try
            {
                var result = await pay.StartCheckoutAsync(http.User.GetUsername(), id, dryRun: false, ct);
                return result.Success
                    ? Results.Ok(new { checkoutUrl = result.CheckoutUrl, summary = result.Summary })
                    : Results.Conflict(new { error = result.Message });
            }
            catch (StripeException ex)
            {
                app.Logger.LogError(ex, "Stripe checkout failed for booking {Booking}", id);
                return Results.Json(new { error = "The payment service is unavailable right now. Please try again." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // The app calls this when the client comes back from the payment page.
        payments.MapPost("/bookings/{id:int}/refresh", async (int id, HttpContext http, BookingPayments pay, CancellationToken ct) =>
        {
            try
            {
                var status = await pay.RefreshAsync(http.User.GetUsername(), id, ct);
                return status == null ? Results.NotFound() : Results.Ok(new { paymentStatus = status });
            }
            catch (StripeException ex)
            {
                app.Logger.LogError(ex, "Stripe refresh failed for booking {Booking}", id);
                return Results.Json(new { error = "The payment service is unavailable right now." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // Agents cancel a paid booking with a full refund (the desktop app's "Cancel & refund").
        app.MapPost("/api/payments/bookings/{id:int}/refund", async (int id, BookingPayments pay, CancellationToken ct) =>
            await RefundAsync(app, pay, id, ct))
            .RequireAuthorization(p => p.RequireRole("Agent"))
            .RequireRateLimiting("assistant");

        // Stripe sends the browser here after payment. The session id alone proves nothing:
        // the payment is checked with Stripe before anything is recorded.
        app.MapGet("/payments/success", async (string? session_id, BookingPayments pay, CancellationToken ct) =>
        {
            var paid = false;
            if (!string.IsNullOrWhiteSpace(session_id) && session_id.Length <= 255 && pay.IsConfigured)
            {
                try
                {
                    paid = await pay.RecordSessionAsync(session_id, ct);
                }
                catch (StripeException ex)
                {
                    app.Logger.LogWarning(ex, "Could not verify Stripe session on the success page");
                }
            }
            return Page(paid
                ? ("Plata a fost înregistrată", "Mulțumim! Rezervarea ta este plătită. Te poți întoarce în aplicație.")
                : ("Verificăm plata", "Nu am putut confirma încă plata. Întoarce-te în aplicație; statusul se actualizează în câteva momente."));
        });

        app.MapGet("/payments/cancelled", () =>
            Page(("Plata a fost anulată", "Nu s-a efectuat nicio plată. Poți încerca din nou din aplicație.")));

        // Optional: with Stripe:WebhookSecret set, Stripe also reports payments here, even if the browser never comes back.
        app.MapPost("/api/payments/stripe-webhook", async (HttpRequest request, IConfiguration config, BookingPayments pay, CancellationToken ct) =>
        {
            var secret = config["Stripe:WebhookSecret"] ?? Environment.GetEnvironmentVariable("STRIPE_WEBHOOK_SECRET");
            if (string.IsNullOrWhiteSpace(secret))
                return Results.NotFound();

            using var reader = new StreamReader(request.Body);
            var json = await reader.ReadToEndAsync(ct);
            Event stripeEvent;
            try
            {
                stripeEvent = EventUtility.ConstructEvent(json, request.Headers["Stripe-Signature"], secret, throwOnApiVersionMismatch: false);
            }
            catch (StripeException)
            {
                return Results.BadRequest();
            }

            if (stripeEvent.Type is "checkout.session.completed" or "checkout.session.async_payment_succeeded" &&
                stripeEvent.Data.Object is Stripe.Checkout.Session session)
            {
                await pay.RecordSessionAsync(session.Id, ct); // re-reads the session from Stripe
            }
            return Results.Ok();
        });
    }

    /// <summary>Shared by the refund endpoint and the assistant's confirmed refund.</summary>
    public static async Task<IResult> RefundAsync(WebApplication app, BookingPayments pay, int bookingId, CancellationToken ct)
    {
        try
        {
            var result = await pay.RefundAndCancelAsync(bookingId, dryRun: false, ct);
            return result.Success
                ? Results.Ok(new { message = result.Message, bookingId, summary = result.Summary })
                : Results.Conflict(new { error = result.Message });
        }
        catch (StripeException ex)
        {
            app.Logger.LogError(ex, "Stripe refund failed for booking {Booking}", bookingId);
            return Results.Json(new { error = "Stripe did not accept the refund, so the booking was not cancelled. Please try again." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static IResult Page((string Title, string Message) text)
    {
        var title = WebUtility.HtmlEncode(text.Title);
        var message = WebUtility.HtmlEncode(text.Message);
        var html = $$"""
            <!doctype html>
            <html lang="ro"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>{{title}}</title>
            <style>
              body { font-family: system-ui, "Segoe UI", Roboto, Arial, sans-serif; background:#F1F5F9; color:#0F172A; padding:40px 16px; }
              .card { max-width:480px; margin:0 auto; background:#fff; border:1px solid #E2E8F0; border-radius:16px; padding:28px; }
              h1 { margin:0 0 10px; font-size:22px; color:#1F5E6B; }
              p { margin:0; line-height:1.5; color:#334155; }
            </style></head>
            <body><div class="card"><h1>{{title}}</h1><p>{{message}}</p></div></body></html>
            """;
        return Results.Content(html, "text/html; charset=utf-8");
    }
}
