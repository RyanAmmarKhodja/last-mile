using LastMile.Contracts;
using LastMile.Contracts.Auth;
using LastMile.Contracts.Shipment;
using LastMile.Fleet.DTOs;
using LastMile.Fleet.Enums;
using LastMile.Fleet.IntegrationTests.Infrastructure;

namespace LastMile.Fleet.IntegrationTests.Events;

/// <summary>
/// Both topics FleetService listens to, through a real broker. How PublishAndWaitAsync knows when to stop waiting is explained
/// in ServiceApiFactory, and the general idea in ProfileService's UserEventsTests.
/// </summary>
public class ConsumedEventsTests(FleetApiFactory factory) : FleetIntegrationTest(factory)
{
    private static UserRegistered Registered(Guid userId, string? license) => new(userId, "jane@example.com", UserRole.DRIVER,
        new RegistrationProfile("Jane", "Doe", "+213 666", null, null, license));

    [Fact]
    public async Task UserRegistered_DriverCanReadTheirProfile()
    {
        var userId = Guid.NewGuid();

        await Factory.PublishAndWaitAsync(userId.ToString(), Registered(userId, "dz-1"));

        var me = await AsDriver(userId).GetAsync($"{Drivers}/me").ReadAsync<DriverDto>();
        Assert.Equal(("DZ-1", DriverStatus.ACTIVE, false), (me.LicenseNumber, me.Status, me.IsAvailable));
    }

    [Fact]
    public async Task UserRegistered_LicenseTaken_IsRejected_ThenTheUserFixesIt()
    {
        await GivenDriver(license: "DZ-1");
        await ClearOutbox();
        var userId = Guid.NewGuid();

        await Factory.PublishAndWaitAsync(userId.ToString(), Registered(userId, "dz-1"));
        Assert.Equal(["DriverProfileRejected"], await PublishedTypes());

        // The way out promised by the spec (FR-3): the user types the right license themselves.
        var fixedProfile = await GivenDriver(userId, license: "DZ-2");
        Assert.Equal(userId, fixedProfile.UserId);
    }

    [Fact]
    public async Task AShipment_FromDispatchToDelivery_DrivesTheAvailability()
    {
        var (driver, vehicle) = await GivenDriverOnShift();
        var shipmentId = Guid.NewGuid();

        await Factory.PublishAndWaitAsync(shipmentId.ToString(), new ShipmentDispatched(shipmentId, "LM-1", driver.Id, vehicle.Id));
        Assert.False((await ReadDriver(driver.Id)).IsAvailable);

        await Factory.PublishAndWaitAsync(shipmentId.ToString(), new ShipmentDelivered(shipmentId, "LM-1", driver.Id, null));
        Assert.True((await ReadDriver(driver.Id)).IsAvailable);
    }

    [Fact]
    public async Task OldDispatchDeliveredAgain_DoesNotDisturbTheCurrentShift()
    {
        // Why the inbox is not a luxury. The handler alone can't tell that this dispatch is an old one: "dispatched → make the
        // driver unavailable" looks perfectly valid. Only the event id reveals it was already processed.
        var (driver, vehicle) = await GivenDriverOnShift();
        var dispatched = new ShipmentDispatched(Guid.NewGuid(), "LM-1", driver.Id, vehicle.Id);
        var eventId = Guid.NewGuid();
        await Factory.PublishAndWaitAsync("s", dispatched, eventId);
        await Factory.PublishAndWaitAsync("s", new ShipmentDelivered(dispatched.ShipmentId, "LM-1", driver.Id, null));

        await Factory.Kafka.PublishAsync("s", dispatched, eventId); // Kafka repeats the old message
        await Factory.PublishAndWaitAsync("s", new ShipmentCancelled(Guid.NewGuid(), "LM-marker", null, null)); // marker behind it

        Assert.True((await ReadDriver(driver.Id)).IsAvailable);
    }

    [Fact]
    public async Task AccountDeleted_ReleasesTheVehicleForAColleague()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        await Factory.PublishAndWaitAsync(driver.UserId.ToString(), new UserDeleted(driver.UserId, UserRole.DRIVER));

        Assert.Equal(DriverStatus.DELETED, (await ReadDriver(driver.Id)).Status);
        var colleague = await GivenDriver();
        (await Assign(vehicle.Id, colleague.Id)).EnsureSuccessStatusCode(); // the database accepts it: really released
    }

    [Fact]
    public async Task RegistrationWithoutLicense_GoesToTheDeadLetterTopic()
    {
        var userId = Guid.NewGuid();

        await Factory.Kafka.PublishAsync(userId.ToString(), Registered(userId, license: null));

        Assert.Contains("License number is required",
            await Factory.Kafka.DeadLetterErrorAsync(Topics.AuthUserV1, userId.ToString()));
    }
}
