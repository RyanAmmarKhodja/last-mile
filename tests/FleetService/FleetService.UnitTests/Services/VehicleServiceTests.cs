using LastMile.Contracts.Fleet;
using LastMile.Fleet.Core;
using LastMile.Fleet.DTOs;
using LastMile.Fleet.Enums;
using LastMile.Fleet.Services;

namespace LastMile.Fleet.UnitTests.Services;

// =====================================================================================================================
// VehicleService: ONE ACTION, TWO OBJECTS
// ---------------------------------------------------------------------------------------------------------------------
// Taking a vehicle away from a driver also ends that driver's shift. The Vehicle class can't know that, and neither can
// the Driver class: the rule lives in the service, between the two. So here every test looks at BOTH sides, and at the events,
// since ShipmentService and FleetTrackingService learn about the change only through them.
// =====================================================================================================================

public class VehicleServiceTests : FleetTestBase
{
    private readonly VehicleService _sut;

    public VehicleServiceTests() => _sut = NewVehicleService();

    // ---- Assignment -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Assign_FreeVehicleToDriver_LinksThemAndPublishes()
    {
        var driver = await GivenDriver();
        var vehicle = await GivenVehicle();

        await _sut.AssignAsync(vehicle.Id, driver.Id, TestUsers.Admin(), default);

        Assert.Equal(driver.Id, (await Reload(vehicle)).AssignedDriverId);
        Assert.Equal(new VehicleAssigned(vehicle.Id, driver.Id, PreviousDriverId: null), Assert.Single(Outbox.Payloads));
        Assert.False((await Reload(driver)).IsAvailable); // having a vehicle allows a shift, it doesn't start one
    }

    [Fact]
    public async Task Assign_ToAnotherDriver_EndsThePreviousDriversShift()
    {
        var (previous, vehicle) = await GivenDriverOnShift();
        var next = await GivenDriver();

        await _sut.AssignAsync(vehicle.Id, next.Id, TestUsers.Admin(), default);

        Assert.Equal(next.Id, (await Reload(vehicle)).AssignedDriverId);
        Assert.False((await Reload(previous)).IsAvailable);
        Assert.Equal(
        [
            new DriverAvailabilityChanged(previous.Id, previous.UserId, false, null),
            new VehicleAssigned(vehicle.Id, next.Id, previous.Id)
        ], Outbox.Payloads);
    }

    [Fact]
    public async Task Assign_Null_UnassignsAndEndsTheShift()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        await _sut.AssignAsync(vehicle.Id, null, TestUsers.Admin(), default);

        Assert.Null((await Reload(vehicle)).AssignedDriverId);
        Assert.False((await Reload(driver)).IsAvailable);
    }

    [Fact]
    public async Task Assign_PreviousDriverWasNotOnShift_PublishesNoAvailabilityEvent()
    {
        var driver = await GivenDriver(available: false);
        var vehicle = await GivenVehicle(assignedTo: driver);

        await _sut.AssignAsync(vehicle.Id, null, TestUsers.Admin(), default);

        Assert.IsType<VehicleAssigned>(Assert.Single(Outbox.Payloads));
    }

    [Fact]
    public async Task Assign_DriverWhoAlreadyHasAVehicle_ThrowsConflictNamingIt()
    {
        var driver = await GivenDriver();
        await GivenVehicle(assignedTo: driver, plate: "FIRST-1");
        var second = await GivenVehicle();

        var ex = await Assert.ThrowsAsync<ConflictException>(
            () => _sut.AssignAsync(second.Id, driver.Id, TestUsers.Admin(), default));

        Assert.Contains("FIRST-1", ex.Message); // tells the admin which vehicle to unassign first
        Assert.Null((await Reload(second)).AssignedDriverId);
    }

    [Theory]
    [InlineData(DriverStatus.INACTIVE)]
    [InlineData(DriverStatus.DELETED)]
    public async Task Assign_DriverNotActive_ThrowsConflict(DriverStatus status)
    {
        var driver = await GivenDriver(status);
        var vehicle = await GivenVehicle();

        await Assert.ThrowsAsync<ConflictException>(() => _sut.AssignAsync(vehicle.Id, driver.Id, TestUsers.Admin(), default));
    }

    [Fact]
    public async Task Assign_RetiredVehicle_ThrowsConflict()
    {
        var driver = await GivenDriver();
        var vehicle = await GivenVehicle(active: false);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.AssignAsync(vehicle.Id, driver.Id, TestUsers.Admin(), default));
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task Assign_UnknownDriver_ThrowsNotFound()
    {
        var vehicle = await GivenVehicle();

        await Assert.ThrowsAsync<NotFoundException>(
            () => _sut.AssignAsync(vehicle.Id, Guid.NewGuid(), TestUsers.Admin(), default));
    }

    [Fact]
    public async Task Assign_SameDriverAgain_ChangesNothing()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        await _sut.AssignAsync(vehicle.Id, driver.Id, TestUsers.Admin(), default);

        Assert.Empty(Outbox.Events);
        Assert.True((await Reload(driver)).IsAvailable); // a double click must not end their shift
    }

    // ---- Retiring ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Retire_AssignedVehicle_UnassignsItAndEndsTheShift()
    {
        var (driver, vehicle) = await GivenDriverOnShift();

        await _sut.SetActiveAsync(vehicle.Id, false, TestUsers.Admin(), default);

        var retired = await Reload(vehicle);
        Assert.Equal((false, null), (retired.IsActive, retired.AssignedDriverId));
        Assert.False((await Reload(driver)).IsAvailable);
        Assert.Equal(
        [
            new DriverAvailabilityChanged(driver.Id, driver.UserId, false, null),
            new VehicleAssigned(vehicle.Id, null, driver.Id),
            new VehicleDeactivated(vehicle.Id)
        ], Outbox.Payloads);
    }

    [Fact]
    public async Task Reactivate_RetiredVehicle_ComesBackUnassigned()
    {
        var vehicle = await GivenVehicle(active: false);

        var result = await _sut.SetActiveAsync(vehicle.Id, true, TestUsers.Admin(), default);

        Assert.True(result.IsActive);
        Assert.Equal(new VehicleReactivated(vehicle.Id), Assert.Single(Outbox.Payloads));
    }

    // ---- Details and access -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Create_PlateAlreadyUsed_IgnoringCaseAndSpaces_ThrowsConflict()
    {
        await GivenVehicle(plate: "DEMO-001");

        await Assert.ThrowsAsync<ConflictException>(() => _sut.CreateAsync(
            new VehicleDetailsDto { LicensePlate = " demo-001 ", Model = "Kangoo", CapacityKg = 650 }, TestUsers.Admin(), default));
    }

    [Fact]
    public async Task Get_Driver_SeesOnlyTheVehicleTheyDrive()
    {
        var (driver, mine) = await GivenDriverOnShift();
        var (_, colleagues) = await GivenDriverOnShift();
        var unassigned = await GivenVehicle();
        var actor = TestUsers.Driver(driver.UserId);

        Assert.Equal(mine.Id, (await _sut.GetAsync(mine.Id, actor, default)).Id);
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.GetAsync(colleagues.Id, actor, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.GetAsync(unassigned.Id, actor, default));
    }

    [Fact]
    public async Task List_AssignedFalse_ReturnsOnlyFreeVehicles()
    {
        await GivenDriverOnShift();
        var free = await GivenVehicle();

        var page = await _sut.ListAsync(1, 20, null, null, assigned: false, default);

        Assert.Equal(free.Id, Assert.Single(page.Items).Id);
    }
}
