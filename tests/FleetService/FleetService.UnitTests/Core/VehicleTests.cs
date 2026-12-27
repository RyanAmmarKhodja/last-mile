using LastMile.Fleet.Core;

namespace LastMile.Fleet.UnitTests.Core;

/// <summary>Vehicle's invariant: a retired vehicle has no driver.</summary>
public class VehicleTests
{
    private static Vehicle New() => Vehicle.Create(new VehicleDetails("abc-1", "Kangoo", 650m));

    [Fact]
    public void Create_IsActiveUnassignedAndNormalized()
    {
        var vehicle = New();

        Assert.True(vehicle.IsActive);
        Assert.Null(vehicle.AssignedDriverId);
        Assert.Equal("ABC-1", vehicle.LicensePlate);
    }

    [Fact]
    public void AssignTo_Driver_ThenNull_Unassigns()
    {
        var vehicle = New();
        var driverId = Guid.NewGuid();

        Assert.True(vehicle.AssignTo(driverId));
        Assert.Equal(driverId, vehicle.AssignedDriverId);
        Assert.False(vehicle.AssignTo(driverId)); // again: nothing changed

        Assert.True(vehicle.AssignTo(null));
        Assert.Null(vehicle.AssignedDriverId);
    }

    [Fact]
    public void AssignTo_RetiredVehicle_Throws()
    {
        var vehicle = New();
        vehicle.Retire();

        Assert.Throws<ConflictException>(() => vehicle.AssignTo(Guid.NewGuid()));
    }

    [Fact]
    public void Retire_WhileAssigned_ThrowsAndStaysActive()
    {
        var vehicle = New();
        vehicle.AssignTo(Guid.NewGuid());

        Assert.Throws<ConflictException>(() => vehicle.Retire());
        Assert.True(vehicle.IsActive);
    }

    [Fact]
    public void Retire_ThenReactivate()
    {
        var vehicle = New();

        Assert.True(vehicle.Retire());
        Assert.False(vehicle.Retire());
        Assert.True(vehicle.Reactivate());
        Assert.False(vehicle.Reactivate());
    }
}
