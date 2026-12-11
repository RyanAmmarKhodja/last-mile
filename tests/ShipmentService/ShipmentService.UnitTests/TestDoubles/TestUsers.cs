using System.Security.Claims;
using LastMile.Shipments.Enums;

namespace LastMile.Shipments.UnitTests.TestDoubles;

/// <summary>
/// Builds the <see cref="ClaimsPrincipal"/> ("who is calling") that ShipmentService receives.
/// </summary>
/// <remarks>
/// In production, the JWT middleware builds this from the access token. Program.cs configures it with
/// <c>NameClaimType = "sub"</c> and <c>RoleClaimType = "role"</c> and <c>MapInboundClaims = false</c>.
/// We must build it the SAME way, otherwise <c>actor.IsInRole("ADMIN")</c> silently returns false.
///
/// Lesson learned from the first draft of these tests: it used <c>ClaimTypes.Role</c> with the value "Admin".
/// That compiles fine but never matches, because the service checks the claim type "role" and the value "ADMIN".
/// A test that sets up its inputs differently from production can pass while proving nothing.
/// </remarks>
public static class TestUsers
{
    public static ClaimsPrincipal Client(Guid userId) => User(userId, Roles.Client);
    public static ClaimsPrincipal Driver(Guid userId) => User(userId, Roles.Driver);
    public static ClaimsPrincipal Admin(Guid? userId = null) => User(userId ?? Guid.NewGuid(), Roles.Admin);

    private static ClaimsPrincipal User(Guid userId, string role)
    {
        var claims = new[]
        {
            new Claim(TokenClaims.Subject, userId.ToString()),
            new Claim(TokenClaims.Role, role)
        };
        // The 2nd argument ("Test") marks the identity as authenticated; the last two mirror Program.cs.
        var identity = new ClaimsIdentity(claims, "Test", nameType: TokenClaims.Subject, roleType: TokenClaims.Role);
        return new ClaimsPrincipal(identity);
    }
}
