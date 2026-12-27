using System.Net;
using LastMile.Contracts.Fleet;
using LastMile.Contracts.Shipment;
using LastMile.Tracking.DTOs;
using LastMile.Tracking.IntegrationTests.Infrastructure;
using LastMile.Tracking.Models;

namespace LastMile.Tracking.IntegrationTests.Events;

/// <summary>
/// The read model is fed by two topics through a real broker. Here the tests play FleetService and ShipmentService, and nobody
/// writes to the tables directly: if the events are consumed correctly, the API must simply work.
/// </summary>
public class ReadModelTests(TrackingApiFactory factory) : TrackingIntegrationTest(factory)
{
    private readonly TrackedDriverEntity _driver = new() { DriverId = Guid.NewGuid(), UserId = Guid.NewGuid() };

    private Task DriverEvent<T>(T payload) where T : notnull => Factory.PublishAndWaitAsync(_driver.DriverId.ToString(), payload);

    [Fact]
    public async Task FromHiringToDelivery_EverythingComesFromEvents()
    {
        var shipmentId = Guid.NewGuid();
        await DriverEvent(new DriverCreated(_driver.DriverId, _driver.UserId, "Jane", "Doe", "DZ-1", "+213"));
        Assert.Equal(HttpStatusCode.Conflict, (await Ping(_driver)).StatusCode); // known, but not on shift

        // "Not on shift" is now cached for 5 s. The next event must clear that, or this ping would still be refused.
        await DriverEvent(new DriverAvailabilityChanged(_driver.DriverId, _driver.UserId, true, Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NoContent, (await Ping(_driver)).StatusCode);

        await Factory.PublishAndWaitAsync(shipmentId.ToString(),
            new ShipmentDispatched(shipmentId, "LM-EVENTS", _driver.DriverId, Guid.NewGuid()));
        var tracked = await Anonymous().GetAsync($"{Api}/track/LM-EVENTS").ReadAsync<PublicPositionDto>();
        Assert.Equal("DISPATCHED", tracked.Status);

        await Factory.PublishAndWaitAsync(shipmentId.ToString(), new ShipmentDelivered(shipmentId, "LM-EVENTS", _driver.DriverId, null));
        tracked = await Anonymous().GetAsync($"{Api}/track/LM-EVENTS").ReadAsync<PublicPositionDto>();
        Assert.Equal(("DELIVERED", null), (tracked.Status, tracked.Position));
    }

    [Fact]
    public async Task EndOfShift_RemovesTheDriverFromTheMapAtOnce()
    {
        await DriverEvent(new DriverAvailabilityChanged(_driver.DriverId, _driver.UserId, true, null));
        Assert.Equal(HttpStatusCode.NoContent, (await Ping(_driver)).StatusCode);

        await DriverEvent(new DriverAvailabilityChanged(_driver.DriverId, _driver.UserId, false, null));

        Assert.Empty(await AsAdmin().GetAsync($"{Api}/live").ReadAsync<List<LivePositionDto>>());
    }
}
