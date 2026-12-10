using Microsoft.EntityFrameworkCore;
using TravelAgency.Api.Auth;
using TravelAgency.Core.Data;

namespace TravelAgency.Api.Notifications;

public sealed record AnnounceRequest(string? OldStatus);

public static class NotificationEndpoints
{
    public static void MapNotificationEndpoints(this WebApplication app)
    {
        app.MapHub<BookingHub>(BookingHub.Path);

        // The desktop app writes some booking changes straight to the database (an agent approving in the
        // Bookings screen, a client sending a request). It reports them here so others hear about them too.
        // Only the booking id is taken from the caller; what gets sent out is read from the database.
        app.MapPost("/api/bookings/{id:int}/announce", async (
            int id, AnnounceRequest? body, HttpContext http,
            IDbContextFactory<TravelAgencyDbContext> dbFactory, IBookingEvents events, CancellationToken ct) =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var owner = await db.Bookings.AsNoTracking().Where(b => b.Id == id).Select(b => b.ClientUsername).FirstOrDefaultAsync(ct);
            var user = http.User;
            if (owner == null || (user.GetRole() != "Agent" && owner != user.GetUsername()))
                return Results.NotFound();

            var oldStatus = (body?.OldStatus ?? "").Trim();
            if (oldStatus.Length > 16)
                oldStatus = "";
            await events.PublishAsync(id, oldStatus, ct);
            return Results.Accepted();
        })
        .RequireAuthorization(p => p.RequireRole("Client", "Agent"))
        .RequireRateLimiting("assistant");
    }
}
