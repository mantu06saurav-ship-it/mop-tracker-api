using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MopTracker.Api.Infrastructure;

public sealed record CurrentUser(long UserId, string Email, string Role);

/// <summary>HS256 JWTs with the same payload the FastAPI backend issued
/// (<c>userId</c>, <c>email</c>, <c>role</c>, <c>iat</c>, <c>exp</c>), and bcrypt passwords
/// compatible with the existing dbo.Users hashes.</summary>
public sealed class AuthService(AppSettings settings)
{
    public static readonly string[] UserRoles = ["Super Admin", "Manager", "Viewer"];
    public static readonly string[] AdminRoles = ["Super Admin"];
    private const int BcryptRounds = 10; // matches the original Node app's bcryptjs cost factor

    private readonly JsonWebTokenHandler _handler = new() { SetDefaultTimesOnTokenCreation = false };
    private SymmetricSecurityKey Key => new(Encoding.UTF8.GetBytes(settings.Jwt.Secret));

    public static string HashPassword(string password) => BCrypt.Net.BCrypt.HashPassword(password, BcryptRounds);

    public static bool VerifyPassword(string password, string? hash)
    {
        if (string.IsNullOrEmpty(hash)) return false;
        try { return BCrypt.Net.BCrypt.Verify(password, hash); }
        catch (BCrypt.Net.SaltParseException) { return false; }
    }

    public string CreateToken(long userId, string email, string role)
    {
        var now = DateTime.UtcNow;
        return _handler.CreateToken(new SecurityTokenDescriptor
        {
            Claims = new Dictionary<string, object> { ["userId"] = userId, ["email"] = email, ["role"] = role },
            IssuedAt = now,
            Expires = now.AddMinutes(settings.Jwt.ExpiresMinutes),
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
        });
    }

    /// <summary>Validates a token; throws a 401 ApiException ("Token expired" / "Invalid token").</summary>
    public async Task<CurrentUser> DecodeAsync(string token, bool distinguishExpired = true)
    {
        var result = await _handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            IssuerSigningKey = Key,
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        });
        if (!result.IsValid)
        {
            if (distinguishExpired && result.Exception is SecurityTokenExpiredException)
                throw new ApiException(401, "Token expired");
            throw new ApiException(401, "Invalid token");
        }
        var jwt = (JsonWebToken)result.SecurityToken;
        try
        {
            return new CurrentUser(
                jwt.GetPayloadValue<long>("userId"),
                jwt.GetPayloadValue<string>("email"),
                jwt.GetPayloadValue<string>("role"));
        }
        catch (Exception)
        {
            throw new ApiException(401, "Invalid token");
        }
    }

    /// <summary>The bearer token from the request, or null.</summary>
    public static string? BearerToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return null;
        var token = header[7..].Trim();
        return token.Length == 0 ? null : token;
    }

    public async Task<CurrentUser> RequireUserAsync(HttpContext context)
    {
        var token = BearerToken(context) ?? throw new ApiException(401, "Missing bearer token");
        return await DecodeAsync(token);
    }

    public async Task<CurrentUser> RequireAdminAsync(HttpContext context)
    {
        var user = await RequireUserAsync(context);
        if (!AdminRoles.Contains(user.Role)) throw new ApiException(403, "Super Admin role required");
        return user;
    }
}
