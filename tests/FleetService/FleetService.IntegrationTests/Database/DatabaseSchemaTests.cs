using LastMile.Fleet.IntegrationTests.Infrastructure;
using LastMile.Fleet.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LastMile.Fleet.IntegrationTests.Database;

/// <summary>
/// The spec says both invariants are "enforced twice, in the domain and as database CHECK constraints". The unit tests cover
/// the first half, these the second: they bypass the domain and try to write impossible rows.
/// </summary>
public class DatabaseSchemaTests(FleetApiFactory factory) : FleetIntegrationTest(factory)
{
    [Fact]
    public async Task Migrations_MatchTheModel() =>
        Assert.False(await Factory.WithDb(db => Task.FromResult(db.Database.HasPendingModelChanges())),
            "The EF model changed but no migration was added: run `dotnet ef migrations add ...`.");

    [Fact]
    public async Task AvailableDriver_MustBeActive()
    {
        var driver = NewDriver();
        driver.Status = "INACTIVE";
        driver.IsAvailable = true;

        await AssertRejected(driver, "ck_drivers_available_active");
    }

    [Fact]
    public async Task RetiredVehicle_CannotHaveADriver()
    {
        var driver = NewDriver();
        await Insert(driver);
        var vehicle = NewVehicle();
        vehicle.AssignedDriverId = driver.Id;
        vehicle.IsActive = false;

        await AssertRejected(vehicle, "ck_vehicles_assigned_active");
    }

    [Fact]
    public async Task Vehicle_CannotBelongToAnUnknownDriver()
    {
        var vehicle = NewVehicle();
        vehicle.AssignedDriverId = Guid.NewGuid();

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Insert(vehicle));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(ex.InnerException).SqlState);
    }

    [Fact]
    public async Task ManyVehicles_CanBeUnassigned()
    {
        // The "allowed" side of the unique index on assigned_driver_id: in PostgreSQL, NULLs don't count as duplicates.
        await Insert(NewVehicle());
        await Insert(NewVehicle()); // must not throw
    }

    private async Task AssertRejected(object entity, string constraint)
    {
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Insert(entity));
        Assert.Equal(constraint, Assert.IsType<PostgresException>(ex.InnerException).ConstraintName);
    }

    private Task<int> Insert(object entity) => Factory.WithDb(db =>
    {
        db.Add(entity);
        return db.SaveChangesAsync();
    });

    private static DriverEntity NewDriver() => new()
    {
        Id = Guid.NewGuid(), UserId = Guid.NewGuid(), FirstName = "Jane", LastName = "Doe", PhoneNumber = "+213",
        LicenseNumber = Guid.NewGuid().ToString(), Status = "ACTIVE",
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    private static VehicleEntity NewVehicle() => new()
    {
        Id = Guid.NewGuid(), LicensePlate = Guid.NewGuid().ToString(), Model = "Kangoo", CapacityKg = 650, IsActive = true,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };
}
