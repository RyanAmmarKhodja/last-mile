using System.Security.Cryptography;
using LastMile.Shipments.Enums;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace LastMile.Shipments.IntegrationTests.Infrastructure;

// =====================================================================================================================
// REAL JWTs, signed by a TEST key
// ---------------------------------------------------------------------------------------------------------------------
// In unit tests we handed ShipmentService a ready-made ClaimsPrincipal. Here we go through the real HTTP pipeline,
// so the caller must send a real "Authorization: Bearer <jwt>" header and the real JwtBearer middleware must accept it.
//
// In production AuthService signs tokens with its private RSA key, and ShipmentService downloads the PUBLIC key from
// AuthService's /.well-known/openid-configuration (JWKS). We can't call AuthService from a test, so:
//   1. we generate our own RSA key pair here, once per test run;
//   2. we sign tokens with it (exactly like AuthService would: RS256, same issuer, audience, claim names);
//   3. ShipmentApiFactory tells the app to trust this key instead of downloading AuthService's.
//
// Everything else stays real: signature check, issuer/audience/expiry validation, the "role" claim mapping and the
// [Authorize(Roles = ...)] attributes on the controller. That is the point: these tests would catch, for example,
// someone changing RoleClaimType in Program.cs, which the unit tests cannot see.
// =====================================================================================================================

public static class TestTokens
{
    // Must match appsettings.json "Jwt" section, or validation fails (that's what TokenValidationParameters checks).
    public const string Issuer = "https://auth.lastmile.internal";
    public const string UserAudience = "last-mile-api";

    /// <summary>The key the app is told to trust.</summary>
    public static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "integration-test-key" };

    /// <summary>A different key the app does NOT trust: for "forged token" tests.</summary>
    private static readonly RsaSecurityKey UntrustedKey = new(RSA.Create(2048)) { KeyId = "attacker-key" };

    public static string Client(Guid userId) => Create(userId, Roles.Client);
    public static string Driver(Guid userId) => Create(userId, Roles.Driver);
    public static string Admin() => Create(Guid.NewGuid(), Roles.Admin);

    public static string Create(Guid userId, string role, DateTime? expires = null, bool signWithUntrustedKey = false)
    {
        var now = DateTime.UtcNow;
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = UserAudience,
            // Same claim names AuthService puts in a user access token (see Enums/TokenClaims.cs).
            Claims = new Dictionary<string, object>
            {
                [TokenClaims.Subject] = userId.ToString(),
                [TokenClaims.Role] = role
            },
            // For an expired token, back-date NotBefore and IssuedAt too: a token can't expire before it's valid.
            NotBefore = (expires ?? now).AddMinutes(-10),
            IssuedAt = (expires ?? now).AddMinutes(-10),
            Expires = expires ?? now.AddMinutes(15),
            SigningCredentials = new SigningCredentials(signWithUntrustedKey ? UntrustedKey : SigningKey,
                SecurityAlgorithms.RsaSha256)
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }
}
