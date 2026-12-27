using System.Net;
using System.Net.Http.Json;
using LastMile.Tracking.DTOs;
using LastMile.Tracking.IntegrationTests.Infrastructure;
using LastMile.Tracking.Services;
using Microsoft.AspNetCore.Hosting;

namespace LastMile.Tracking.IntegrationTests.Api;

public class TelemetryAndLiveMapTests(TrackingApiFactory factory) : TrackingIntegrationTest(factory)
{
    // ---- From a phone to the map ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Ping_AppearsOnTheLiveMap_WithTheShipmentAddedByTheServer()
    {
        var (driver, shipment) = await GivenDelivery();

        Assert.Equal(HttpStatusCode.NoContent, (await Ping(driver, 36.75, 3.05)).StatusCode);

        var live = Assert.Single(await AsAdmin().GetAsync($"{Api}/live").ReadAsync<List<LivePositionDto>>());
        Assert.Equal((driver.DriverId, 36.75, 3.05), (live.DriverId, live.Latitude, live.Longitude));
        Assert.Equal((shipment.ShipmentId, shipment.TrackingNumber, shipment.VehicleId),
            (live.ShipmentId, live.TrackingNumber, live.VehicleId));
    }

    [Fact]
    public async Task Ping_ArrivingLate_DoesNotMoveTheDriverBackwards()
    {
        // Phones lose the network and resend old pings. The check happens inside a Lua script in Redis, so that two app servers
        // can't interfere with each other. Only a test with a real Redis can verify it.
        var driver = await GivenDriver();
        await Ping(driver, lat: 36.80, secondsAgo: 0);

        var late = await Ping(driver, lat: 36.70, secondsAgo: 60);

        Assert.Equal(HttpStatusCode.NoContent, late.StatusCode); // not an error for the phone
        var me = await AsDriver(driver.UserId).GetAsync($"{Api}/drivers/me/live").ReadAsync<LivePositionDto>();
        Assert.Equal(36.80, me.Latitude);
    }

    [Fact]
    public async Task Ping_ExpiresByItself()
    {
        var driver = await GivenDriver();
        await Ping(driver);

        // We don't wait 10 minutes: we check that Redis was TOLD to forget the position after 10 minutes.
        var ttl = await Factory.Redis.KeyTimeToLiveAsync(LivePositionStore.DriverKey(driver.DriverId));
        Assert.InRange(ttl!.Value, TimeSpan.FromMinutes(9), TimeSpan.FromMinutes(10));
    }

    [Fact]
    public async Task Ping_OffShift_Returns409()
    {
        var driver = await GivenDriver(available: false);
        Assert.Equal(HttpStatusCode.Conflict, (await Ping(driver)).StatusCode);
    }

    [Fact]
    public async Task Batch_FromTheGateway_CountsEachOutcome()
    {
        var driver = await GivenDriver();
        var now = DateTimeOffset.UtcNow;
        object P(double lat, int secondsAgo) => new
        {
            driverId = driver.DriverId, latitude = lat, longitude = 3.05, timestamp = now.AddSeconds(-secondsAgo)
        };

        var result = await AsGateway().PostAsJsonAsync($"{Api}/telemetry/batch",
            new { pings = new[] { P(36.1, 2), P(36.2, 1), P(36.3, 60), P(999, 0) } }).ReadAsync<PingBatchResultDto>();

        Assert.Equal((2, 1), (result.Accepted, result.Ignored));
        Assert.Equal(3, Assert.Single(result.Rejected).Index);
    }

    [Fact]
    public async Task Nearby_ReturnsDriversInTheRadius_ClosestFirst()
    {
        var (near, nearer, far) = (await GivenDriver(), await GivenDriver(), await GivenDriver());
        await Ping(near, 36.760, 3.05);   // about 1.1 km north
        await Ping(nearer, 36.755, 3.05); // about 0.6 km north
        await Ping(far, 35.70, -0.63);    // Oran, about 350 km away

        var hits = await AsAdmin().GetAsync($"{Api}/live/nearby?lat=36.75&lon=3.05&radiusKm=5").ReadAsync<List<NearbyPositionDto>>();

        Assert.Equal([nearer.DriverId, near.DriverId], hits.Select(h => h.Position.DriverId));
        Assert.Equal(0.556, hits[0].DistanceKm, tolerance: 0.02); // 0.005° of latitude. Distances are approximate: use a tolerance
    }

    // ---- Who may call what -------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("anonymous",       "/live",         HttpStatusCode.Unauthorized)]
    [InlineData("CLIENT",          "/live",         HttpStatusCode.Forbidden)]
    [InlineData("DRIVER",          "/live",         HttpStatusCode.Forbidden)]
    [InlineData("ADMIN",           "/live",         HttpStatusCode.OK)]
    [InlineData("tracking:read",   "/live",         HttpStatusCode.OK)]
    [InlineData("tracking:ingest", "/live",         HttpStatusCode.Forbidden)] // may write positions, not read them
    [InlineData("tracking:read",   "/live/stream",  HttpStatusCode.Forbidden)]
    [InlineData("anonymous",       "/track/LM-NOPE", HttpStatusCode.NotFound)] // public: anonymous callers get in
    public async Task Get_AccessMatrix(string caller, string path, HttpStatusCode expected) =>
        Assert.Equal(expected, (await As(caller).GetAsync(Api + path)).StatusCode);

    [Theory]
    [InlineData("CLIENT")]
    [InlineData("ADMIN")] // not even an admin may invent positions
    [InlineData("tracking:read")]
    public async Task Post_Telemetry_IsForDriversAndTheGatewayOnly(string caller)
    {
        var body = new { latitude = 36, longitude = 3, timestamp = DateTimeOffset.UtcNow };
        Assert.Equal(HttpStatusCode.Forbidden, (await As(caller).PostAsJsonAsync($"{Api}/telemetry", body)).StatusCode);
    }

    [Fact]
    public async Task DriverPosition_AColleagueCannotSeeIt()
    {
        var (driver, colleague) = (await GivenDriver(), await GivenDriver());
        await Ping(driver);

        var response = await AsDriver(colleague.UserId).GetAsync($"{Api}/drivers/{driver.DriverId}/live");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private HttpClient As(string caller) => Factory.CreateClient().WithToken(caller switch
    {
        "anonymous" => null,
        _ when caller.Contains(':') => TestTokens.Service("tracking-service", caller),
        _ => TestTokens.User(Guid.NewGuid(), caller)
    });

    // ---- When Redis is down (NFR-3) ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RedisDown_LiveFeaturesAnswer503_AndHistoryKeepsWorking()
    {
        // A second copy of the app, whose only difference is a Redis address where nobody listens. Better than stopping the
        // shared container, which would disturb every test that comes next.
        await using var app = Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:Redis", "localhost:1,abortConnect=false,connectTimeout=200,syncTimeout=500,asyncTimeout=500");
            b.UseSetting("Kafka:Consumer:GroupId", "redis-down-test"); // don't take messages from the main app's consumer
        });
        var driver = await GivenDriver();
        var http = app.CreateClient().WithToken(TestTokens.User(driver.UserId, "DRIVER"));

        var ping = await http.PostAsJsonAsync($"{Api}/telemetry",
            new { latitude = 36, longitude = 3, timestamp = DateTimeOffset.UtcNow });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ping.StatusCode); // "try again later", not 500 "we have a bug"
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{Api}/drivers/me/history")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.GetAsync("/health")).StatusCode);
    }
}
