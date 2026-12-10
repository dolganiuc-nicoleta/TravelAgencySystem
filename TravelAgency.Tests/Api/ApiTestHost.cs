using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using TravelAgency.Api.Payments;
using TravelAgency.Core.Data;
using TravelAgency.Core.Data.Entities;
using TravelAgency.Core.Services;

namespace TravelAgency.Tests.Api;

/// <summary>
/// Hosts the real API in memory on a throwaway SQLite database seeded with a client, an agent,
/// a blocked user, two packages (one draft) and a few bookings.
/// </summary>
public sealed class ApiTestHost : WebApplicationFactory<Program>
{
    public const string ClientEmail = "client@test.local";
    public const string OtherClientEmail = "other@test.local";
    public const string AgentEmail = "agent@test.local";
    public const string AdminEmail = "admin@test.local";
    public const string BlockedEmail = "blocked@test.local";

    // Generated per test run: these accounts only exist in the throwaway database, and keeping
    // credential-looking literals out of the source keeps secret scanners quiet.
    public static readonly string Password = "pw-" + Guid.NewGuid().ToString("N");
    private static readonly string SigningKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));

    // A throwaway file, not an in-memory database: each context gets its own connection, so the API, SignalR and
    // the tests can use it from several threads at once, as they would a real database.
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"travel-agency-tests-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_dbPath};Pooling=False";

    /// <summary>Stands in for Stripe; tests decide when a checkout is paid.</summary>
    public FakePaymentGateway Payments { get; } = new();

    public ApiTestHost()
    {
        using var ctx = CreateDbContext();
        ctx.Database.EnsureCreated();
        Seed(ctx);
    }

    public TravelAgencyDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<TravelAgencyDbContext>().UseSqlite(ConnectionString).Options);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // The real Npgsql registration needs a complete connection string; the tests swap in SQLite below.
        builder.UseSetting("ConnectionStrings:TravelAgencyDb", "Host=unused;Username=test;Password=" + Guid.NewGuid().ToString("N"));
        builder.UseSetting("Auth:SigningKey", SigningKey);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDbContextFactory<TravelAgencyDbContext>>();
            services.RemoveAll<DbContextOptions<TravelAgencyDbContext>>();
            services.AddDbContextFactory<TravelAgencyDbContext>(o => o.UseSqlite(ConnectionString));
            services.RemoveAll<IPaymentGateway>();
            services.AddSingleton<IPaymentGateway>(Payments);
        });
    }

    // Token requests are rate-limited (10/min per address), so reuse one token per user within a test class.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<string>> _tokens = new();

    public Task<string> TokenAsync(string email) => _tokens.GetOrAdd(email, e => RequestTokenAsync(e));

    public Task<string> RequestTokenAsync(string email) => RequestTokenAsync(email, Password);

    public async Task<string> RequestTokenAsync(string email, string password)
    {
        using var http = CreateClient();
        var response = await http.PostAsJsonAsync("/api/auth/token", new { email, password });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<TokenBody>();
        return body!.Token;
    }

    public HttpClient CreateClient(string token)
    {
        var http = CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>A real MCP client talking to the in-memory server as the user the token belongs to.</summary>
    public async Task<McpClient> McpAsync(string token)
    {
        var http = CreateClient(token);
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp") },
            http,
            ownsHttpClient: true);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>A started connection to the live booking hub as the user the token belongs to (null: no token).</summary>
    public async Task<HubConnection> HubAsync(string? token)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(Server.BaseAddress, "/hubs/bookings"), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => Server.CreateHandler();
                if (token != null)
                    options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        await connection.StartAsync();
        return connection;
    }

    private static void Seed(TravelAgencyDbContext db)
    {
        var hash = PasswordHasher.Hash(Password);
        db.Users.AddRange(
            new UserEntity { Username = "client", Email = ClientEmail, PasswordHash = hash, RoleName = "Client" },
            new UserEntity { Username = "other", Email = OtherClientEmail, PasswordHash = hash, RoleName = "Client" },
            new UserEntity { Username = "agent", Email = AgentEmail, PasswordHash = hash, RoleName = "Agent" },
            new UserEntity { Username = "admin", Email = AdminEmail, PasswordHash = hash, RoleName = "Admin" },
            new UserEntity { Username = "blocked", Email = BlockedEmail, PasswordHash = hash, RoleName = "Client", IsBlocked = true });

        db.TripPackages.AddRange(
            Package(1, "Santorini Sunset", "Santorini", "Greece", 640, seats: 5, notes: ""),
            Package(2, "Paris Secret Draft", "Paris", "France", 380, seats: 10, notes: "DRAFT"));

        db.Bookings.AddRange(
            Booking(1, "client", "Pending"),
            Booking(1, "client", "Confirmed"),
            Booking(1, "other", "Pending"));

        db.SaveChanges();
    }

    private static TripPackageEntity Package(int id, string name, string city, string country, double price, int seats, string notes) => new()
    {
        Id = id, Name = name, Destination = city, Country = country, Price = price, BasePrice = price,
        AvailableSeats = seats, PricingNotes = notes, SeasonName = "Summer",
        SeasonStartDate = new DateTime(2027, 6, 1), SeasonEndDate = new DateTime(2027, 8, 31),
        TransportType = "Plane", StayType = "Hotel", TripType = "Beach", Category = "Seaside"
    };

    private static BookingEntity Booking(int packageId, string client, string status) => new()
    {
        TripPackageId = packageId, TripPackageName = "Santorini Sunset", ClientUsername = client,
        StatusName = status, SelectedExtras = "", BasePrice = 640, TotalPrice = 640, BookingDate = DateTime.UtcNow
    };

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && File.Exists(_dbPath))
            File.Delete(_dbPath);
    }

    private sealed record TokenBody(string Token);
}
