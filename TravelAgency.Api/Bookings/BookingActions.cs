using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TravelAgency.Api.Notifications;
using TravelAgency.Core.Data;
using TravelAgency.Core.Data.Entities;
using TravelAgency.Core.Data.Mappers;
using TravelAgency.Core.Models.Booking;
using TravelAgency.Core.Models.Users;
using TravelAgency.Core.Patterns.ChainOfResponsibility;
using TravelAgency.Core.Patterns.Decorator;
using TravelAgency.Core.Services;
using TravelAgency.Core.Validators;

namespace TravelAgency.Api.Bookings;

/// <summary>Outcome of a booking action. <see cref="Summary"/> is a short human-readable description.</summary>
public sealed record BookingActionResult(bool Success, string Message, int? BookingId = null, string? Summary = null)
{
    public static BookingActionResult Fail(string message) => new(false, message);
}

/// <summary>
/// Booking changes made through the API: the same rules the desktop app applies (draft packages are
/// not bookable, pending requests hold a seat, the approval chain, the booking state machine and the
/// seat count on confirmation), written against <see cref="IDbContextFactory{TContext}"/>.
/// Every method can run with <c>dryRun</c> to check an action without changing anything.
/// </summary>
public sealed class BookingActions(IDbContextFactory<TravelAgencyDbContext> dbFactory, IBookingEvents? events = null)
{
    private const string Pending = "Pending";
    private IBookingEvents Events => events ?? NoBookingEvents.Instance;

    /// <summary>The optional extras a client can add, with their price in EUR (from the decorators).</summary>
    public static IReadOnlyList<(string Name, double PriceEur)> Extras { get; } =
        ExtraNames.Select(n => (n, Decorate(new FixedPrice(0), n).GetPrice())).ToList();

    private static string[] ExtraNames => ["Airport Transfer", "Insurance", "Free Cancellation", "Guided Tour"];

    public async Task<BookingActionResult> SubmitAsync(
        string clientUsername, int packageId, IEnumerable<string>? extras, bool dryRun, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var package = await db.TripPackages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == packageId, ct);
        if (package == null || IsDraft(package))
            return BookingActionResult.Fail(package == null
                ? $"No package with id {packageId}."
                : "This package is still a draft and cannot be booked. Please choose another package.");

        var chosen = new List<string>();
        foreach (var raw in extras ?? [])
        {
            var name = ExtraNames.FirstOrDefault(n => string.Equals(n, raw?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (name == null)
                return BookingActionResult.Fail($"Unknown extra \"{raw}\". Available extras: {string.Join(", ", ExtraNames)}.");
            if (!chosen.Contains(name)) chosen.Add(name);
        }

        var pendingCount = await db.Bookings.CountAsync(b => b.TripPackageId == packageId && b.StatusName == Pending, ct);
        if (pendingCount >= package.AvailableSeats)
            return BookingActionResult.Fail("There are no seats left for this package. Please choose another package.");

        var trip = TripPackageMapper.FromEntity(package);
        ITripComponent priced = new BaseTrip(trip);
        foreach (var name in chosen) priced = Decorate(priced, name);

        var booking = new Booking
        {
            BookingDate = DateTime.UtcNow,
            Client = new Client { Username = clientUsername },
            TripPackage = trip,
            SelectedExtras = chosen,
            BasePrice = trip.Price,
            TotalPrice = priced.GetPrice()
        };
        booking.SubmitRequest();

        var validation = new BookingValidator().Validate(booking);
        if (!validation.IsValid)
            return BookingActionResult.Fail(validation.Errors[0].ErrorMessage);

        var summary = $"Book \"{package.Name}\"" +
                      (chosen.Count > 0 ? $" with {string.Join(", ", chosen)}" : "") +
                      FormattableString.Invariant($" for {booking.TotalPrice:0.00} EUR");
        if (dryRun)
            return new BookingActionResult(true, "Ready to submit.", Summary: summary);

        var entity = BookingMapper.ToEntity(booking);
        db.Bookings.Add(entity);
        await db.SaveChangesAsync(ct);
        await Events.PublishAsync(entity.Id, "", ct);
        return new BookingActionResult(true, "Booking request submitted. An agent will review it.", entity.Id, summary);
    }

    /// <summary>
    /// Carries out a proposal the user confirmed. The rules are checked again here, because the
    /// bookings may have changed since the proposal was made.
    /// </summary>
    public Task<BookingActionResult> ExecuteAsync(PendingAction action, CancellationToken ct = default) =>
        (action.Kind, action.Role) switch
        {
            (PendingActionKind.SubmitBooking, "Client") => SubmitAsync(action.Username, action.TargetId, action.Extras, dryRun: false, ct),
            (PendingActionKind.CancelBooking, "Client") => CancelAsync(action.Username, action.TargetId, dryRun: false, ct),
            (PendingActionKind.ApproveBooking, "Agent") => ApproveAsync(action.TargetId, dryRun: false, ct),
            (PendingActionKind.RejectBooking, "Agent") => RejectAsync(action.TargetId, dryRun: false, ct),
            _ => Task.FromResult(BookingActionResult.Fail("This action is not allowed for your account."))
        };

    /// <summary>A client withdraws one of their own requests while it is still pending.</summary>
    public async Task<BookingActionResult> CancelAsync(
        string clientUsername, int bookingId, bool dryRun, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        // Someone else's booking gets the same answer as a missing one: ids are not a way to probe other clients.
        if (entity == null || entity.ClientUsername != clientUsername)
            return BookingActionResult.Fail($"You have no booking with id {bookingId}.");
        if (entity.StatusName != Pending)
            return BookingActionResult.Fail(
                $"Only pending requests can be cancelled here; this booking is {entity.StatusName}. Please contact the agency.");

        return await TransitionAsync(db, entity, b => b.CancelBooking(), "Booking request cancelled.",
            $"Cancel booking #{entity.Id} for \"{entity.TripPackageName}\"", seatDelta: 0, dryRun, ct);
    }

    /// <summary>An agent approves a pending request: the approval chain runs, then one seat is taken.</summary>
    public async Task<BookingActionResult> ApproveAsync(int bookingId, bool dryRun, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (entity == null)
            return BookingActionResult.Fail($"No booking with id {bookingId}.");

        var booking = BookingMapper.FromEntity(entity);
        var package = await db.TripPackages.AsNoTracking().FirstOrDefaultAsync(p => p.Id == entity.TripPackageId, ct);
        booking.TripPackage = package == null ? null : TripPackageMapper.FromEntity(package);
        var clientExists = await db.Users.AsNoTracking().AnyAsync(u => u.Username == entity.ClientUsername, ct);
        booking.Client = clientExists ? booking.Client : null;

        var check = new BookingApprovalChainFactory().Create().Handle(new BookingApprovalContext(booking));
        if (!check.IsApproved)
            return BookingActionResult.Fail(check.Message);

        return await TransitionAsync(db, entity, b => b.ConfirmBooking(), "Booking confirmed.",
            FormattableString.Invariant($"Approve booking #{entity.Id}: {entity.ClientUsername}, \"{entity.TripPackageName}\", {entity.TotalPrice:0.00} EUR"),
            seatDelta: -1, dryRun, ct);
    }

    /// <summary>An agent rejects a pending request. Pending requests never took a seat, so none is released.</summary>
    public async Task<BookingActionResult> RejectAsync(int bookingId, bool dryRun, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == bookingId, ct);
        if (entity == null)
            return BookingActionResult.Fail($"No booking with id {bookingId}.");
        if (entity.StatusName != Pending)
            return BookingActionResult.Fail($"Only pending requests can be rejected; this booking is {entity.StatusName}.");

        return await TransitionAsync(db, entity, b => b.RejectBooking(), "Booking rejected.",
            $"Reject booking #{entity.Id}: {entity.ClientUsername}, \"{entity.TripPackageName}\"", seatDelta: 0, dryRun, ct);
    }

    /// <summary>
    /// Moves a pending booking to a new state through the domain state machine. The write only succeeds if
    /// the booking is still pending (and, when a seat is taken, one is still free), so two confirmations of
    /// the same request, or a race with the desktop app, cannot apply twice.
    /// </summary>
    private async Task<BookingActionResult> TransitionAsync(
        TravelAgencyDbContext db, BookingEntity entity, Action<Booking> transition, string done, string summary,
        int seatDelta, bool dryRun, CancellationToken ct)
    {
        var booking = BookingMapper.FromEntity(entity);
        try
        {
            transition(booking);
        }
        catch (InvalidOperationException ex)
        {
            return BookingActionResult.Fail(ex.Message);
        }

        if (dryRun)
            return new BookingActionResult(true, "Ready.", entity.Id, summary);

        var newStatus = booking.StatusName;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (seatDelta < 0)
        {
            var seatTaken = await db.TripPackages
                .Where(p => p.Id == entity.TripPackageId && p.AvailableSeats >= -seatDelta)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.AvailableSeats, p => p.AvailableSeats + seatDelta), ct);
            if (seatTaken == 0)
                return BookingActionResult.Fail("No seats are available for this trip.");
        }

        var updated = await db.Bookings
            .Where(b => b.Id == entity.Id && b.StatusName == Pending)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.StatusName, newStatus), ct);
        if (updated == 0)
            return BookingActionResult.Fail("This booking was changed in the meantime. Please check it again.");

        await tx.CommitAsync(ct);
        await Events.PublishAsync(entity.Id, entity.StatusName, ct);
        return new BookingActionResult(true, done, entity.Id, summary);
    }

    private static ITripComponent Decorate(ITripComponent trip, string extra) => extra switch
    {
        "Airport Transfer" => new AirportTransferDecorator(trip),
        "Insurance" => new InsuranceDecorator(trip),
        "Free Cancellation" => new FreeCancellationDecorator(trip),
        "Guided Tour" => new GuidedTourDecorator(trip),
        _ => throw new ArgumentOutOfRangeException(nameof(extra), extra, "Unknown extra.")
    };

    private static bool IsDraft(TripPackageEntity p) =>
        string.Equals(p.PricingNotes?.Trim(), "DRAFT", StringComparison.OrdinalIgnoreCase);

    private sealed class FixedPrice(double price) : ITripComponent
    {
        public string GetDescription() => "";
        public double GetPrice() => price;
    }
}
