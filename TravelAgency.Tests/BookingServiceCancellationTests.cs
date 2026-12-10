using TravelAgency.Core.Data.Repositories;
using TravelAgency.Core.Models.Booking;
using TravelAgency.Core.Models.TripPkg.Package;
using TravelAgency.Core.Models.Users;
using TravelAgency.Core.Patterns.Observer;
using TravelAgency.Core.Services;

namespace TravelAgency.Tests;

/// <summary>The desktop app must not cancel a paid booking without the refund the API makes.</summary>
public class BookingServiceCancellationTests
{
    [Fact]
    public void A_paid_booking_cannot_be_cancelled_without_a_refund()
    {
        var (service, bookings, trips) = Create(paymentStatus: "Paid");
        var booking = bookings.GetById(1)!;

        var ex = Assert.Throws<InvalidOperationException>(() => service.CancelBooking(booking));

        Assert.Contains("Cancel & refund", ex.Message);
        Assert.Equal("Confirmed", bookings.GetById(1)!.StatusName);
        Assert.Equal(4, trips.GetById(1)!.AvailableSeats);
    }

    [Fact]
    public void The_stored_payment_counts_even_if_the_screen_is_out_of_date()
    {
        var (service, bookings, _) = Create(paymentStatus: "Paid");
        var staleCopy = bookings.GetById(1)!;
        staleCopy.PaymentStatus = "Unpaid"; // loaded before the client paid

        Assert.Throws<InvalidOperationException>(() => service.CancelBooking(staleCopy));
    }

    [Fact]
    public void An_unpaid_confirmed_booking_is_cancelled_and_its_seat_freed()
    {
        var (service, bookings, trips) = Create(paymentStatus: "Unpaid");

        service.CancelBooking(bookings.GetById(1)!);

        Assert.Equal("Cancelled", bookings.GetById(1)!.StatusName);
        Assert.Equal(5, trips.GetById(1)!.AvailableSeats);
    }

    private static (BookingService, InMemoryBookings, InMemoryTrips) Create(string paymentStatus)
    {
        var trips = new InMemoryTrips(new TripPackage { Id = 1, Name = "Santorini Sunset", AvailableSeats = 4 });
        var booking = new Booking
        {
            Id = 1,
            Client = new Client { Username = "client" },
            TripPackage = new TripPackage { Id = 1, Name = "Santorini Sunset" },
            TotalPrice = 640,
            PaymentStatus = paymentStatus
        };
        booking.RestoreStateFromStatusName("Confirmed");
        var bookings = new InMemoryBookings(booking);
        return (new BookingService(bookings, trips, new BookingNotificationService()), bookings, trips);
    }

    /// <summary>Stores copies, like the database does, so tests see what was saved rather than shared objects.</summary>
    private sealed class InMemoryBookings(Booking seed) : IBookingRepository
    {
        private readonly Dictionary<int, (string Status, string Payment)> _rows = new() { [seed.Id] = (seed.StatusName, seed.PaymentStatus) };
        private readonly Booking _template = seed;

        public Booking? GetById(int id)
        {
            if (!_rows.TryGetValue(id, out var row)) return null;
            var copy = new Booking
            {
                Id = id, Client = _template.Client, TripPackage = _template.TripPackage,
                TotalPrice = _template.TotalPrice, PaymentStatus = row.Payment
            };
            copy.RestoreStateFromStatusName(row.Status);
            return copy;
        }

        public void Update(Booking booking) => _rows[booking.Id] = (booking.StatusName, _rows[booking.Id].Payment);
        public IReadOnlyList<Booking> GetAll() => _rows.Keys.Select(id => GetById(id)!).ToList();
        public IReadOnlyList<Booking> GetByClientUsername(string username) => GetAll();
        public IReadOnlyList<Booking> GetPending() => GetAll().Where(b => b.StatusName == "Pending").ToList();
        public int CountByTripPackageIdAndStatuses(int tripPackageId, params string[] statusNames) =>
            GetAll().Count(b => statusNames.Contains(b.StatusName));
        public Booking Add(Booking booking) => throw new NotSupportedException();
        public void Delete(int id) => _rows.Remove(id);
    }

    private sealed class InMemoryTrips(TripPackage trip) : ITripPackageRepository
    {
        public TripPackage? GetById(int id) => id == trip.Id ? trip : null;
        public void Update(TripPackage updated) => trip.AvailableSeats = updated.AvailableSeats;
        public IReadOnlyList<TripPackage> GetAll() => [trip];
        public TripPackage Add(TripPackage t) => throw new NotSupportedException();
        public void Delete(int id) => throw new NotSupportedException();
    }
}
