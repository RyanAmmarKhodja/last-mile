using System.Security.Claims;

namespace LastMile.TestKit;

/// <summary>
/// Builds the <see cref="ClaimsPrincipal"/> ("who is calling") that the services receive.
/// </summary>
/// <remarks>
/// It must look exactly like what the JWT middleware produces in production: claim types "sub" / "role" / "scope",
/// and role values in capitals. These strings are written out on purpose instead of reusing a service's constants:
/// they are AuthService's token format, shared by every service. If one service changed its constant by mistake,
/// a test using that same constant would change with it and stay green.
/// </remarks>
public static class TestUsers
{
    public static ClaimsPrincipal Client(Guid userId) => Human(userId, "CLIENT");
    public static ClaimsPrincipal Driver(Guid userId) => Human(userId, "DRIVER");
    public static ClaimsPrincipal Admin(Guid? userId = null) => Human(userId ?? Guid.NewGuid(), "ADMIN");

    /// <summary>
    /// Another SERVICE calling us (M2M = machine to machine). It has scopes but no role, and its "sub" is a client id,
    /// not a user id.
    /// </summary>
    public static ClaimsPrincipal Service(params string[] scopes) => Principal(
        new Claim("sub", "some-service"),
        new Claim("client_id", "some-service"),
        new Claim("scope", string.Join(' ', scopes))); // OAuth puts all scopes in ONE space-separated claim

    private static ClaimsPrincipal Human(Guid userId, string role) =>
        Principal(new Claim("sub", userId.ToString()), new Claim("role", role));

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "Test", nameType: "sub", roleType: "role"));
}
