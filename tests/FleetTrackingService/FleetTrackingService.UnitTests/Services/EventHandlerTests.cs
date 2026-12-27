using LastMile.Contracts.Fleet;
using LastMile.Contracts.Shipment;
using LastMile.Tracking.Models;
using LastMile.Tracking.Services.Events;
using LastMile.Tracking.UnitTests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Tracking.UnitTests.Services;

// =====================================================================================================================
// BUILDING A READ MODEL FROM EVENTS
// ---------------------------------------------------------------------------------------------------------------------
// FleetTrackingService keeps a small local copy of drivers and shipments, filled only by events, so it never has to call
// another service while 1000 pings per second arrive. Two difficulties to test for:
//   * the two topics are NOT ordered relative to each other, so events must work in any order;
//   * old events can come back (a replay), and must not undo newer ones.
// =====================================================================================================================

public class DriverEventHandlerTests : TrackingTestBase
{
    private readonly Guid _driverId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();

    private async Task Handle<T>(T payload) where T : notnull
    {
        await new DriverEventHandler(Db, Live, Contexts, Clock, NullLogger<DriverEventHandler>.Instance)
            .HandleAsync(TestEvents.Consumed(payload), default);
        await SaveAndForget();
    }

    private Task<TrackedDriverEntity> Row() => Db.Drivers.AsNoTracking().SingleAsync();

    [Fact]
    public async Task Created_AddsAnActiveDriverWhoIsOffShift()
    {
        await Handle(new DriverCreated(_driverId, _userId, "Jane", "Doe", "DZ-1", "+213"));

        var row = await Row();
        Assert.Equal((_driverId, _userId, "ACTIVE", false), (row.DriverId, row.UserId, row.Status, row.IsAvailable));
    }

    [Fact]
    public async Task AvailabilityChanged_DriverNeverSeenBefore_StillCreatesTheRow()
    {
        // Kafka keeps 30 days. For a driver hired last year, DriverCreated is long gone.
        var vehicleId = Guid.NewGuid();

        await Handle(new DriverAvailabilityChanged(_driverId, _userId, true, vehicleId));

        var row = await Row();
        Assert.Equal((true, vehicleId), (row.IsAvailable, row.VehicleId));
        Assert.False(Redis.WasTakenOffTheMap(_driverId));
    }

    [Fact]
    public async Task ShiftEnded_RemovesTheDriverFromTheLiveMap()
    {
        await Handle(new DriverAvailabilityChanged(_driverId, _userId, false, null));

        Assert.True(Redis.WasTakenOffTheMap(_driverId));
    }

    [Fact]
    public async Task Unavailable_BecauseOfADelivery_StaysOnTheMap()
    {
        // The same event as above, with the opposite result: during a delivery the customer wants to see the driver.
        await GivenShipment(_driverId, "DISPATCHED");

        await Handle(new DriverAvailabilityChanged(_driverId, _userId, false, null));

        Assert.False(Redis.WasTakenOffTheMap(_driverId));
    }

    [Fact]
    public async Task Deactivated_ThenDeleted_UpdatesStatusAndLeavesTheMap()
    {
        await Handle(new DriverAvailabilityChanged(_driverId, _userId, true, null));

        await Handle(new DriverDeactivated(_driverId, _userId));
        Assert.Equal(("INACTIVE", false), ((await Row()).Status, (await Row()).IsAvailable));
        Assert.True(Redis.WasTakenOffTheMap(_driverId));

        await Handle(new DriverDeleted(_driverId, _userId));
        Assert.Equal("DELETED", (await Row()).Status);
    }

    [Fact]
    public async Task RedisDown_TheEventStillSucceeds()
    {
        // Redis is "best effort" (spec §8): the position expires after 10 minutes anyway. Losing the database update
        // because of it would be far worse.
        Redis.IsDown();

        await Handle(new DriverDeactivated(_driverId, _userId));

        Assert.Equal("INACTIVE", (await Row()).Status);
    }

    [Fact]
    public async Task ShiftEnded_TheNextPingSeesIt()
    {
        // The context is cached for 5 seconds. The handler must remove it, or pings would be accepted after the shift.
        await Handle(new DriverAvailabilityChanged(_driverId, _userId, true, null));
        Assert.True((await Contexts.ByUserAsync(_userId, default))!.OnShift); // this fills the cache

        await Handle(new DriverAvailabilityChanged(_driverId, _userId, false, null));

        Assert.False((await Contexts.ByUserAsync(_userId, default))!.OnShift);
    }
}

public class ShipmentEventHandlerTests : TrackingTestBase
{
    private readonly Guid _shipmentId = Guid.NewGuid();
    private readonly Guid _driverId = Guid.NewGuid();

    private async Task Handle<T>(T payload) where T : notnull
    {
        await new ShipmentEventHandler(Db, Contexts, Clock).HandleAsync(TestEvents.Consumed(payload), default);
        await SaveAndForget();
    }

    private Task<TrackedShipmentEntity> Row() => Db.Shipments.AsNoTracking().SingleAsync();

    [Fact]
    public async Task FollowsTheLifeOfAShipment()
    {
        var vehicleId = Guid.NewGuid();

        await Handle(new ShipmentCreated(_shipmentId, "LM-1", Guid.NewGuid(), Guid.NewGuid(), "A", "B", 3));
        Assert.Equal("CREATED", (await Row()).Status);

        await Handle(new ShipmentDispatched(_shipmentId, "LM-1", _driverId, vehicleId));
        await Handle(new ShipmentInTransit(_shipmentId, "LM-1", _driverId));

        var row = await Row();
        // ShipmentInTransit carries no vehicle. "Absent" must not be read as "remove it".
        Assert.Equal(("IN_TRANSIT", _driverId, vehicleId), (row.Status, row.DriverId, row.VehicleId));

        await Handle(new ShipmentDelivered(_shipmentId, "LM-1", _driverId, null));
        Assert.Equal("DELIVERED", (await Row()).Status);
    }

    [Fact]
    public async Task Replay_AnOldEventDoesNotReopenADeliveredShipment()
    {
        // Otherwise the customer's public link would start showing the driver's position again.
        await Handle(new ShipmentDelivered(_shipmentId, "LM-1", _driverId, null));

        await Handle(new ShipmentInTransit(_shipmentId, "LM-1", _driverId));

        Assert.Equal("DELIVERED", (await Row()).Status);
    }

    [Fact]
    public async Task CancelledBeforeDispatch_HasNoDriver()
    {
        await Handle(new ShipmentCancelled(_shipmentId, "LM-1", DriverId: null, null));

        Assert.Equal(("CANCELLED", (Guid?)null), ((await Row()).Status, (await Row()).DriverId));
    }

    [Fact]
    public async Task Delivered_TheGatewaysNextPingIsNoLongerTagged()
    {
        var driver = await GivenDriver();
        await Handle(new ShipmentDispatched(_shipmentId, "LM-1", driver.DriverId, Guid.NewGuid()));
        Assert.Equal(_shipmentId, (await Contexts.ByDriverAsync(driver.DriverId, default))!.ShipmentId);

        await Handle(new ShipmentDelivered(_shipmentId, "LM-1", driver.DriverId, null));

        Assert.Null((await Contexts.ByDriverAsync(driver.DriverId, default))!.ShipmentId);
    }

    // REGRESSION TEST. This test found a real bug: the handler cleared only the "by driver id" cache entry, so for up to 5 s
    // after a delivery the driver's own pings were still tagged with the finished shipment. It was skipped until the service was
    // fixed (ShipmentEventHandler now clears both keys); now it makes sure the bug never comes back.
    [Fact]
    public async Task Delivered_TheDriversOwnNextPingIsNoLongerTagged()
    {
        // The same test with the other lookup: a driver's own token is resolved by USER id, under a separate cache key.
        // Lesson: when there are two doors to the same data, test both. The test above passes and proves nothing about this one.
        var driver = await GivenDriver();
        await Handle(new ShipmentDispatched(_shipmentId, "LM-1", driver.DriverId, Guid.NewGuid()));
        Assert.Equal(_shipmentId, (await Contexts.ByUserAsync(driver.UserId, default))!.ShipmentId);

        await Handle(new ShipmentDelivered(_shipmentId, "LM-1", driver.DriverId, null));

        Assert.Null((await Contexts.ByUserAsync(driver.UserId, default))!.ShipmentId);
    }
}
