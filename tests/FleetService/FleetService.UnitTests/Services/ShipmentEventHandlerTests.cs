using LastMile.Contracts.Fleet;
using LastMile.Contracts.Shipment;
using LastMile.Fleet.Core;
using LastMile.Fleet.Enums;
using LastMile.Fleet.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Fleet.UnitTests.Services;

// =====================================================================================================================
// shipment.lifecycle.v1 → driver availability (decision D3)
// ---------------------------------------------------------------------------------------------------------------------
// A driver who receives a parcel becomes unavailable, and available again when the delivery is over. The contract tests
// (tests/Contracts) check that these events keep their SHAPE. These tests check what FleetService DOES with them.
// =====================================================================================================================

public class ShipmentEventHandlerTests : FleetTestBase
{
    private async Task Handle<T>(T payload) where T : notnull
    {
        var sut = new ShipmentEventHandler(Db, Publisher, NullLogger<ShipmentEventHandler>.Instance);
        await sut.HandleAsync(TestEvents.Consumed(payload), default);
        await SaveAndForget();
    }

    private static ShipmentDispatched Dispatched(Driver d) => new(Guid.NewGuid(), "LM-1", d.Id, Guid.NewGuid());

    /// <summary>The three ways a delivery can end.</summary>
    private Task HandleEnded(string how, Guid driverId) => how switch
    {
        "delivered" => Handle(new ShipmentDelivered(Guid.NewGuid(), "LM-1", driverId, null)),
        "failed" => Handle(new ShipmentFailed(Guid.NewGuid(), "LM-1", driverId, "nobody home")),
        "cancelled" => Handle(new ShipmentCancelled(Guid.NewGuid(), "LM-1", driverId, null)),
        _ => throw new ArgumentOutOfRangeException(nameof(how), how, null)
    };

    [Fact]
    public async Task Dispatched_DriverBecomesUnavailable()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        await Handle(Dispatched(driver));

        Assert.False((await Reload(driver)).IsAvailable);
        Assert.Equal(new DriverAvailabilityChanged(driver.Id, driver.UserId, false, vehicle.Id), Assert.Single(Outbox.Payloads));
    }

    [Fact]
    public async Task Dispatched_Twice_PublishesOnce()
    {
        var (driver, _) = await GivenDriverOnShift();

        await Handle(Dispatched(driver));
        await Handle(Dispatched(driver));

        Assert.Single(Outbox.Events);
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task DeliveryOver_DriverIsAvailableAgain(string how)
    {
        var driver = await GivenDriver(available: false);
        await GivenVehicle(assignedTo: driver);

        await HandleEnded(how, driver.Id);

        Assert.True((await Reload(driver)).IsAvailable);
    }

    [Theory]
    [InlineData("delivered")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task DeliveryOver_AccountDeactivatedMeanwhile_StaysUnavailable(string how)
    {
        // The event arrives late: the world has changed since the dispatch. It must not throw either, because this is
        // a normal situation and an exception would send a perfectly good message to the dead-letter topic.
        var driver = await GivenDriver(DriverStatus.INACTIVE);
        await GivenVehicle(assignedTo: driver);

        await HandleEnded(how, driver.Id);

        Assert.False((await Reload(driver)).IsAvailable);
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task DeliveryOver_VehicleTakenAwayMeanwhile_StaysUnavailable()
    {
        var driver = await GivenDriver();

        await HandleEnded("delivered", driver.Id);

        Assert.False((await Reload(driver)).IsAvailable);
    }

    [Fact]
    public async Task CancelledBeforeDispatch_HasNoDriver_ChangesNobody()
    {
        var (driver, _) = await GivenDriverOnShift();

        await Handle(new ShipmentCancelled(Guid.NewGuid(), "LM-1", DriverId: null, null));

        Assert.True((await Reload(driver)).IsAvailable);
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task UnknownDriver_IsIgnored()
    {
        await HandleEnded("delivered", Guid.NewGuid()); // must not throw

        Assert.Empty(Outbox.Events);
    }
}
