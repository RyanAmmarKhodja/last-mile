using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace LastMile.Shipments.IntegrationTests.Infrastructure;

// =====================================================================================================================
// WIREMOCK STUBS: fake AuthService / ProfileService / FleetService over REAL HTTP
// ---------------------------------------------------------------------------------------------------------------------
// Unit tests faked the HttpMessageHandler in-process. Here the app's real, DI-configured HttpClients make real HTTP
// calls over localhost to WireMock, so we also exercise what only exists in Program.cs:
//   * base URLs from configuration, the 1-second timeout,
//   * the M2MTokenHandler that fetches a client-credentials token and adds "Authorization: Bearer ..." to each call.
//
// A stub = "WHEN a request matches X, THEN respond with Y":
//     server.Given(Request.Create().WithPath(...).UsingGet())        ← the WHEN
//           .RespondWith(Response.Create().WithBodyAsJson(...));     ← the THEN
// Anything not stubbed gets WireMock's default 404, which the real clients turn into "not found" (null).
//
// The bodies are anonymous objects with camelCase names, written to look like the OTHER service's JSON, not like
// ShipmentService's C# records. That's deliberate: the JSON on the wire is the real contract between services.
// =====================================================================================================================

public static class DownstreamStubs
{
    public const string M2MToken = "m2m-test-token";

    /// <summary>AuthService's OAuth client-credentials endpoint, used by M2MTokenProvider before any downstream call.</summary>
    public static void M2MTokenEndpoint(WireMockServer server) =>
        server.Given(Request.Create().WithPath("/api/v1/auth/m2m/token").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithBodyAsJson(new { access_token = M2MToken, token_type = "Bearer", expires_in = 3600 }));

    /// <summary>ProfileService knows this client, by profile id and by user id.</summary>
    public static void ClientProfile(WireMockServer server, Guid id, Guid userId, string address, string status = "ACTIVE")
    {
        var body = new { id, userId, firstName = "Test", lastName = "Client", address, status };
        foreach (var path in new[] { $"/api/v1/profiles/clients/{id}", $"/api/v1/profiles/clients/by-user/{userId}" })
            server.Given(Request.Create().WithPath(path).UsingGet())
                .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(body));
    }

    /// <summary>AuthService's email lookup finds this account.</summary>
    public static void Account(WireMockServer server, string email, Guid userId, string role = "CLIENT", bool isActive = true) =>
        server.Given(Request.Create().WithPath("/api/v1/users/lookup").WithParam("email", email).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new { id = userId, role, isActive }));

    /// <summary>FleetService knows this driver (available, with a vehicle of the given capacity).</summary>
    public static void Driver(WireMockServer server, Guid driverId, Guid userId, decimal capacityKg = 500m) =>
        server.Given(Request.Create().WithPath($"/api/v1/fleet/drivers/{driverId}").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                id = driverId, userId, isAvailable = true, status = "ACTIVE",
                vehicle = new { id = Guid.NewGuid(), licensePlate = "TEST-001", capacityKg }
            }));

    /// <summary>Any request to this path fails with the given status (simulates an outage).</summary>
    public static void Failing(WireMockServer server, string pathPrefix, int status = 500) =>
        server.Given(Request.Create().WithPath(p => p.StartsWith(pathPrefix)))
            .AtPriority(0) // the lowest number wins: beats any other stub for the same path
            .RespondWith(Response.Create().WithStatusCode(status));

    /// <summary>Requests to this path take longer than the app's HttpClient timeout (1 s in tests).</summary>
    public static void Slow(WireMockServer server, string pathPrefix) =>
        server.Given(Request.Create().WithPath(p => p.StartsWith(pathPrefix)))
            .AtPriority(0)
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(3)));
}
