using LastMile.Tracking.IntegrationTests.Infrastructure;
using LastMile.Tracking.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LastMile.Tracking.IntegrationTests.Database;

/// <summary>
/// The history table is written in raw SQL in the migration (EF can't describe partitions), so the compiler and EF check
/// nothing about it. All the more reason to test it.
/// </summary>
public class DatabaseSchemaTests(TrackingApiFactory factory) : TrackingIntegrationTest(factory)
{
    private static LocationHistoryEntity Point(DateTimeOffset at) => new()
    {
        DriverId = Guid.NewGuid(), Latitude = 36.75, Longitude = 3.05, RecordedAt = at, ReceivedAt = at
    };

    [Fact]
    public async Task Migrations_MatchTheModel() =>
        Assert.False(await Factory.WithDb(db => Task.FromResult(db.Database.HasPendingModelChanges())),
            "The EF model changed but no migration was added: run `dotnet ef migrations add ...`.");

    [Fact]
    public async Task History_TodaysPoint_LandsInTodaysPartition()
    {
        var now = DateTimeOffset.UtcNow;
        await Save(Point(now));

        // tableoid tells which partition really holds a row.
        var table = await Factory.WithDb(db => db.Database
            .SqlQuery<string>($"""SELECT tableoid::regclass::text AS "Value" FROM location_history""").SingleAsync());

        Assert.Equal($"location_history_p{now:yyyyMMdd}", table);
    }

    [Fact]
    public async Task History_DayWithoutPartition_GoesToTheDefaultOne_InsteadOfFailing()
    {
        await Save(Point(new DateTimeOffset(2040, 6, 1, 0, 0, 0, TimeSpan.Zero))); // without the safety net: "no partition found"

        Assert.Equal(1, await Factory.WithDb(db => db.Database
            .SqlQuery<int>($"""SELECT count(*)::int AS "Value" FROM location_history_default""").SingleAsync()));
    }

    [Fact]
    public async Task History_PostGisPoint_HasLongitudeFirst()
    {
        // People say "latitude, longitude"; PostGIS wants (x, y) = (longitude, latitude). Swapping them puts Algiers in the sea,
        // and nothing fails. This is the only place that would notice.
        await Save(Point(DateTimeOffset.UtcNow));

        var lon = await Factory.WithDb(db => db.Database
            .SqlQuery<double>($"""SELECT ST_X(position::geometry) AS "Value" FROM location_history""").SingleAsync());

        Assert.Equal(3.05, lon, precision: 6);
    }

    [Fact]
    public async Task Shipment_UnknownStatus_IsRejected()
    {
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Save(new TrackedShipmentEntity
        {
            ShipmentId = Guid.NewGuid(), TrackingNumber = "LM-1", Status = "LOST", UpdatedAt = DateTimeOffset.UtcNow
        }));

        Assert.Equal("ck_tracked_shipments_status", Assert.IsType<PostgresException>(ex.InnerException).ConstraintName);
    }
}
