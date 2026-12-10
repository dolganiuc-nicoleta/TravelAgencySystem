using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using TravelAgency.Core.Data;

namespace TravelAgency.Api.Notifications;

/// <summary>A booking as it is now in the database, plus the status it had before the change.</summary>
public sealed record BookingChangeMessage(
    int BookingId,
    int PackageId,
    string PackageName,
    string ClientUsername,
    string OldStatus,
    string Status,
    string PaymentStatus,
    IReadOnlyList<string> Extras,
    double BasePrice,
    double TotalPrice,
    DateTime BookingDate);

/// <summary>Announces that a booking changed. Never throws: a missed notification must not undo a booking change.</summary>
public interface IBookingEvents
{
    Task PublishAsync(int bookingId, string oldStatus, CancellationToken ct = default);
}

/// <summary>
/// Reads the booking back from the database and sends it to its client and to the agents, so what people see
/// is always the stored state, whoever made the change.
/// </summary>
public sealed class HubBookingEvents(
    IDbContextFactory<TravelAgencyDbContext> dbFactory,
    IHubContext<BookingHub> hub,
    ILogger<HubBookingEvents> logger) : IBookingEvents
{
    public async Task PublishAsync(int bookingId, string oldStatus, CancellationToken ct = default)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var b = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == bookingId, ct);
            if (b == null)
                return;

            var message = new BookingChangeMessage(
                b.Id, b.TripPackageId, b.TripPackageName, b.ClientUsername, oldStatus ?? "", b.StatusName,
                string.IsNullOrWhiteSpace(b.PaymentStatus) ? "Unpaid" : b.PaymentStatus,
                b.SelectedExtras.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                b.BasePrice, b.TotalPrice, DateTime.SpecifyKind(b.BookingDate, DateTimeKind.Utc));

            await hub.Clients.Groups(BookingHub.ClientGroup(b.ClientUsername), BookingHub.AgentsGroup)
                .SendAsync(BookingHub.ChangedMethod, message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not announce the change to booking {Booking}", bookingId);
        }
    }
}

public sealed class NoBookingEvents : IBookingEvents
{
    public static readonly NoBookingEvents Instance = new();
    public Task PublishAsync(int bookingId, string oldStatus, CancellationToken ct = default) => Task.CompletedTask;
}
