using Microsoft.EntityFrameworkCore;
using Npgsql;
using TravelAgency.Core.Data.Entities;
using TravelAgency.Core.Data;
using TravelAgency.Core.Models.Users.Access;
using TravelAgency.Core.Services;
using TravelAgency.Core.Services.Email;
using TravelAgency.Core.Services.Sms;
using System.Security.Cryptography;
using System.Text;
using System.Net;
using Microsoft.Extensions.Caching.Memory;
using TravelAgency.Api.Services;
using TravelAgency.Core.Patterns.Adapters.SerpApi;
using System.Threading.RateLimiting;
using ModelContextProtocol.Protocol;
using TravelAgency.Api.Assistant;
using TravelAgency.Api.Auth;
using TravelAgency.Api.Bookings;
using TravelAgency.Api.Mcp;
using TravelAgency.Api.Notifications;
using TravelAgency.Api.Payments;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContextFactory<TravelAgencyDbContext>(options =>
    options.UseNpgsql(
        BuildConnectionString(builder.Configuration),
        npgsql => npgsql.EnableRetryOnFailure(
            maxRetryCount: 5,
            maxRetryDelay: TimeSpan.FromSeconds(20),
            errorCodesToAdd: null)));

builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("ImageProxy", http =>
    {
        http.Timeout = TimeSpan.FromSeconds(60);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TravelAgencySystem/1.0 (image-proxy)");
    })
    .ConfigurePrimaryHttpMessageHandler(PublicNetworkGuard.CreateHandler);

// Destination media
builder.Services.AddSingleton<DestinationImagesService>();

builder.Services.AddSingleton<DestinationHotelsService>();

// appsettings.json ships empty placeholders, so an empty value must also fall back to the environment variable.
static string? Setting(string? configured, string envVar) =>
    string.IsNullOrWhiteSpace(configured) ? Environment.GetEnvironmentVariable(envVar) : configured;

var smtp = builder.Configuration.GetSection("Smtp");
builder.Services.AddSingleton<IEmailSender>(_ =>
{
    var port = int.TryParse(smtp["Port"], out var p) ? p : 587;
    var ssl = !string.Equals(smtp["Ssl"], "false", StringComparison.OrdinalIgnoreCase);

    return new SmtpEmailSender(
        smtp["Host"] ?? "",
        Setting(smtp["From"], "SMTP_FROM"),
        Setting(smtp["User"], "SMTP_USER"),
        Setting(smtp["Pass"], "SMTP_PASS"),
        port,
        ssl);
});

var twilio = builder.Configuration.GetSection("Twilio");
builder.Services.AddSingleton<ISmsSender>(_ =>
{
    var sid = Setting(twilio["AccountSid"], "TWILIO_ACCOUNT_SID");
    var token = Setting(twilio["AuthToken"], "TWILIO_AUTH_TOKEN");
    var from = Setting(twilio["FromPhoneNumber"], "TWILIO_FROM_PHONE");
    return new TwilioSmsSender(sid, token, from);
});

var publicBaseUrl = builder.Configuration["PasswordReset:PublicBaseUrl"] ?? "http://localhost:5280";

builder.Services.AddScoped<IPasswordResetFlow>(sp =>
    new PasswordResetFlowService(
        () => sp.GetRequiredService<IDbContextFactory<TravelAgencyDbContext>>().CreateDbContext(),
        sp.GetRequiredService<IEmailSender>(),
        sp.GetRequiredService<ISmsSender>(),
        publicBaseUrl));

// Signed-in features: bearer-token auth, the MCP server and the AI assistant that uses it.
using (var startupLogs = LoggerFactory.Create(b => b.AddConsole()))
    builder.Services.AddTravelAgencyAuth(builder.Configuration, startupLogs.CreateLogger("Auth"));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Token requests check passwords, so throttle them per client address.
    options.AddPolicy("auth", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    // Each assistant message costs model tokens; cap it per signed-in user.
    options.AddPolicy("assistant", http => RateLimitPartition.GetFixedWindowLimiter(
        http.User.Identity?.IsAuthenticated == true ? "user:" + http.User.GetUserId() : "ip:" + http.Connection.RemoteIpAddress,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));
});

builder.Services.AddHttpContextAccessor();
builder.Services
    .AddMcpServer(options => options.ServerInfo = new Implementation { Name = "travel-agency", Version = "1.0.0" })
    .WithHttpTransport(options => options.Stateless = true)
    .AddAuthorizationFilters()
    .WithTools<TravelAgencyTools>()
    .WithTools<BookingActionTools>();

builder.Services.AddSingleton<AssistantService>();
builder.Services.AddSingleton<BookingActions>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PendingActions>();
builder.Services.AddSingleton<IPaymentGateway, StripePaymentGateway>();
builder.Services.AddSingleton<BookingPayments>();
builder.Services.AddSignalR();
builder.Services.AddSingleton<IBookingEvents, HubBookingEvents>();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapPost("/api/auth/token", ApiAuth.IssueTokenAsync).RequireRateLimiting("auth");

// MCP endpoint: the in-app assistant uses it, and so can any MCP client given a user's token.
app.MapMcp("/mcp").RequireAuthorization();

var assistantApi = app.MapGroup("/api/assistant")
    .RequireAuthorization(policy => policy.RequireRole("Client", "Agent"))
    .RequireRateLimiting("assistant");

assistantApi.MapGet("/status", (AssistantService assistant) => Results.Ok(new { configured = assistant.IsConfigured }));

assistantApi.MapPost("/chat", async (AssistantChatRequest body, HttpContext http, AssistantService assistant, CancellationToken ct) =>
{
    var message = (body.Message ?? "").Trim();
    if (message.Length == 0)
        return Results.BadRequest(new { error = "Message is empty." });
    if (message.Length > AssistantService.MaxMessageLength)
        return Results.BadRequest(new { error = $"Message is too long (max {AssistantService.MaxMessageLength} characters)." });

    var bearer = http.Request.Headers.Authorization.ToString();
    var token = bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? bearer["Bearer ".Length..].Trim() : "";

    try
    {
        var reply = await assistant.ChatAsync(http.User, token, body.ConversationId, message, ct);
        return Results.Ok(reply);
    }
    catch (AssistantInputException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
    catch (AssistantUnavailableException ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (Anthropic.Exceptions.AnthropicApiException ex)
    {
        app.Logger.LogError(ex, "Claude API call failed");
        return Results.Json(new { error = "The AI service is unavailable right now. Please try again in a moment." },
            statusCode: StatusCodes.Status502BadGateway);
    }
});

assistantApi.MapDelete("/conversations/{id}", (string id, HttpContext http, AssistantService assistant) =>
{
    assistant.EndConversation(http.User, id);
    return Results.NoContent();
});

// Actions the assistant prepared run only when the signed-in user confirms them here.
assistantApi.MapPost("/actions/{id}/confirm", async (
    string id, HttpContext http, PendingActions pending, BookingActions bookings, BookingPayments payments, CancellationToken ct) =>
{
    var action = pending.Take(http.User, id);
    if (action == null)
        return Results.NotFound(new { error = "This action has expired or was already handled. Ask the assistant again." });

    // Paying opens Stripe's page; the app sends the client there and the payment itself happens on Stripe.
    if (action is { Kind: PendingActionKind.PayBooking, Role: "Client" })
    {
        try
        {
            var payment = await payments.StartCheckoutAsync(action.Username, action.TargetId, dryRun: false, ct);
            return payment.Success
                ? Results.Ok(new
                {
                    message = "The secure payment page is opening in your browser.",
                    bookingId = action.TargetId,
                    summary = action.Summary,
                    checkoutUrl = payment.CheckoutUrl
                })
                : Results.Conflict(new { error = payment.Message });
        }
        catch (Stripe.StripeException ex)
        {
            app.Logger.LogError(ex, "Stripe checkout failed for booking {Booking}", action.TargetId);
            return Results.Json(new { error = "The payment service is unavailable right now. Please try again." },
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    if (action is { Kind: PendingActionKind.RefundBooking, Role: "Agent" })
        return await PaymentEndpoints.RefundAsync(app, payments, action.TargetId, ct);

    var result = await bookings.ExecuteAsync(action, ct);
    return result.Success
        ? Results.Ok(new { message = result.Message, bookingId = result.BookingId, summary = action.Summary })
        : Results.Conflict(new { error = result.Message });
});

assistantApi.MapDelete("/actions/{id}", (string id, HttpContext http, PendingActions pending) =>
{
    pending.Take(http.User, id);
    return Results.NoContent();
});

app.MapPaymentEndpoints();
app.MapNotificationEndpoints();

app.MapPost("/api/password-reset/request", RequestPasswordResetAsync);
app.MapPost("/api/password-reset/confirm", ConfirmPasswordResetAsync);
app.MapGet("/reset-password", ResetPasswordPage);
app.MapPost("/reset-password", ResetPasswordSubmit);

// Destination images (Wikipedia/Wikimedia) with disk cache
app.MapGet("/api/destinations/images", async (
    string city,
    string? country,
    int? limit,
    int? seed,
    DestinationImagesService svc,
    CancellationToken ct) =>
{
    var result = await svc.GetImagesAsync(city, country, limit ?? 8, seed, ct);
    return Results.Ok(result);
});

app.MapGet("/api/destinations/hotels", async (
    string city,
    string? country,
    DateTime checkIn,
    DateTime checkOut,
    int? adults,
    int? limit,
    DestinationHotelsService svc,
    CancellationToken ct) =>
{
    try
    {
        var result = await svc.GetHotelsAsync(
            city,
            country,
            checkIn,
            checkOut,
            adults ?? 2,
            limit ?? 10,
            ct);
        return Results.Ok(result);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// Simple image proxy to avoid hotlink/CORS/tls issues in WPF when loading 3rd-party images.
// Includes in-memory caching to avoid re-downloading the same image repeatedly.
app.MapGet("/api/images/proxy", async (
    string url,
    IHttpClientFactory httpFactory,
    IMemoryCache cache,
    CancellationToken ct) =>
{
    if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
        (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
    {
        return Results.BadRequest(new { error = "Invalid url" });
    }

    var cacheKey = "imgproxy:v2:" + uri.AbsoluteUri;
    if (cache.TryGetValue(cacheKey, out object? cachedObj) &&
        cachedObj is ValueTuple<byte[], string> cached &&
        cached.Item1.Length > 0)
    {
        return Results.File(cached.Item1, cached.Item2);
    }

    // Named client whose handler refuses private/loopback addresses (SSRF protection).
    var http = httpFactory.CreateClient("ImageProxy");
    const long maxImageBytes = 10 * 1024 * 1024;

    static Uri NormalizeUnsplashForJpg(Uri u)
    {
        try
        {
            var s = u.ToString();
            s = s.Replace("auto=format", "auto=compress", StringComparison.OrdinalIgnoreCase);
            if (s.Contains("fm=webp", StringComparison.OrdinalIgnoreCase))
                s = s.Replace("fm=webp", "fm=jpg", StringComparison.OrdinalIgnoreCase);
            if (s.Contains("fm=avif", StringComparison.OrdinalIgnoreCase))
                s = s.Replace("fm=avif", "fm=jpg", StringComparison.OrdinalIgnoreCase);
            if (!s.Contains("fm=", StringComparison.OrdinalIgnoreCase))
                s += (s.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "fm=jpg";
            return new Uri(s, UriKind.Absolute);
        }
        catch
        {
            return u;
        }
    }

    // Prefer WPF-decodable formats (avoid webp/avif). If a CDN ignores Accept,
    // we normalize Unsplash URLs and retry once.
    Uri requestUri = uri;

    static bool LooksLikeWebP(byte[] b)
        => b.Length >= 12 &&
           b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' &&
           b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P';

    static bool LooksLikeAvif(byte[] b)
    {
        // Very small sniff: look for "ftypavif" within first ~64 bytes (common in AVIF/HEIF files).
        var max = Math.Min(b.Length, 64);
        for (var i = 0; i + 7 < max; i++)
        {
            if (b[i] == (byte)'f' && b[i + 1] == (byte)'t' && b[i + 2] == (byte)'y' && b[i + 3] == (byte)'p' &&
                b[i + 4] == (byte)'a' && b[i + 5] == (byte)'v' && b[i + 6] == (byte)'i' && b[i + 7] == (byte)'f')
                return true;
        }
        return false;
    }

    // Retry for 429 + one retry for "unsupported image format".
    for (var attempt = 0; attempt < 3; attempt++)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, requestUri);
        req.Headers.TryAddWithoutValidation("Accept", "image/jpeg,image/png,image/*;q=0.8,*/*;q=0.5");
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }
        using var _ = resp;

        if ((int)resp.StatusCode == 429 && attempt == 0)
        {
            var delay = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
            if (delay > TimeSpan.FromSeconds(6)) delay = TimeSpan.FromSeconds(6);
            await Task.Delay(delay, ct);
            continue;
        }

        if (!resp.IsSuccessStatusCode)
            return Results.StatusCode((int)resp.StatusCode);

        // Important: buffer into memory so the response can be disposed safely.
        // WPF loads images by reading the full response body anyway.
        var contentType = resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
            !contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase))
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (resp.Content.Headers.ContentLength > maxImageBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        byte[] bytes;
        await using (var body = await resp.Content.ReadAsStreamAsync(ct))
        using (var buffer = new MemoryStream())
        {
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > maxImageBytes)
                    return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                buffer.Write(chunk, 0, read);
            }
            bytes = buffer.ToArray();
        }

        // If we got an unsupported format (webp/avif), try once more with an Unsplash jpg-normalized URL.
        var ctLower = contentType.ToLowerInvariant();
        var isUnsupported =
            ctLower.Contains("image/webp") ||
            ctLower.Contains("image/avif") ||
            LooksLikeWebP(bytes) ||
            LooksLikeAvif(bytes);

        if (isUnsupported &&
            requestUri.Host.EndsWith("unsplash.com", StringComparison.OrdinalIgnoreCase) &&
            attempt < 2)
        {
            requestUri = NormalizeUnsplashForJpg(requestUri);
            continue;
        }

        // If it's still unsupported after retry, fail explicitly (client will keep its placeholder/fallback).
        if (isUnsupported)
            return Results.StatusCode(415);
        if (bytes.Length > 0)
        {
            cache.Set(
                cacheKey,
                (bytes, contentType),
                new MemoryCacheEntryOptions
                {
                    SlidingExpiration = TimeSpan.FromHours(2)
                });
        }
        return Results.File(bytes, contentType);
    }

    return Results.StatusCode(429);
});

// Debug helper: verify env/config keys are visible to API process (does NOT return the key).
// Only exposed in Development so a deployed API does not reveal its configuration.
if (app.Environment.IsDevelopment())
app.MapGet("/api/debug/keys", (IConfiguration config) =>
{
    var envUnsplash = Environment.GetEnvironmentVariable("UNSPLASH_ACCESS_KEY") ?? "";
    var cfgUnsplash = config["Unsplash:AccessKey"] ?? "";

    var envSerp = Environment.GetEnvironmentVariable("SERPAPI_API_KEY") ?? "";
    var cfgSerp = config["SerpApi:ApiKey"] ?? "";

    return Results.Ok(new
    {
        unsplash = new
        {
            envPresent = !string.IsNullOrWhiteSpace(envUnsplash),
            envLength = envUnsplash.Length,
            configPresent = !string.IsNullOrWhiteSpace(cfgUnsplash),
            configLength = cfgUnsplash.Length
        },
        serpApi = new
        {
            envPresent = !string.IsNullOrWhiteSpace(envSerp),
            envLength = envSerp.Length,
            configPresent = !string.IsNullOrWhiteSpace(cfgSerp),
            configLength = cfgSerp.Length
        }
    });
});

app.Run();

static async Task<IResult> RequestPasswordResetAsync(
    PasswordResetRequestApiModel body,
    IPasswordResetFlow flow,
    CancellationToken cancellationToken)
{
    try
    {
        var sent = await flow.RequestResetAsync(body.EmailOrUsername, cancellationToken);
        return Results.Ok(new PasswordResetRequestApiResponse { CodeSent = sent });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new PasswordResetErrorApiResponse { Error = ex.Message });
    }
    catch (Twilio.Exceptions.ApiException ex)
    {
        return Results.BadRequest(new PasswordResetErrorApiResponse
        {
            Error = "SMS could not be sent (Twilio). Server: " + ex.Message
        });
    }
}

static async Task<IResult> ConfirmPasswordResetAsync(
    PasswordResetConfirmApiModel body,
    IPasswordResetFlow flow,
    CancellationToken cancellationToken)
{
    try
    {
        await flow.ConfirmResetAsync(body.EmailOrUsername, body.OtpCode, body.NewPassword, cancellationToken);
        return Results.NoContent();
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(new PasswordResetErrorApiResponse { Error = ex.Message });
    }
}

static IResult ResetPasswordPage(HttpRequest request)
{
    var token = request.Query["token"].ToString();
    var safeToken = WebUtility.HtmlEncode(token ?? "");
    var error = request.Query["error"].ToString();
    var safeError = string.IsNullOrWhiteSpace(error) ? "" : WebUtility.HtmlEncode(error);

    var html = $@"
<!doctype html>
<html lang=""ro"">
<head>
  <meta charset=""utf-8"" />
  <meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
  <title>Resetare parolă</title>
  <style>
    body {{ font-family: system-ui, -apple-system, Segoe UI, Roboto, Arial, sans-serif; background:#0B1220; margin:0; padding:28px; color:#E2E8F0; }}
    .card {{ max-width:520px; margin:0 auto; background:rgba(255,255,255,.10); border:1px solid rgba(255,255,255,.18); border-radius:16px; padding:20px; }}
    h1 {{ margin:0 0 10px 0; font-size:22px; color:#fff; }}
    p {{ margin:0 0 18px 0; opacity:.9; }}
    .error {{ margin: 0 0 14px 0; padding: 10px 12px; border-radius: 12px; background: rgba(248,113,113,.14); border:1px solid rgba(248,113,113,.25); color:#FCA5A5; font-size:13px; }}
    label {{ display:block; font-size:12px; font-weight:600; margin:12px 0 6px; }}
    input {{ width:100%; height:38px; border-radius:12px; border:1px solid #334155; padding:0 12px; font-size:14px; }}
    button {{ margin-top:16px; width:100%; height:40px; border-radius:12px; border:1px solid rgba(255,255,255,.25); background:rgba(255,255,255,.15); color:#fff; font-weight:700; cursor:pointer; }}
    .muted {{ font-size:12px; opacity:.8; }}
  </style>
  </head>
<body>
  <div class=""card"">
    <h1>Resetare parolă</h1>
    <p>Setează o parolă nouă pentru contul tău.</p>
    {(string.IsNullOrWhiteSpace(safeError) ? "" : $@"<div class=""error"">{safeError}</div>")}
    <form method=""post"" action=""/reset-password"">
      <input type=""hidden"" name=""token"" value=""{safeToken}"" />
      <label>Parolă nouă</label>
      <input type=""password"" name=""newPassword"" required minlength=""8"" />
      <label>Confirmă parola</label>
      <input type=""password"" name=""confirmPassword"" required minlength=""8"" />
      <button type=""submit"">Resetează parola</button>
      <div class=""muted"" style=""margin-top:10px;"">Dacă linkul a expirat, cere unul nou din aplicație.</div>
    </form>
  </div>
</body>
</html>";

    return Results.Content(html, "text/html; charset=utf-8");
}

static async Task<IResult> ResetPasswordSubmit(
    HttpRequest request,
    IDbContextFactory<TravelAgencyDbContext> dbFactory,
    CancellationToken cancellationToken)
{
    var form = await request.ReadFormAsync(cancellationToken);
    var token = (form["token"].ToString() ?? "").Trim();
    var newPassword = form["newPassword"].ToString() ?? "";
    var confirm = form["confirmPassword"].ToString() ?? "";

    if (string.IsNullOrWhiteSpace(token))
        return Results.Content(SimpleMessage("Token lipsă sau invalid."), "text/html; charset=utf-8", statusCode: 400);
    if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 8)
        return Results.Redirect($"/reset-password?token={Uri.EscapeDataString(token)}&error={Uri.EscapeDataString("Parola trebuie să aibă minim 8 caractere.")}");
    if (!string.Equals(newPassword, confirm, StringComparison.Ordinal))
        return Results.Redirect($"/reset-password?token={Uri.EscapeDataString(token)}&error={Uri.EscapeDataString("Parolele nu se potrivesc.")}");

    using var db = dbFactory.CreateDbContext();

    var now = DateTime.UtcNow;
    var tokenHash = HashToken(token);

    var linkToken = await db.PasswordResetLinkTokens
        .Where(t => t.TokenHash == tokenHash && t.ConsumedAtUtc == null && t.ExpiresAtUtc > now)
        .OrderByDescending(t => t.CreatedAtUtc)
        .FirstOrDefaultAsync(cancellationToken);

    if (linkToken == null)
        return Results.Content(SimpleMessage("Link invalid sau expirat. Te rog cere un link nou din aplicație."), "text/html; charset=utf-8", statusCode: 400);

    var user = await db.Users.FirstOrDefaultAsync(u => u.Id == linkToken.UserId, cancellationToken);
    if (user == null)
        return Results.Content(SimpleMessage("Link invalid."), "text/html; charset=utf-8", statusCode: 400);

    user.PasswordHash = PasswordHasher.Hash(newPassword);
    linkToken.ConsumedAtUtc = now;
    await db.SaveChangesAsync(cancellationToken);

    return Results.Content(SimpleMessage("Parola a fost schimbată cu succes. Te poți întoarce în aplicație și te poți autentifica."), "text/html; charset=utf-8");
}

static string HashToken(string token)
{
    using var sha256 = SHA256.Create();
    var bytes = Encoding.UTF8.GetBytes(token ?? "");
    var hashBytes = sha256.ComputeHash(bytes);
    return Convert.ToBase64String(hashBytes);
}

static string SimpleMessage(string message)
{
    var msg = WebUtility.HtmlEncode(message ?? "");
    return $@"
<!doctype html>
<html lang=""ro""><head><meta charset=""utf-8"" /><meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
<title>Resetare parolă</title>
<style>
 body {{ font-family: system-ui, -apple-system, Segoe UI, Roboto, Arial, sans-serif; background:#0B1220; color:#E2E8F0; padding:28px; }}
 .card {{ max-width:520px; margin:0 auto; background:rgba(255,255,255,.10); border:1px solid rgba(255,255,255,.18); border-radius:16px; padding:20px; }}
 h1 {{ margin:0 0 10px 0; font-size:22px; color:#fff; }}
 p {{ margin:0; opacity:.9; }}
</style></head>
<body><div class=""card""><h1>Resetare parolă</h1><p>{msg}</p></div></body></html>";
}

static string BuildConnectionString(IConfiguration configuration)
{
    var baseConn = configuration.GetConnectionString("TravelAgencyDb")
        ?? throw new InvalidOperationException("Set ConnectionStrings:TravelAgencyDb in appsettings or user secrets.");

    var password = Environment.GetEnvironmentVariable("TRAVEL_AGENCY_DB_PASSWORD");
    if (!string.IsNullOrWhiteSpace(password))
    {
        var merged = new NpgsqlConnectionStringBuilder(baseConn)
        {
            Password = password
        };
        return merged.ConnectionString;
    }

    var parsed = new NpgsqlConnectionStringBuilder(baseConn);
    if (string.IsNullOrWhiteSpace(parsed.Password))
    {
        throw new InvalidOperationException(
            "Database password missing: include Password in ConnectionStrings:TravelAgencyDb or set TRAVEL_AGENCY_DB_PASSWORD.");
    }

    return baseConn;
}

sealed record AssistantChatRequest(string? ConversationId, string? Message);

// Lets the integration tests host the API in memory (WebApplicationFactory<Program>).
public partial class Program;
