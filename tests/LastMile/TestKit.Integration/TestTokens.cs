using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace LastMile.TestKit.Integration;

/// <summary>
/// Real JWTs, in AuthService's format, signed with a key generated for this test run. <see cref="ServiceApiFactory{T,TDb}"/>
/// tells the app to trust that key. Everything else (signature, issuer, audience, expiry, role mapping) is checked by the
/// real middleware. See ShipmentService.IntegrationTests/Infrastructure/TestTokens.cs for the long explanation.
/// </summary>
public static class TestTokens
{
    public const string Issuer = "https://auth.lastmile.internal";
    public const string UserAudience = "last-mile-api";

    public static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "integration-test-key" };

    public static string User(Guid userId, string role, string audience = UserAudience) => Create(audience, new()
    {
        ["sub"] = userId.ToString(),
        ["role"] = role
    });

    /// <summary>
    /// A machine-to-machine token: scopes instead of a role. Its audience is the ONE service it was requested for,
    /// e.g. "profile-service"; any other service must refuse it.
    /// </summary>
    public static string Service(string audience, params string[] scopes) => Create(audience, new()
    {
        ["sub"] = "some-service",
        ["client_id"] = "some-service",
        ["scope"] = string.Join(' ', scopes)
    });

    private static string Create(string audience, Dictionary<string, object> claims) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(15),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256)
        });
}
