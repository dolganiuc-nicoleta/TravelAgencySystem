using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using TravelAgency.Core.Data;
using TravelAgency.Core.Services;

namespace TravelAgency.Api.Auth;

/// <summary>
/// Bearer-token authentication for the endpoints that act on behalf of a signed-in user
/// (the AI assistant and the MCP server). The desktop client exchanges the same credentials
/// it already uses for login for a short-lived JWT.
/// </summary>
public static class ApiAuth
{
    public const string Issuer = "TravelAgency.Api";
    public const string Audience = "TravelAgency.Clients";
    public const string AssistantRoles = "Client,Agent";
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(8);

    public static IServiceCollection AddTravelAgencyAuth(this IServiceCollection services, IConfiguration config, ILogger logger)
    {
        var signingKey = LoadSigningKey(config, logger);
        services.AddSingleton(new TokenIssuer(signingKey));

        services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = Issuer,
                    ValidAudience = Audience,
                    IssuerSigningKey = signingKey,
                    NameClaimType = JwtRegisteredClaimNames.UniqueName,
                    RoleClaimType = "role",
                    ClockSkew = TimeSpan.FromMinutes(1)
                };
                // A token outlives changes an admin makes, so re-check the account on every request:
                // a blocked user or a changed role must lose access immediately, not after 8 hours.
                options.Events = new JwtBearerEvents { OnTokenValidated = EnsureAccountStillValidAsync };
            });

        services.AddAuthorization();
        return services;
    }

    private static async Task EnsureAccountStillValidAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        if (!int.TryParse(principal?.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId))
        {
            context.Fail("Invalid subject.");
            return;
        }

        var dbFactory = context.HttpContext.RequestServices.GetRequiredService<IDbContextFactory<TravelAgencyDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(context.HttpContext.RequestAborted);
        var user = await db.Users.AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => new { u.RoleName, u.IsBlocked })
            .FirstOrDefaultAsync(context.HttpContext.RequestAborted);

        var tokenRole = principal!.FindFirstValue("role");
        if (user == null || user.IsBlocked || !string.Equals(NormalizeRole(user.RoleName), tokenRole, StringComparison.Ordinal))
            context.Fail("Account is no longer allowed to use this token.");
    }

    /// <summary>Maps the stored role name onto the role names used in policies ("Client", "Agent", "Admin").</summary>
    public static string NormalizeRole(string? roleName) => (roleName ?? "").Trim().ToLowerInvariant() switch
    {
        "admin" => "Admin",
        "agent" => "Agent",
        _ => "Client" // same default as UserMapper
    };

    public static async Task<IResult> IssueTokenAsync(
        TokenRequest body,
        IDbContextFactory<TravelAgencyDbContext> dbFactory,
        TokenIssuer issuer,
        CancellationToken ct)
    {
        var email = (body.Email ?? "").Trim().ToLowerInvariant();
        if (email.Length == 0 || string.IsNullOrEmpty(body.Password))
            return Results.Unauthorized();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Email != null && u.Email.ToLower() == email, ct);

        // Same checks as the desktop login (AuthenticationService); one generic answer for every failure.
        if (user == null || user.IsBlocked || !PasswordHasher.Verify(body.Password, user.PasswordHash))
            return Results.Unauthorized();

        var role = NormalizeRole(user.RoleName);
        var (token, expires) = issuer.Create(user.Id, user.Username, role);
        return Results.Ok(new TokenResponse(token, expires, user.Username, role));
    }

    private static SymmetricSecurityKey LoadSigningKey(IConfiguration config, ILogger logger)
    {
        var configured = config["Auth:SigningKey"];
        if (string.IsNullOrWhiteSpace(configured))
            configured = Environment.GetEnvironmentVariable("TRAVEL_AGENCY_JWT_KEY");

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var bytes = Encoding.UTF8.GetBytes(configured);
            if (bytes.Length < 32)
                throw new InvalidOperationException("Auth:SigningKey must be at least 32 bytes long.");
            return new SymmetricSecurityKey(bytes);
        }

        // No key configured: generate one for this process. Tokens then stop working when the API restarts,
        // which is fine for local development (the desktop app signs in again on its next login).
        logger.LogWarning("Auth:SigningKey is not set; using a random signing key for this run.");
        return new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(64));
    }

    public sealed class TokenIssuer(SymmetricSecurityKey key)
    {
        private readonly SigningCredentials _credentials = new(key, SecurityAlgorithms.HmacSha256);

        public (string Token, DateTime ExpiresAtUtc) Create(int userId, string username, string role)
        {
            var expires = DateTime.UtcNow.Add(TokenLifetime);
            var token = new JwtSecurityToken(
                issuer: Issuer,
                audience: Audience,
                claims:
                [
                    new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
                    new Claim(JwtRegisteredClaimNames.UniqueName, username),
                    new Claim("role", role),
                    new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
                ],
                expires: expires,
                signingCredentials: _credentials);
            return (new JwtSecurityTokenHandler().WriteToken(token), expires);
        }
    }

    public sealed record TokenRequest(string? Email, string? Password);
    public sealed record TokenResponse(string Token, DateTime ExpiresAtUtc, string Username, string Role);
}

/// <summary>Helpers to read the signed-in user from a validated principal.</summary>
public static class ClaimsPrincipalExtensions
{
    public static int GetUserId(this ClaimsPrincipal user) =>
        int.Parse(user.FindFirstValue(JwtRegisteredClaimNames.Sub)!);

    public static string GetUsername(this ClaimsPrincipal user) =>
        user.FindFirstValue(JwtRegisteredClaimNames.UniqueName) ?? "";

    public static string GetRole(this ClaimsPrincipal user) =>
        user.FindFirstValue("role") ?? "";
}
