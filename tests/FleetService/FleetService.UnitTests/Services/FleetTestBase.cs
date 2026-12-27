using LastMile.Fleet.Core;
using LastMile.Fleet.Data;
using LastMile.Fleet.Enums;
using LastMile.Fleet.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Fleet.UnitTests.Services;

/// <summary>An empty in-memory database, a spy outbox, and Given... helpers. One instance per test.</summary>
public abstract class FleetTestBase : IDisposable
{
    protected readonly FleetDbContext Db = new(new DbContextOptionsBuilder<FleetDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    protected readonly RecordingOutbox Outbox = new();

    protected FleetEventPublisher Publisher => new(Outbox);
    protected VehicleService NewVehicleService() => new(Db, Publisher, NullLogger<VehicleService>.Instance);

    public void Dispose() => Db.Dispose();

    protected async Task<Driver> GivenDriver(DriverStatus status = DriverStatus.ACTIVE, bool available = false,
        string? license = null, string lastName = "Doe")
    {
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        var driver = Driver.Rehydrate(Guid.NewGuid(), Guid.NewGuid(), "Jane", lastName, "+213 666",
            license ?? $"LIC-{Guid.NewGuid():N}".ToUpperInvariant(), available, status, now, now);
        Db.Drivers.Add(driver.ToEntity());
        await SaveAndForget();
        return driver;
    }

    protected async Task<Vehicle> GivenVehicle(Driver? assignedTo = null, bool active = true, string? plate = null)
    {
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        var vehicle = Vehicle.Rehydrate(Guid.NewGuid(), plate ?? $"PLATE-{Guid.NewGuid():N}".ToUpperInvariant(), "Kangoo", 650m,
            assignedTo?.Id, active, now, now);
        Db.Vehicles.Add(vehicle.ToEntity());
        await SaveAndForget();
        return vehicle;
    }

    /// <summary>A driver on shift: ACTIVE, with a vehicle, available.</summary>
    protected async Task<(Driver Driver, Vehicle Vehicle)> GivenDriverOnShift()
    {
        var driver = await GivenDriver(available: true);
        return (driver, await GivenVehicle(assignedTo: driver));
    }

    /// <summary>Saves and empties the change tracker, so the next query really reads the database.</summary>
    protected async Task SaveAndForget()
    {
        await Db.SaveChangesAsync();
        Db.ChangeTracker.Clear();
    }

    protected async Task<Driver> Reload(Driver driver)
    {
        Db.ChangeTracker.Clear();
        return (await Db.Drivers.SingleAsync(d => d.Id == driver.Id)).ToDomain();
    }

    protected async Task<Vehicle> Reload(Vehicle vehicle)
    {
        Db.ChangeTracker.Clear();
        return (await Db.Vehicles.SingleAsync(v => v.Id == vehicle.Id)).ToDomain();
    }
}
