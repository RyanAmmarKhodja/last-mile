using System.Net;
using System.Net.Http.Json;
using LastMile.Fleet.IntegrationTests.Infrastructure;

namespace LastMile.Fleet.IntegrationTests.Api;

/// <summary>
/// The access table of documents/FleetService/FleetService.md §7. ProfileService's AuthorizationTests explains the idea:
/// 401 = unknown caller, 403 = known but not allowed, 404 = allowed in, nothing found.
/// </summary>
public class AuthorizationTests(FleetApiFactory factory) : FleetIntegrationTest(factory)
{
    private const string AnyId = "00000000-0000-0000-0000-000000000001";

    [Theory]
    [InlineData("anonymous",  Drivers,                   HttpStatusCode.Unauthorized)]
    [InlineData("anonymous",  Vehicles,                  HttpStatusCode.Unauthorized)]
    [InlineData("CLIENT",     Drivers,                   HttpStatusCode.Forbidden)]
    [InlineData("CLIENT",     Drivers + "/me",           HttpStatusCode.Forbidden)]
    [InlineData("CLIENT",     Vehicles + "/" + AnyId,    HttpStatusCode.Forbidden)]
    [InlineData("DRIVER",     Drivers + "/me",           HttpStatusCode.NotFound)]
    [InlineData("DRIVER",     Drivers,                   HttpStatusCode.Forbidden)] // not the whole list
    [InlineData("DRIVER",     Vehicles,                  HttpStatusCode.Forbidden)]
    [InlineData("ADMIN",      Drivers,                   HttpStatusCode.OK)]
    [InlineData("ADMIN",      Vehicles,                  HttpStatusCode.OK)]
    [InlineData("fleet:read", Drivers,                   HttpStatusCode.OK)]
    [InlineData("fleet:read", Drivers + "/" + AnyId,     HttpStatusCode.NotFound)]
    [InlineData("profiles:read", Drivers,                HttpStatusCode.Forbidden)]
    public async Task Get_AccessMatrix(string caller, string path, HttpStatusCode expected) =>
        Assert.Equal(expected, (await As(caller).GetAsync(path)).StatusCode);

    [Theory]
    [InlineData("DRIVER")]
    [InlineData("fleet:read")] // "read" must mean read
    public async Task ManagingVehicles_IsForAdminsOnly(string caller)
    {
        var body = new { licensePlate = "X-1", model = "Kangoo", capacityKg = 650 };

        Assert.Equal(HttpStatusCode.Forbidden, (await As(caller).PostAsJsonAsync(Vehicles, body)).StatusCode);
    }

    [Fact]
    public async Task Health_IsPublic_AndHealthy() =>
        Assert.Equal("Healthy", await Factory.CreateClient().GetStringAsync("/health"));

    private HttpClient As(string caller) => Factory.CreateClient().WithToken(caller switch
    {
        "anonymous" => null,
        _ when caller.Contains(':') => TestTokens.Service("fleet-service", caller),
        _ => TestTokens.User(Guid.NewGuid(), caller)
    });
}
