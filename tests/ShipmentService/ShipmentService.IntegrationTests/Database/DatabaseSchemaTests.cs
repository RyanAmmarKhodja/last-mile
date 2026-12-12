using LastMile.Shipments.Data;
using LastMile.Shipments.IntegrationTests.Infrastructure;
using LastMile.Shipments.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LastMile.Shipments.IntegrationTests.Database;

// =====================================================================================================================
// The database schema itself: migrations, constraints and indexes
// ---------------------------------------------------------------------------------------------------------------------
// ShipmentDbContext declares rules that only PostgreSQL enforces: check constraints, a unique PARTIAL index,
// numeric precision. The InMemory provider used by the unit tests silently ignores every one of them.
//
// These tests skip the API and write straight to the database through EF Core, to check that the schema created by
// the MIGRATIONS (not just the C# model) really contains those rules. This catches the classic mistake of changing
// OnModelCreating and forgetting `dotnet ef migrations add`.
//
// How to assert on a database error: SaveChanges throws DbUpdateException, whose InnerException is the
// PostgresException with a standard SqlState code (23505 = unique_violation, 23514 = check_violation) and the
// constraint name. Checking the NAME makes sure the right rule fired, not just "something failed".
// =====================================================================================================================

public class DatabaseSchemaTests(ShipmentApiFactory factory) : IntegrationTestBase(factory)
{
    [Fact]
    public async Task Migrations_AllApplied_NoPendingMigrations()
    {
        var pending = await WithDb(db => db.Database.GetPendingMigrationsAsync());

        Assert.Empty(pending);
    }

    [Fact]
    public async Task Migrations_MatchTheModel_NoChangesWaitingForANewMigration()
    {
        // If someone edits ShipmentDbContext / the entities without adding a migration, this fails.
        var hasChanges = await WithDb(db => Task.FromResult(db.Database.HasPendingModelChanges()));

        Assert.False(hasChanges, "The EF model changed but no migration was added: run `dotnet ef migrations add ...`.");
    }

    [Fact]
    public async Task UniqueDriverIndex_SecondActiveShipmentForSameDriver_IsRejected()
    {
        var driverId = Guid.NewGuid();
        await Insert(NewShipment(driverId, "DISPATCHED"));

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Insert(NewShipment(driverId, "IN_TRANSIT")));

        var pg = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, pg.SqlState);
        Assert.Equal("ux_shipments_driver_active", pg.ConstraintName);
    }

    [Fact]
    public async Task UniqueDriverIndex_IsPartial_FinishedShipmentsDoNotCount()
    {
        // The index has a filter: WHERE current_status IN ('DISPATCHED', 'IN_TRANSIT'). A driver with a history of
        // delivered shipments must still be able to take a new one. Testing the "allowed" side of a rule matters as
        // much as the "rejected" side: an index without the filter would pass the previous test and break production.
        var driverId = Guid.NewGuid();
        await Insert(NewShipment(driverId, "DELIVERED"));
        await Insert(NewShipment(driverId, "FAILED"));

        await Insert(NewShipment(driverId, "DISPATCHED")); // must not throw

        Assert.Equal(3, await WithDb(db => db.Shipments.CountAsync(s => s.AssignedDriverId == driverId)));
    }

    [Theory]
    [InlineData("LOST", 1, "ck_shipments_status")]   // not a known status
    [InlineData("CREATED", 0, "ck_shipments_weight")] // weight must be > 0
    public async Task CheckConstraints_InvalidRow_IsRejected(string status, decimal weightKg, string constraint)
    {
        var shipment = NewShipment(driverId: null, status);
        shipment.WeightKg = weightKg;

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Insert(shipment));

        var pg = Assert.IsType<PostgresException>(ex.InnerException);
        Assert.Equal(PostgresErrorCodes.CheckViolation, pg.SqlState);
        Assert.Equal(constraint, pg.ConstraintName);
    }

    [Fact]
    public async Task TrackingNumber_IsUnique()
    {
        var a = NewShipment(null, "CREATED");
        var b = NewShipment(null, "CREATED");
        b.TrackingNumber = a.TrackingNumber;
        await Insert(a);

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Insert(b));

        Assert.Equal("idx_shipments_tracking_number", Assert.IsType<PostgresException>(ex.InnerException).ConstraintName);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------

    private Task<int> Insert(ShipmentEntity shipment) => WithDb(db =>
    {
        db.Shipments.Add(shipment);
        return db.SaveChangesAsync();
    });

    private static ShipmentEntity NewShipment(Guid? driverId, string status) => new()
    {
        Id = Guid.NewGuid(),
        TrackingNumber = "LM-" + Guid.NewGuid().ToString("N")[..12].ToUpperInvariant(),
        SenderId = Guid.NewGuid(), SenderUserId = Guid.NewGuid(),
        RecipientId = Guid.NewGuid(), RecipientUserId = Guid.NewGuid(),
        AssignedDriverId = driverId,
        OriginAddress = "A", DestinationAddress = "B",
        WeightKg = 1m,
        CurrentStatus = status,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };
}
