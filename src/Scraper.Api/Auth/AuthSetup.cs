using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Scraper.Data;
using Scraper.Data.Entities;

namespace Scraper.Api.Auth;

public static class Roles
{
    public const string Admin = "admin";
    public const string Viewer = "viewer";
}

public static class Policies
{
    /// <summary>Read-only endpoints: viewers and admins.</summary>
    public const string Viewer = "viewer";

    /// <summary>Managing crawls and failed jobs: admins only.</summary>
    public const string Admin = "admin";
}

/// <summary>Auth settings from the "Auth" section (env: Auth__JwtKey, Auth__AdminPassword, ...).</summary>
public sealed class AuthOptions
{
    public const string Section = "Auth";

    /// <summary>HMAC key for signing tokens, at least 32 characters. Must come from the environment.</summary>
    public string JwtKey { get; set; } = string.Empty;

    public string Issuer { get; set; } = "scraper-api";

    public int TokenMinutes { get; set; } = 480;

    public string AdminUser { get; set; } = "admin";

    public string AdminPassword { get; set; } = string.Empty;

    public string ViewerUser { get; set; } = "viewer";

    public string ViewerPassword { get; set; } = string.Empty;
}

public static class AuthSetup
{
    public static IServiceCollection AddScraperAuth(this IServiceCollection services, IConfiguration config)
    {
        var options = config.GetSection(AuthOptions.Section).Get<AuthOptions>() ?? new AuthOptions();
        if (Encoding.UTF8.GetByteCount(options.JwtKey) < 32)
        {
            throw new InvalidOperationException("Auth:JwtKey must be set (at least 32 characters). See .env.example.");
        }

        services.Configure<AuthOptions>(config.GetSection(AuthOptions.Section));
        services.AddSingleton<TokenService>();
        services.AddScoped<UserService>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = options.Issuer,
                    ValidAudience = options.Issuer,
                    IssuerSigningKey = TokenService.Key(options.JwtKey),
                    NameClaimType = "name",
                    RoleClaimType = "role",
                    ClockSkew = TimeSpan.FromMinutes(1),
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.Viewer, p => p.RequireRole(Roles.Viewer, Roles.Admin))
            .AddPolicy(Policies.Admin, p => p.RequireRole(Roles.Admin));

        return services;
    }
}

/// <summary>Issues signed JWT access tokens carrying the user's name and role.</summary>
public sealed class TokenService(IOptions<AuthOptions> options)
{
    public static SymmetricSecurityKey Key(string secret) => new(Encoding.UTF8.GetBytes(secret));

    public (string Token, DateTimeOffset ExpiresAt) Create(AppUser user)
    {
        var o = options.Value;
        var expires = DateTimeOffset.UtcNow.AddMinutes(o.TokenMinutes);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = o.Issuer,
            Audience = o.Issuer,
            Expires = expires.UtcDateTime,
            Subject = new ClaimsIdentity([new Claim("name", user.UserName), new Claim("role", user.Role)]),
            SigningCredentials = new SigningCredentials(Key(o.JwtKey), SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }
}

/// <summary>Checks passwords (PBKDF2 hashes via ASP.NET Core's PasswordHasher) and seeds the two users.</summary>
public sealed class UserService(ScraperDbContext db, IOptions<AuthOptions> options, ILogger<UserService> logger)
{
    private readonly PasswordHasher<AppUser> _hasher = new();

    public async Task<AppUser?> ValidateAsync(string userName, string password, CancellationToken ct)
    {
        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName == userName, ct);
        if (user is null)
        {
            return null;
        }

        return _hasher.VerifyHashedPassword(user, user.PasswordHash, password) == PasswordVerificationResult.Failed ? null : user;
    }

    /// <summary>Creates the admin and viewer accounts from configuration, or updates their password.</summary>
    public async Task SeedAsync(CancellationToken ct)
    {
        var o = options.Value;
        await UpsertAsync(o.AdminUser, o.AdminPassword, Roles.Admin, ct);
        await UpsertAsync(o.ViewerUser, o.ViewerPassword, Roles.Viewer, ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task UpsertAsync(string userName, string password, string role, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            logger.LogWarning("No password configured for '{User}'; the account is not created", userName);
            return;
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.UserName == userName, ct);
        if (user is null)
        {
            user = new AppUser { UserName = userName, Role = role, PasswordHash = string.Empty };
            db.Users.Add(user);
        }

        user.Role = role;
        if (string.IsNullOrEmpty(user.PasswordHash) ||
            _hasher.VerifyHashedPassword(user, user.PasswordHash, password) == PasswordVerificationResult.Failed)
        {
            user.PasswordHash = _hasher.HashPassword(user, password);
        }
    }
}
