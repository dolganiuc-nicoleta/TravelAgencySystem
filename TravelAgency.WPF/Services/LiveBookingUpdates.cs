using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;
using TravelAgency.Core.Models.Booking;
using TravelAgency.Core.Models.TripPkg.Package;
using TravelAgency.Core.Models.Users;
using TravelAgency.Core.Patterns.Observer;

namespace TravelAgency.WPF.Services
{
    /// <summary>
    /// Connects the app's booking Observer to the API's live hub, both ways:
    /// changes made elsewhere (another computer, the assistant, a payment) arrive as ordinary
    /// <see cref="BookingStatusChangedEvent"/>s, so the screens that already observe bookings update by themselves;
    /// changes this app writes to the database are reported to the API so other people see them live.
    /// </summary>
    public sealed class LiveBookingUpdates : IBookingObserver, IAsyncDisposable
    {
        private static readonly TimeSpan EchoWindow = TimeSpan.FromMinutes(2);

        [ThreadStatic] private static bool _relaying;

        private readonly AssistantApiClient _api;
        private readonly BookingNotificationService _notifications;
        private readonly ConcurrentDictionary<string, DateTime> _recent = new();
        private HubConnection? _connection;
        private int _session; // bumped on every start and stop, so a late connection from a previous sign-in is dropped

        public LiveBookingUpdates(AssistantApiClient api, BookingNotificationService notifications)
        {
            _api = api;
            _notifications = notifications;
            _notifications.Attach(this); // this service is a singleton, so the weak reference stays alive
        }

        /// <summary>Connects in the background after sign-in; the app works the same if the API is not running.</summary>
        public void Start() => _ = StartAsync();

        public async Task StopAsync()
        {
            System.Threading.Interlocked.Increment(ref _session);
            var connection = _connection;
            _connection = null;
            _recent.Clear();
            if (connection != null)
                await connection.DisposeAsync();
        }

        private async Task StartAsync()
        {
            await StopAsync();
            var session = _session;
            if (await _api.GetTokenAsync() == null)
                return;

            var connection = new HubConnectionBuilder()
                .WithUrl(new Uri(_api.BaseAddress, "hubs/bookings"), o => o.AccessTokenProvider = _api.GetTokenAsync)
                .WithAutomaticReconnect()
                .Build();
            connection.On<BookingChangeMessage>("BookingChanged", Relay);
            if (session != _session)
            {
                await connection.DisposeAsync();
                return;
            }
            _connection = connection;

            try
            {
                await connection.StartAsync();
                if (session != _session) // signed out while connecting
                    await connection.DisposeAsync();
            }
            catch (Exception)
            {
                // No live updates this session (API down or older); screens still show changes when they reload.
                if (ReferenceEquals(_connection, connection))
                    _connection = null;
                await connection.DisposeAsync();
            }
        }

        // A change made elsewhere: hand it to the screens as if it had happened here.
        private void Relay(BookingChangeMessage m)
        {
            if (WasJustSeen(Key(m.BookingId, m.Status, m.PaymentStatus)))
                return; // this app made the change and already showed it

            var booking = new Booking
            {
                Id = m.BookingId,
                BookingDate = DateTime.SpecifyKind(m.BookingDate, DateTimeKind.Utc),
                TripPackage = new TripPackage { Id = m.PackageId, Name = m.PackageName },
                Client = new Client { Username = m.ClientUsername },
                SelectedExtras = new List<string>(m.Extras ?? Array.Empty<string>()),
                BasePrice = m.BasePrice,
                TotalPrice = m.TotalPrice,
                PaymentStatus = m.PaymentStatus,
            };
            booking.RestoreStateFromStatusName(m.Status);

            _relaying = true;
            try
            {
                _notifications.Notify(new BookingStatusChangedEvent(booking, m.OldStatus, m.Status));
            }
            finally
            {
                _relaying = false;
            }
        }

        // A change made in this app: remember it (to ignore the echo) and let the API tell everyone else.
        public void Update(BookingStatusChangedEvent e)
        {
            if (_relaying || _connection == null || e.Booking.Id <= 0)
                return;

            Remember(Key(e.Booking.Id, e.NewStatus, e.Booking.PaymentStatus));
            _ = _api.AnnounceBookingChangeAsync(e.Booking.Id, e.OldStatus ?? "");
        }

        private static string Key(int id, string status, string payment) => $"{id}|{status}|{payment}";

        private void Remember(string key)
        {
            var now = DateTime.UtcNow;
            foreach (var (k, at) in _recent)
                if (now - at > EchoWindow)
                    _recent.TryRemove(k, out _);
            _recent[key] = now;
        }

        private bool WasJustSeen(string key) =>
            _recent.TryRemove(key, out var at) && DateTime.UtcNow - at <= EchoWindow;

        public async ValueTask DisposeAsync()
        {
            _notifications.Detach(this);
            await StopAsync();
        }

        /// <summary>Same shape as the API's message.</summary>
        public sealed record BookingChangeMessage(
            int BookingId,
            int PackageId,
            string PackageName,
            string ClientUsername,
            string OldStatus,
            string Status,
            string PaymentStatus,
            IReadOnlyList<string>? Extras,
            double BasePrice,
            double TotalPrice,
            DateTime BookingDate);
    }
}
