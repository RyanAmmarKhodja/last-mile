using System.Net;
using System.Text.Json;
using LastMile.Tracking.DTOs;
using LastMile.Tracking.IntegrationTests.Infrastructure;

namespace LastMile.Tracking.IntegrationTests.Api;

// =====================================================================================================================
// THE PUBLIC PAGE: no login, so every field matters
// ---------------------------------------------------------------------------------------------------------------------
// Anyone with a tracking number can call this. Decision T3: show the position only during the delivery, and never who the
// driver is. These tests look at the raw JSON rather than at a DTO. If someone adds a DriverId to the response,
// deserializing into the test's DTO could hide it; the list of JSON property names can't.
// =====================================================================================================================

public class PublicTrackingTests(TrackingApiFactory factory) : TrackingIntegrationTest(factory)
{
    [Fact]
    public async Task DuringADelivery_ShowsThePosition_AndNothingAboutTheDriver()
    {
        var (driver, shipment) = await GivenDelivery();
        await Ping(driver, 36.75, 3.05);

        var json = await Anonymous().GetStringAsync($"{Api}/track/{shipment.TrackingNumber.ToLowerInvariant()}");

        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("live").GetBoolean());
        Assert.Equal(["trackingNumber", "status", "live", "position"], Names(doc.RootElement));
        Assert.Equal(["latitude", "longitude", "recordedAt", "speedKmh", "headingDeg"], Names(doc.RootElement.GetProperty("position")));
        Assert.DoesNotContain(driver.DriverId.ToString(), json);
    }

    [Theory]
    [InlineData("CREATED")]
    [InlineData("DELIVERED")]
    [InlineData("CANCELLED")]
    public async Task OutsideADelivery_ThePositionIsHidden(string status)
    {
        var (driver, shipment) = await GivenDelivery();
        await Ping(driver); // there IS a live position, tagged with this shipment...
        await SetStatus(shipment, status);

        var result = await Anonymous().GetAsync($"{Api}/track/{shipment.TrackingNumber}").ReadAsync<PublicPositionDto>();

        Assert.Equal((status, false, null), (result.Status, result.Live, result.Position)); // ...and it isn't shown
    }

    [Fact]
    public async Task UnknownTrackingNumber_Returns404() =>
        Assert.Equal(HttpStatusCode.NotFound, (await Anonymous().GetAsync($"{Api}/track/LM-NOPE")).StatusCode);

    // ---- Live streams (Server-Sent Events) -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Stream_FollowsTheDelivery_ThenEnds()
    {
        var (driver, shipment) = await GivenDelivery();
        await Ping(driver, lat: 36.10, secondsAgo: 5);
        await using var stream = await SseClient.OpenAsync(Anonymous(), $"{Api}/track/{shipment.TrackingNumber}/stream");

        Assert.Equal("""{"status":"IN_TRANSIT"}""", await stream.WaitForAsync("status"));
        Assert.Contains("36.1", await stream.WaitForAsync("position")); // where the driver is now, right after connecting

        await Ping(driver, lat: 36.20); // phone → API → Redis pub/sub → PositionHub → this stream
        var data = await stream.WaitForAsync("position");
        Assert.Contains("36.2", data);
        Assert.DoesNotContain("driverId", data);

        await SetStatus(shipment, "DELIVERED"); // noticed at the next heartbeat
        Assert.Equal("""{"status":"DELIVERED"}""", await stream.WaitForAsync("status"));
        await stream.WaitForAsync("ended");
        Assert.Null(await stream.NextAsync()); // the server closed the connection
    }

    [Fact]
    public async Task Stream_NeverShowsAnotherShipmentOfTheSameDriver()
    {
        // The driver delivered our parcel and now carries somebody else's. If our page still showed them, we'd learn where
        // another customer lives.
        var (driver, shipment) = await GivenDelivery();
        await using var stream = await SseClient.OpenAsync(Anonymous(), $"{Api}/track/{shipment.TrackingNumber}/stream");
        await stream.WaitForAsync("status");
        await stream.WaitForAsync("heartbeat"); // connected and subscribed to this driver

        // A ping tagged with another shipment, published the way LivePositionStore does it.
        await Factory.Redis.PublishAsync(StackExchange.Redis.RedisChannel.Literal(Tracking.Services.LivePositionStore.Channel),
            JsonSerializer.Serialize(new Tracking.Services.LiveMessage("position", driver.DriverId,
                new(driver.DriverId, 1, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, null, null,
                    ShipmentId: Guid.NewGuid(), "LM-OTHER")), Tracking.Services.LivePositionStore.Json));
        await Ping(driver, lat: 36.75); // ours, sent afterwards: it acts as the marker

        var firstPosition = await stream.WaitForAsync("position");
        Assert.Contains("36.75", firstPosition); // the foreign one was skipped
    }

    [Fact]
    public async Task AdminStream_SendsTheFleet_ThenUpdates()
    {
        var driver = await GivenDriver();
        await Ping(driver, lat: 36.10, secondsAgo: 5);
        await using var stream = await SseClient.OpenAsync(AsAdmin(), $"{Api}/live/stream");

        Assert.Contains(driver.DriverId.ToString(), await stream.WaitForAsync("positions")); // first: everyone who is live

        await Ping(driver, lat: 36.20);
        Assert.Contains("36.2", await stream.WaitForAsync("positions")); // then only what changed
    }

    private static IEnumerable<string> Names(JsonElement obj) => obj.EnumerateObject().Select(p => p.Name);
}
