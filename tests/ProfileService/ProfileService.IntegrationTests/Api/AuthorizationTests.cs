using System.Net;
using LastMile.Profile.IntegrationTests.Infrastructure;

namespace LastMile.Profile.IntegrationTests.Api;

// =====================================================================================================================
// WHO MAY CALL WHAT: the permission matrix, as a test
// ---------------------------------------------------------------------------------------------------------------------
// [Authorize] attributes and policies live in controllers and Program.cs, where unit tests can't see them. One [Theory]
// turns the access table of documents/ProfileService/ProfileService.md §7 into tests: one row = one line of the spec.
//
//   401 Unauthorized = "I don't know who you are" (no token, or an invalid one)
//   403 Forbidden    = "I know who you are, and you may not do this"
//
// The ids in the URLs don't exist. That's on purpose: 404 means the caller WAS allowed in and then nothing was found.
// =====================================================================================================================

public class AuthorizationTests(ProfileApiFactory factory) : ProfileIntegrationTest(factory)
{
    private const string AnyId = "00000000-0000-0000-0000-000000000001";

    [Theory]
    //           caller            path                                        expected
    [InlineData("anonymous",       "/api/v1/profiles/clients/me",              HttpStatusCode.Unauthorized)]
    [InlineData("anonymous",       "/api/v1/profiles/admins",                  HttpStatusCode.Unauthorized)]
    [InlineData("CLIENT",          "/api/v1/profiles/clients/me",              HttpStatusCode.NotFound)] // allowed in
    [InlineData("CLIENT",          "/api/v1/profiles/clients",                 HttpStatusCode.Forbidden)]
    [InlineData("CLIENT",          "/api/v1/profiles/admins",                  HttpStatusCode.Forbidden)]
    [InlineData("DRIVER",          "/api/v1/profiles/clients/me",              HttpStatusCode.Forbidden)]
    [InlineData("DRIVER",          "/api/v1/profiles/clients/" + AnyId,        HttpStatusCode.Forbidden)]
    [InlineData("ADMIN",           "/api/v1/profiles/clients",                 HttpStatusCode.OK)]
    [InlineData("ADMIN",           "/api/v1/profiles/admins",                  HttpStatusCode.OK)]
    [InlineData("ADMIN",           "/api/v1/profiles/clients/" + AnyId,        HttpStatusCode.NotFound)]
    [InlineData("profiles:read",   "/api/v1/profiles/clients",                 HttpStatusCode.OK)]
    [InlineData("profiles:read",   "/api/v1/profiles/clients/by-user/" + AnyId, HttpStatusCode.NotFound)]
    [InlineData("profiles:read",   "/api/v1/profiles/admins",                  HttpStatusCode.Forbidden)]
    [InlineData("fleet:read",      "/api/v1/profiles/clients",                 HttpStatusCode.Forbidden)]
    public async Task Get_AccessMatrix(string caller, string path, HttpStatusCode expected)
    {
        var token = caller switch
        {
            "anonymous" => null,
            _ when caller.Contains(':') => TestTokens.Service("profile-service", caller), // another service, with that scope
            _ => TestTokens.User(Guid.NewGuid(), caller)
        };

        var response = await Factory.CreateClient().WithToken(token).GetAsync(path);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task TokenIssuedForAnotherService_IsRejected()
    {
        // Right issuer, right signature, right scope, but requested for fleet-service. Without the audience check, a
        // compromised FleetService could replay the tokens it receives against ProfileService.
        var token = TestTokens.Service("fleet-service", "profiles:read");

        var response = await Factory.CreateClient().WithToken(token).GetAsync("/api/v1/profiles/clients");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Health_IsPublic_AndHealthy() =>
        Assert.Equal("Healthy", await Factory.CreateClient().GetStringAsync("/health"));
}
