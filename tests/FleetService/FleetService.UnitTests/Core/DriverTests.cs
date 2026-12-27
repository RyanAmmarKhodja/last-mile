using LastMile.Fleet.Core;
using LastMile.Fleet.Enums;

namespace LastMile.Fleet.UnitTests.Core;

// =====================================================================================================================
// INVARIANTS: rules that must be true at every moment
// ---------------------------------------------------------------------------------------------------------------------
// Driver has a central one (decision D3): "available" implies "ACTIVE, with an active vehicle". ShipmentService dispatches
// parcels based on it. To test an invariant, look for every way to break it: not only SetAvailable(true) without a vehicle,
// but also deactivating a driver who IS available. The flag must fall by itself.
// =====================================================================================================================

public class DriverTests
{
    private static readonly DriverDetails Details = new("Jane", "Doe", "+213 666", "dz-1");

    private static Driver InState(DriverStatus status, bool available = false)
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        return Driver.Rehydrate(Guid.NewGuid(), Guid.NewGuid(), "Jane", "Doe", "+213 666", "DZ-1", available, status, yesterday, yesterday);
    }

    [Fact]
    public void Create_IsActiveButNotAvailable()
    {
        var driver = Driver.Create(Guid.NewGuid(), Details);

        Assert.Equal(DriverStatus.ACTIVE, driver.Status);
        Assert.False(driver.IsAvailable); // hired, but not on shift yet
        Assert.Equal("DZ-1", driver.LicenseNumber); // normalized
    }

    [Fact]
    public void Create_WithoutLicense_Throws() =>
        Assert.Throws<DomainValidationException>(() => Driver.Create(Guid.NewGuid(), Details with { LicenseNumber = null }));

    // ---- Availability ---------------------------------------------------------------------------------------------------

    [Fact]
    public void SetAvailable_ActiveWithVehicle_StartsTheShift()
    {
        var driver = InState(DriverStatus.ACTIVE);

        Assert.True(driver.SetAvailable(true, hasActiveVehicle: true));
        Assert.True(driver.IsAvailable);
    }

    [Fact]
    public void SetAvailable_WithoutVehicle_ThrowsAndStaysUnavailable()
    {
        var driver = InState(DriverStatus.ACTIVE);

        Assert.Throws<ConflictException>(() => driver.SetAvailable(true, hasActiveVehicle: false));
        Assert.False(driver.IsAvailable); // after an error, check that the object was left untouched
    }

    [Theory]
    [InlineData(DriverStatus.INACTIVE)]
    [InlineData(DriverStatus.DELETED)]
    public void SetAvailable_NotActive_Throws(DriverStatus status) =>
        Assert.Throws<ConflictException>(() => InState(status).SetAvailable(true, hasActiveVehicle: true));

    [Fact]
    public void SetAvailable_EndingTheShift_IsAlwaysAllowed()
    {
        var driver = InState(DriverStatus.ACTIVE, available: true);

        Assert.True(driver.SetAvailable(false, hasActiveVehicle: false));
        Assert.False(driver.IsAvailable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SetAvailable_SameValue_ReturnsFalse(bool value) =>
        // false = "nothing changed", so the service publishes no event.
        Assert.False(InState(DriverStatus.ACTIVE, available: value).SetAvailable(value, hasActiveVehicle: true));

    // ---- Status -----------------------------------------------------------------------------------------------------------

    [Fact]
    public void Deactivate_AvailableDriver_AlsoEndsTheShift()
    {
        var driver = InState(DriverStatus.ACTIVE, available: true);

        Assert.True(driver.Deactivate());

        Assert.Equal((DriverStatus.INACTIVE, false), (driver.Status, driver.IsAvailable));
    }

    [Fact]
    public void MarkDeleted_AvailableDriver_AlsoEndsTheShift()
    {
        var driver = InState(DriverStatus.ACTIVE, available: true);

        Assert.True(driver.MarkDeleted());

        Assert.Equal((DriverStatus.DELETED, false), (driver.Status, driver.IsAvailable));
    }

    [Fact]
    public void Reactivate_DoesNotPutTheDriverBackOnShift()
    {
        var driver = InState(DriverStatus.INACTIVE);

        Assert.True(driver.Reactivate());

        Assert.Equal((DriverStatus.ACTIVE, false), (driver.Status, driver.IsAvailable));
    }

    [Fact]
    public void Deleted_IsFinal()
    {
        var driver = InState(DriverStatus.DELETED);

        Assert.False(driver.Reactivate());
        Assert.False(driver.Deactivate());
        Assert.False(driver.MarkDeleted());
        Assert.Throws<ConflictException>(() => driver.Update(Details));
    }

    [Fact]
    public void Update_SameLicenseTypedDifferently_IsNoChange() =>
        Assert.False(InState(DriverStatus.ACTIVE).Update(Details with { LicenseNumber = " Dz-1 " }));
}
