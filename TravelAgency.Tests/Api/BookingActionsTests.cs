using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using TravelAgency.Api.Bookings;
using TravelAgency.Core.Data;
using TravelAgency.Core.Data.Entities;

namespace TravelAgency.Tests.Api;

/// <summary>The booking rules behind the assistant's actions, each test on a fresh in-memory database.</summary>
public sealed class BookingActionsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly BookingActions _actions;

    public BookingActionsTests()
    {
        _connection.Open();
        using var db = CreateDb();
        db.Database.EnsureCreated();
        db.Users.AddRange(
            new UserEntity { Username = "client", Email = "c@test.local", PasswordHash = "x", RoleName = "Client" },
            new UserEntity { Username = "other", Email = "o@test.local", PasswordHash = "x", RoleName = "Client" });
        db.TripPackages.AddRange(
            Package(1, "Santorini Sunset", seats: 2),
            Package(2, "Paris Secret Draft", seats: 10, notes: "DRAFT"),
            Package(3, "Sold Out Rome", seats: 0));
        db.SaveChanges();
        _actions = new BookingActions(new Factory(_connection));
    }

    [Fact]
    public async Task Submit_creates_a_pending_request_priced_with_the_extras()
    {
        var result = await _actions.SubmitAsync("client", 1, ["insurance", "Guided Tour"], dryRun: false);

        Assert.True(result.Success, result.Message);
        using var db = CreateDb();
        var booking = await db.Bookings.SingleAsync(b => b.Id == result.BookingId);
        Assert.Equal("Pending", booking.StatusName);
        Assert.Equal("client", booking.ClientUsername);
        Assert.Equal("Insurance,Guided Tour", booking.SelectedExtras);
        Assert.Equal(640, booking.BasePrice);
        Assert.Equal(640 + 20 + 40, booking.TotalPrice);
        Assert.Equal(2, (await db.TripPackages.FindAsync(1))!.AvailableSeats); // seats are only taken on confirmation
    }

    [Fact]
    public async Task Dry_run_checks_without_writing()
    {
        var result = await _actions.SubmitAsync("client", 1, null, dryRun: true);

        Assert.True(result.Success);
        Assert.Contains("640.00 EUR", result.Summary);
        using var db = CreateDb();
        Assert.Empty(db.Bookings);
    }

    [Theory]
    [InlineData(2, "draft")]
    [InlineData(3, "no seats left")]
    [InlineData(99, "No package")]
    public async Task Submit_refuses_packages_that_cannot_be_booked(int packageId, string reason)
    {
        var result = await _actions.SubmitAsync("client", packageId, null, dryRun: false);

        Assert.False(result.Success);
        Assert.Contains(reason, result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Submit_refuses_unknown_extras()
    {
        var result = await _actions.SubmitAsync("client", 1, ["Spa Day"], dryRun: false);

        Assert.False(result.Success);
        Assert.Contains("Unknown extra", result.Message);
    }

    [Fact]
    public async Task Pending_requests_hold_seats()
    {
        Assert.True((await _actions.SubmitAsync("client", 1, null, dryRun: false)).Success);
        Assert.True((await _actions.SubmitAsync("other", 1, null, dryRun: false)).Success);

        var third = await _actions.SubmitAsync("client", 1, null, dryRun: false);

        Assert.False(third.Success);
        Assert.Contains("no seats left", third.Message);
    }

    [Fact]
    public async Task Approve_confirms_and_takes_a_seat_once()
    {
        var id = (await _actions.SubmitAsync("client", 1, null, dryRun: false)).BookingId!.Value;

        var first = await _actions.ApproveAsync(id, dryRun: false);
        var second = await _actions.ApproveAsync(id, dryRun: false);

        Assert.True(first.Success, first.Message);
        Assert.False(second.Success);
        using var db = CreateDb();
        Assert.Equal("Confirmed", (await db.Bookings.FindAsync(id))!.StatusName);
        Assert.Equal(1, (await db.TripPackages.FindAsync(1))!.AvailableSeats);
    }

    [Fact]
    public async Task Approve_runs_the_approval_chain()
    {
        using (var db = CreateDb())
        {
            db.Bookings.Add(Booking(3, "client"));      // no seats on this package
            db.Bookings.Add(Booking(1, "deleted-user")); // client no longer exists
            await db.SaveChangesAsync();
        }

        var noSeats = await _actions.ApproveAsync(1, dryRun: false);
        var noClient = await _actions.ApproveAsync(2, dryRun: false);

        Assert.False(noSeats.Success);
        Assert.Contains("locuri", noSeats.Message); // SeatsAvailableHandler's own message
        Assert.False(noClient.Success);
        Assert.Contains("client is missing", noClient.Message);
    }

    [Fact]
    public async Task Reject_only_applies_to_pending_requests_and_keeps_seats()
    {
        var id = (await _actions.SubmitAsync("client", 1, null, dryRun: false)).BookingId!.Value;

        var rejected = await _actions.RejectAsync(id, dryRun: false);
        var again = await _actions.RejectAsync(id, dryRun: false);

        Assert.True(rejected.Success, rejected.Message);
        Assert.False(again.Success);
        using var db = CreateDb();
        Assert.Equal("Rejected", (await db.Bookings.FindAsync(id))!.StatusName);
        Assert.Equal(2, (await db.TripPackages.FindAsync(1))!.AvailableSeats);
    }

    [Fact]
    public async Task Clients_cancel_only_their_own_pending_requests()
    {
        var id = (await _actions.SubmitAsync("client", 1, null, dryRun: false)).BookingId!.Value;

        var byOther = await _actions.CancelAsync("other", id, dryRun: false);
        var byOwner = await _actions.CancelAsync("client", id, dryRun: false);
        var twice = await _actions.CancelAsync("client", id, dryRun: false);

        Assert.False(byOther.Success);
        Assert.Contains("no booking with id", byOther.Message);
        Assert.True(byOwner.Success, byOwner.Message);
        Assert.False(twice.Success);
        using var db = CreateDb();
        Assert.Equal("Cancelled", (await db.Bookings.FindAsync(id))!.StatusName);
    }

    [Fact]
    public async Task Confirmed_bookings_cannot_be_cancelled_by_the_assistant()
    {
        var id = (await _actions.SubmitAsync("client", 1, null, dryRun: false)).BookingId!.Value;
        await _actions.ApproveAsync(id, dryRun: false);

        var result = await _actions.CancelAsync("client", id, dryRun: false);

        Assert.False(result.Success);
        Assert.Contains("contact the agency", result.Message);
    }

    [Fact]
    public void Extras_are_priced_by_the_decorators()
    {
        Assert.Contains(("Insurance", 20.0), BookingActions.Extras);
        Assert.Contains(("Guided Tour", 40.0), BookingActions.Extras);
        Assert.Equal(4, BookingActions.Extras.Count);
    }

    private TravelAgencyDbContext CreateDb() =>
        new(new DbContextOptionsBuilder<TravelAgencyDbContext>().UseSqlite(_connection).Options);

    private static TripPackageEntity Package(int id, string name, int seats, string notes = "") => new()
    {
        Id = id, Name = name, Destination = "City", Country = "Country", Price = 640, BasePrice = 640,
        AvailableSeats = seats, PricingNotes = notes, SeasonName = "Summer",
        SeasonStartDate = new DateTime(2027, 6, 1), SeasonEndDate = new DateTime(2027, 8, 31)
    };

    private static BookingEntity Booking(int packageId, string client) => new()
    {
        TripPackageId = packageId, TripPackageName = "Trip", ClientUsername = client, StatusName = "Pending",
        BasePrice = 640, TotalPrice = 640, BookingDate = DateTime.UtcNow
    };

    public void Dispose() => _connection.Dispose();

    private sealed class Factory(SqliteConnection connection) : IDbContextFactory<TravelAgencyDbContext>
    {
        public TravelAgencyDbContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<TravelAgencyDbContext>().UseSqlite(connection).Options);
    }
}
