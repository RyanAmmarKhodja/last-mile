using LastMile.Contracts.Auth;
using LastMile.Contracts.Fleet;
using LastMile.Fleet.Enums;
using LastMile.Fleet.Services;
using LastMile.Messaging.Inbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Fleet.UnitTests.Services;

/// <summary>auth.user.v1 → drivers. How handlers are tested is explained in ProfileService's UserEventHandlerTests.</summary>
public class UserEventHandlerTests : FleetTestBase
{
    private async Task Handle<T>(T payload) where T : notnull
    {
        var sut = new UserEventHandler(Db, Publisher, NewVehicleService(), NullLogger<UserEventHandler>.Instance);
        await sut.HandleAsync(TestEvents.Consumed(payload), default);
        await SaveAndForget(); // in production the consumer's base class saves
    }

    private static UserRegistered Registered(Guid userId, UserRole role = UserRole.DRIVER, string? license = "dz-1") =>
        new(userId, "jane@example.com", role, new RegistrationProfile("Jane", "Doe", "+213 666", null, null, license));

    // ---- Registration -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Registered_Driver_CreatesAnUnavailableDriver()
    {
        var userId = Guid.NewGuid();

        await Handle(Registered(userId));

        var row = await Db.Drivers.SingleAsync();
        Assert.Equal((userId, "DZ-1", false), (row.UserId, row.LicenseNumber, row.IsAvailable));
        Assert.Equal(new DriverCreated(row.Id, userId, "Jane", "Doe", "DZ-1", "+213 666"), Assert.Single(Outbox.Payloads));
    }

    [Theory]
    [InlineData(UserRole.CLIENT)]
    [InlineData(UserRole.ADMIN)]
    public async Task Registered_OtherRoles_AreIgnored(UserRole role)
    {
        await Handle(Registered(Guid.NewGuid(), role));

        Assert.Empty(Db.Drivers);
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task Registered_Twice_CreatesOneDriver()
    {
        var evt = Registered(Guid.NewGuid());

        await Handle(evt);
        await Handle(evt);

        Assert.Single(Db.Drivers);
        // In particular the second time must not be taken for "this license belongs to somebody else".
        Assert.IsType<DriverCreated>(Assert.Single(Outbox.Payloads));
    }

    [Fact]
    public async Task Registered_LicenseAlreadyTaken_PublishesARejectionInsteadOfFailing()
    {
        // Compare with the next test. A taken license is a normal BUSINESS outcome: publish an event about it and carry on.
        // Missing data is a TECHNICAL fault: throw, and let the message go to the dead-letter topic.
        await GivenDriver(license: "DZ-1");
        var userId = Guid.NewGuid();

        await Handle(Registered(userId));

        Assert.Equal(1, await Db.Drivers.CountAsync());
        var (key, payload) = Assert.Single(Outbox.Events);
        var rejected = Assert.IsType<DriverProfileRejected>(payload);
        Assert.Equal((userId, "DZ-1"), (rejected.UserId, rejected.LicenseNumber));
        Assert.Equal(userId.ToString(), key); // no driver id exists, so the key is the user id
    }

    [Fact]
    public async Task Registered_WithoutLicense_ThrowsPermanentFailure() =>
        await Assert.ThrowsAsync<PermanentEventException>(() => Handle(Registered(Guid.NewGuid(), license: null)));

    // ---- Account lifecycle --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Deactivated_DriverOnShift_GoesOffShift_ButKeepsTheVehicle()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        await Handle(new UserDeactivated(driver.UserId, UserRole.DRIVER));

        var reloaded = await Reload(driver);
        Assert.Equal((DriverStatus.INACTIVE, false), (reloaded.Status, reloaded.IsAvailable));
        Assert.Equal(driver.Id, (await Reload(vehicle)).AssignedDriverId); // reversible, so nothing is taken away
        Assert.Equal(
        [
            new DriverAvailabilityChanged(driver.Id, driver.UserId, false, vehicle.Id),
            new DriverDeactivated(driver.Id, driver.UserId)
        ], Outbox.Payloads);
    }

    [Fact]
    public async Task Deleted_DriverOnShift_ReleasesTheVehicle()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        await Handle(new UserDeleted(driver.UserId, UserRole.DRIVER));

        Assert.Equal(DriverStatus.DELETED, (await Reload(driver)).Status);
        Assert.Null((await Reload(vehicle)).AssignedDriverId); // final, so a colleague can use it
        Assert.Equal(
        [
            new DriverAvailabilityChanged(driver.Id, driver.UserId, false, null),
            new VehicleAssigned(vehicle.Id, null, driver.Id),
            new DriverDeleted(driver.Id, driver.UserId)
        ], Outbox.Payloads);
    }

    [Fact]
    public async Task Reactivated_IsActiveAgainButNotOnShift()
    {
        var driver = await GivenDriver(DriverStatus.INACTIVE);

        await Handle(new UserReactivated(driver.UserId, UserRole.DRIVER));

        var reloaded = await Reload(driver);
        Assert.Equal((DriverStatus.ACTIVE, false), (reloaded.Status, reloaded.IsAvailable));
    }

    [Fact]
    public async Task Reactivated_UserIsNowAClient_DriverStaysInactive()
    {
        var driver = await GivenDriver(DriverStatus.INACTIVE);

        await Handle(new UserReactivated(driver.UserId, UserRole.CLIENT));

        Assert.Equal(DriverStatus.INACTIVE, (await Reload(driver)).Status);
    }

    [Theory]
    [InlineData(UserRole.DRIVER, UserRole.CLIENT, DriverStatus.ACTIVE, DriverStatus.INACTIVE)]
    [InlineData(UserRole.CLIENT, UserRole.DRIVER, DriverStatus.INACTIVE, DriverStatus.ACTIVE)]
    [InlineData(UserRole.CLIENT, UserRole.ADMIN, DriverStatus.INACTIVE, DriverStatus.INACTIVE)] // not about drivers
    public async Task RoleChanged_FollowsTheDriverRole(UserRole previous, UserRole current, DriverStatus before, DriverStatus after)
    {
        var driver = await GivenDriver(before);

        await Handle(new UserRoleChanged(driver.UserId, previous, current));

        Assert.Equal(after, (await Reload(driver)).Status);
    }
}
