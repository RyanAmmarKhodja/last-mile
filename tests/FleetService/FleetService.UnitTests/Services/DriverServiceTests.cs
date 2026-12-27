using LastMile.Contracts.Fleet;
using LastMile.Fleet.Core;
using LastMile.Fleet.DTOs;
using LastMile.Fleet.Enums;
using LastMile.Fleet.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Fleet.UnitTests.Services;

public class DriverServiceTests : FleetTestBase
{
    private readonly DriverService _sut;

    public DriverServiceTests() => _sut = new DriverService(Db, Publisher, NullLogger<DriverService>.Instance);

    private static UpdateDriverDto Dto(string license = "NEW-1", string lastName = "Doe") =>
        new() { FirstName = "Jane", LastName = lastName, PhoneNumber = "+213 666", LicenseNumber = license };

    // ---- Profile ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task UpsertMine_NoDriver_CreatesAndPublishesDriverCreated()
    {
        var userId = Guid.NewGuid();

        var (driver, created) = await _sut.UpsertMineAsync(TestUsers.Driver(userId), Dto("new-1"), default);

        Assert.True(created);
        Assert.Equal(new DriverCreated(driver.Id, userId, "Jane", "Doe", "NEW-1", "+213 666"), Assert.Single(Outbox.Payloads));
        Assert.Equal(driver.Id.ToString(), Outbox.Events[0].Key);
        Db.ChangeTracker.Clear();
        Assert.Equal(userId, (await Db.Drivers.SingleAsync()).UserId);
    }

    [Fact]
    public async Task UpsertMine_LicenseOfAnotherDriver_ThrowsConflictAndSavesNothing()
    {
        await GivenDriver(license: "TAKEN-1");

        await Assert.ThrowsAsync<ConflictException>(
            () => _sut.UpsertMineAsync(TestUsers.Driver(Guid.NewGuid()), Dto("taken-1"), default)); // case doesn't help

        Assert.Equal(1, await Db.Drivers.CountAsync());
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task Update_KeepingTheirOwnLicense_IsNotAConflict()
    {
        // A classic bug in "is it unique?" checks: finding the row being edited and calling it a duplicate.
        var driver = await GivenDriver(license: "MINE-1");

        var result = await _sut.UpdateAsync(driver.Id, Dto("MINE-1", lastName: "Smith"), TestUsers.Admin(), default);

        Assert.Equal("Smith", result.LastName);
        Assert.IsType<DriverUpdated>(Assert.Single(Outbox.Payloads));
    }

    [Fact]
    public async Task Update_ToTheLicenseOfAnotherDriver_ThrowsConflict()
    {
        await GivenDriver(license: "TAKEN-1");
        var driver = await GivenDriver();

        await Assert.ThrowsAsync<ConflictException>(
            () => _sut.UpdateAsync(driver.Id, Dto("TAKEN-1"), TestUsers.Admin(), default));
    }

    // ---- Availability ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SetMyAvailability_WithVehicle_StartsTheShiftAndPublishesTheVehicle()
    {
        var driver = await GivenDriver();
        var vehicle = await GivenVehicle(assignedTo: driver);

        await _sut.SetMyAvailabilityAsync(TestUsers.Driver(driver.UserId), true, default);

        Assert.True((await Reload(driver)).IsAvailable);
        Assert.Equal(new DriverAvailabilityChanged(driver.Id, driver.UserId, true, vehicle.Id), Assert.Single(Outbox.Payloads));
    }

    [Fact]
    public async Task SetMyAvailability_WithoutVehicle_ThrowsConflict()
    {
        var driver = await GivenDriver();

        await Assert.ThrowsAsync<ConflictException>(
            () => _sut.SetMyAvailabilityAsync(TestUsers.Driver(driver.UserId), true, default));
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task SetMyAvailability_AlreadyAvailable_PublishesNothing()
    {
        var (driver, _) = await GivenDriverOnShift();

        var result = await _sut.SetMyAvailabilityAsync(TestUsers.Driver(driver.UserId), true, default);

        Assert.True(result.IsAvailable); // still a success for the caller
        Assert.Empty(Outbox.Events);
    }

    // ---- Access rules ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Get_AnotherDriver_ThrowsForbidden()
    {
        var driver = await GivenDriver();
        var stranger = TestUsers.Driver(Guid.NewGuid());

        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.GetAsync(driver.Id, stranger, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.GetByUserAsync(driver.UserId, stranger, default));
    }

    [Fact]
    public async Task Get_Themselves_IncludesTheirVehicle()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        var result = await _sut.GetAsync(driver.Id, TestUsers.Driver(driver.UserId), default);

        // ShipmentService relies on `vehicle` being there at dispatch. Forgetting .Include(d => d.Vehicle) makes it null.
        Assert.Equal(vehicle.Id, result.Vehicle?.Id);
    }

    [Fact]
    public async Task Get_DeletedDriver_IsVisibleToServicesButNotToTheDriver()
    {
        var driver = await GivenDriver(DriverStatus.DELETED);

        Assert.Equal(DriverStatus.DELETED, (await _sut.GetAsync(driver.Id, TestUsers.Service("fleet:read"), default)).Status);
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.GetAsync(driver.Id, TestUsers.Driver(driver.UserId), default));
    }

    // ---- List --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task List_AvailableTrue_ReturnsOnlyDriversOnShift()
    {
        var (onShift, _) = await GivenDriverOnShift();
        await GivenDriver();

        var page = await _sut.ListAsync(1, 20, null, null, available: true, default);

        Assert.Equal(onShift.Id, Assert.Single(page.Items).Id);
    }

    [Fact]
    public async Task List_ByDefault_HidesInactiveAndDeletedDrivers()
    {
        var active = await GivenDriver();
        await GivenDriver(DriverStatus.INACTIVE);
        await GivenDriver(DriverStatus.DELETED);

        var page = await _sut.ListAsync(1, 20, null, null, null, default);

        Assert.Equal(active.Id, Assert.Single(page.Items).Id);
    }
}
