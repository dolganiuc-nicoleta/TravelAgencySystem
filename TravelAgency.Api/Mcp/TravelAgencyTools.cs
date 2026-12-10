using System.ComponentModel;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using TravelAgency.Api.Auth;
using TravelAgency.Api.Bookings;
using TravelAgency.Core.Data;
using TravelAgency.Core.Data.Entities;

namespace TravelAgency.Api.Mcp;

/// <summary>
/// MCP tools exposed by the agency. Every tool runs as the signed-in user from the bearer token:
/// clients see only bookable packages and their own bookings, agents get the back-office tools.
/// Role checks are enforced here (via [Authorize]) — never left to the model.
/// </summary>
[McpServerToolType]
[Authorize(Roles = ApiAuth.AssistantRoles)]
public sealed class TravelAgencyTools(
    IDbContextFactory<TravelAgencyDbContext> dbFactory,
    IHttpContextAccessor httpContextAccessor)
{
    private const string DraftMarker = "DRAFT";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private bool IsAgent => httpContextAccessor.HttpContext?.User.GetRole() == "Agent";
    private string Username => httpContextAccessor.HttpContext?.User.GetUsername() ?? "";

    [McpServerTool(Name = "search_packages", ReadOnly = true)]
    [Description("Search the agency's travel packages. All filters are optional; call with no filters to browse. " +
                 "Returns up to `limit` packages with price (EUR), season dates, transport, accommodation and seats left.")]
    public async Task<string> SearchPackagesAsync(
        [Description("Destination city or region, partial match (e.g. \"Paris\", \"Antalya\").")] string? destination = null,
        [Description("Country, partial match (e.g. \"Greece\").")] string? country = null,
        [Description("Maximum price per person in EUR.")] double? maxPrice = null,
        [Description("Month of travel, 1-12; keeps packages whose season includes that month.")] int? month = null,
        [Description("Free text matched against trip type, category and description (e.g. \"beach\", \"city break\").")] string? keyword = null,
        [Description("Maximum number of results, 1-20.")] int limit = 10,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var packages = await db.TripPackages.AsNoTracking().ToListAsync(ct);
        var pending = await PendingCountsAsync(db, ct);

        IEnumerable<TripPackageEntity> q = packages;
        if (!IsAgent) q = q.Where(p => !IsDraft(p));
        if (!string.IsNullOrWhiteSpace(destination)) q = q.Where(p => Contains(p.Destination, destination) || Contains(p.Name, destination));
        if (!string.IsNullOrWhiteSpace(country)) q = q.Where(p => Contains(p.Country, country));
        if (maxPrice is > 0) q = q.Where(p => p.Price <= maxPrice.Value);
        if (month is >= 1 and <= 12) q = q.Where(p => SeasonIncludesMonth(p, month.Value));
        if (!string.IsNullOrWhiteSpace(keyword))
            q = q.Where(p => Contains(p.TripType, keyword) || Contains(p.Category, keyword) ||
                             Contains(p.ShortDescription, keyword) || Contains(p.Name, keyword));

        var results = q.OrderBy(p => p.Price)
            .Take(Math.Clamp(limit, 1, 20))
            .Select(p => Summary(p, pending))
            .ToList();

        return Serialize(new { count = results.Count, packages = results });
    }

    [McpServerTool(Name = "get_package_details", ReadOnly = true)]
    [Description("Full details of one travel package by its id: description, season, transport, accommodation, " +
                 "meal plan, included extra services, pricing and seats left.")]
    public async Task<string> GetPackageDetailsAsync(
        [Description("The package id, as returned by search_packages.")] int packageId,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var p = await db.TripPackages.AsNoTracking().FirstOrDefaultAsync(x => x.Id == packageId, ct);
        if (p == null || (!IsAgent && IsDraft(p)))
            return Serialize(new { error = $"No package with id {packageId}." });

        var pending = await PendingCountsAsync(db, ct);
        return Serialize(new
        {
            package = Summary(p, pending),
            description = p.ShortDescription,
            category = p.Category,
            includedExtras = SplitCsv(p.ExtraServices),
            optionalExtras = BookingActions.Extras.Select(e => new { name = e.Name, priceEur = e.PriceEur }),
            pricing = new
            {
                pricePerPersonEur = Math.Round(p.Price, 2),
                basePriceEur = Math.Round(p.BasePrice, 2),
                discountPercent = p.DiscountPercent,
                vatPercent = p.VatPercent,
                extraChargesEur = Math.Round(p.ExtraCharges, 2)
            }
        });
    }

    [McpServerTool(Name = "get_my_bookings", ReadOnly = true)]
    [Description("The signed-in client's own booking requests, newest first, with status " +
                 "(Pending, Confirmed, Rejected, Cancelled), chosen extras and total price.")]
    [Authorize(Roles = "Client")]
    public async Task<string> GetMyBookingsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var username = Username;
        var bookings = await db.Bookings.AsNoTracking()
            .Where(b => b.ClientUsername == username)
            .OrderByDescending(b => b.BookingDate)
            .Take(50)
            .ToListAsync(ct);

        return Serialize(new { count = bookings.Count, bookings = bookings.Select(BookingSummary) });
    }

    [McpServerTool(Name = "list_bookings", ReadOnly = true)]
    [Description("Agent only. Lists booking requests across all clients, newest first, optionally filtered by " +
                 "status (Pending, Confirmed, Rejected, Cancelled), client username, package id or payment status.")]
    [Authorize(Roles = "Agent")]
    public async Task<string> ListBookingsAsync(
        [Description("Booking status: Pending, Confirmed, Rejected or Cancelled.")] string? status = null,
        [Description("Exact client username.")] string? clientUsername = null,
        [Description("Only bookings for this package id.")] int? packageId = null,
        [Description("Payment status: Unpaid, Paid or Refunded.")] string? payment = null,
        [Description("Maximum number of results, 1-50.")] int limit = 25,
        CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var q = db.Bookings.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var s = status.Trim().ToLower();
            q = q.Where(b => b.StatusName.ToLower() == s);
        }
        if (!string.IsNullOrWhiteSpace(clientUsername)) q = q.Where(b => b.ClientUsername == clientUsername.Trim());
        if (packageId is > 0) q = q.Where(b => b.TripPackageId == packageId.Value);
        if (!string.IsNullOrWhiteSpace(payment))
        {
            var p = payment.Trim().ToLower();
            q = q.Where(b => b.PaymentStatus.ToLower() == p);
        }

        var bookings = await q.OrderByDescending(b => b.BookingDate).Take(Math.Clamp(limit, 1, 50)).ToListAsync(ct);
        return Serialize(new
        {
            count = bookings.Count,
            bookings = bookings.Select(b => new { client = b.ClientUsername, booking = BookingSummary(b) })
        });
    }

    [McpServerTool(Name = "get_agency_overview", ReadOnly = true)]
    [Description("Agent only. Snapshot of the agency: bookings per status, confirmed revenue, payments (paid, awaiting payment, refunded), " +
                 "and packages that are almost sold out or still drafts.")]
    [Authorize(Roles = "Agent")]
    public async Task<string> GetAgencyOverviewAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var byStatus = await db.Bookings.AsNoTracking()
            .GroupBy(b => b.StatusName)
            .Select(g => new { status = g.Key, count = g.Count(), totalEur = g.Sum(b => b.TotalPrice) })
            .ToListAsync(ct);
        var packages = await db.TripPackages.AsNoTracking().ToListAsync(ct);
        var pending = await PendingCountsAsync(db, ct);
        var drafts = packages.Where(IsDraft).Select(p => new { p.Id, p.Name }).ToList();
        var byPayment = await db.Bookings.AsNoTracking()
            .Where(b => b.StatusName == "Confirmed" || b.PaymentStatus != "Unpaid")
            .GroupBy(b => new { b.StatusName, b.PaymentStatus })
            .Select(g => new { g.Key.StatusName, g.Key.PaymentStatus, count = g.Count(), totalEur = g.Sum(b => b.TotalPrice) })
            .ToListAsync(ct);
        object PaymentGroup(Func<string, string, bool> match) => new
        {
            count = byPayment.Where(x => match(x.StatusName, x.PaymentStatus)).Sum(x => x.count),
            totalEur = Math.Round(byPayment.Where(x => match(x.StatusName, x.PaymentStatus)).Sum(x => x.totalEur), 2)
        };

        // Grouped and counted here so the model reports exact numbers instead of counting long lists itself.
        var lowSeatGroups = packages
            .Where(p => !IsDraft(p) && SeatsLeft(p, pending) <= 3)
            .GroupBy(p => SeatsLeft(p, pending))
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                seatsLeft = g.Key,
                count = g.Count(),
                packages = g.OrderBy(p => p.Id).Select(p => new { p.Id, p.Name })
            })
            .ToList();

        return Serialize(new
        {
            bookingsByStatus = byStatus.Select(s => new { s.status, s.count, totalEur = Math.Round(s.totalEur, 2) }),
            confirmedRevenueEur = Math.Round(byStatus.Where(s => s.status == "Confirmed").Sum(s => s.totalEur), 2),
            payments = new
            {
                paid = PaymentGroup((_, pay) => pay == "Paid"),
                awaitingPayment = PaymentGroup((status, pay) => status == "Confirmed" && pay == "Unpaid"),
                refunded = PaymentGroup((_, pay) => pay == "Refunded")
            },
            packageCount = packages.Count,
            almostSoldOut = new { count = lowSeatGroups.Sum(g => g.count), bySeatsLeft = lowSeatGroups },
            drafts = new { count = drafts.Count, packages = drafts }
        });
    }

    private object Summary(TripPackageEntity p, IReadOnlyDictionary<int, int> pending) => new
    {
        id = p.Id,
        name = p.Name,
        destination = p.Destination,
        country = p.Country,
        departureCity = p.DepartureCity,
        tripType = p.TripType,
        season = new { name = p.SeasonName, start = p.SeasonStartDate.ToString("yyyy-MM-dd"), end = p.SeasonEndDate.ToString("yyyy-MM-dd") },
        transport = p.TransportType,
        accommodation = string.IsNullOrWhiteSpace(p.AccommodationName) ? p.StayType : $"{p.AccommodationName} ({p.StayType})",
        mealPlan = p.MealPlan,
        pricePerPersonEur = Math.Round(p.Price, 2),
        seatsLeft = SeatsLeft(p, pending),
        isDraft = IsAgent ? IsDraft(p) : (bool?)null
    };

    private static object BookingSummary(BookingEntity b) => new
    {
        bookingId = b.Id,
        date = b.BookingDate.ToString("yyyy-MM-dd"),
        packageId = b.TripPackageId,
        package = b.TripPackageName,
        status = b.StatusName,
        extras = SplitCsv(b.SelectedExtras),
        totalPriceEur = Math.Round(b.TotalPrice, 2),
        payment = b.PaymentStatus
    };

    // AvailableSeats already excludes confirmed bookings; pending requests still hold a seat (see BookingAccessService).
    private static int SeatsLeft(TripPackageEntity p, IReadOnlyDictionary<int, int> pending) =>
        Math.Max(0, p.AvailableSeats - pending.GetValueOrDefault(p.Id));

    private static async Task<Dictionary<int, int>> PendingCountsAsync(TravelAgencyDbContext db, CancellationToken ct) =>
        await db.Bookings.AsNoTracking()
            .Where(b => b.StatusName == "Pending")
            .GroupBy(b => b.TripPackageId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

    private static bool IsDraft(TripPackageEntity p) =>
        string.Equals(p.PricingNotes?.Trim(), DraftMarker, StringComparison.OrdinalIgnoreCase);

    private static bool SeasonIncludesMonth(TripPackageEntity p, int month)
    {
        if (p.SeasonEndDate < p.SeasonStartDate) return false;
        var first = new DateTime(p.SeasonStartDate.Year, p.SeasonStartDate.Month, 1);
        for (var m = first; m <= p.SeasonEndDate; m = m.AddMonths(1))
            if (m.Month == month) return true;
        return false;
    }

    private static bool Contains(string? value, string term) =>
        value != null && value.Contains(term.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string[] SplitCsv(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
