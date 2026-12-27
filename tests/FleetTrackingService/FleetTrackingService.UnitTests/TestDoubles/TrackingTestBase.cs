using LastMile.Tracking.Data;
using LastMile.Tracking.Models;
using LastMile.Tracking.Options;
using LastMile.Tracking.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace LastMile.Tracking.UnitTests.TestDoubles;

// =====================================================================================================================
// CONTROLLING TIME
// ---------------------------------------------------------------------------------------------------------------------
// "A ping older than 10 minutes is refused." How do you test that without waiting 10 minutes? The service doesn't call
// DateTimeOffset.UtcNow: it asks an injected TimeProvider. Production passes the real clock, tests pass a FakeTimeProvider
// that says whatever we want. So `Now` below is a constant, and each test gives exactly the same result today and in 2030.
//
// Compare with ClientProfile.Create in ProfileService, which reads UtcNow itself: its tests can only check "later than
// before". Injecting the clock is what makes time testable.
// =====================================================================================================================

public abstract class TrackingTestBase : IDisposable
{
    protected static readonly DateTimeOffset Now = new(2026, 11, 11, 10, 0, 0, TimeSpan.Zero);

    protected readonly FakeTimeProvider Clock = new(Now);
    protected readonly RedisStub Redis = new();
    protected readonly TrackingOptions Options = new();

    private readonly ServiceProvider _services;
    protected readonly TrackingDbContext Db;
    protected readonly LivePositionStore Live;
    protected readonly DriverContextCache Contexts;

    protected TrackingTestBase()
    {
        // DriverContextCache is a singleton that opens its own DI scope to get a DbContext, so it needs a (tiny) container.
        // Both contexts use the same database name, so they see the same data.
        var dbName = Guid.NewGuid().ToString();
        _services = new ServiceCollection()
            .AddDbContext<TrackingDbContext>(o => o.UseInMemoryDatabase(dbName))
            .AddMemoryCache()
            .BuildServiceProvider();
        Db = new TrackingDbContext(new DbContextOptionsBuilder<TrackingDbContext>().UseInMemoryDatabase(dbName).Options);

        var options = Microsoft.Extensions.Options.Options.Create(Options);
        Live = new LivePositionStore(Redis.Connection, options);
        Contexts = new DriverContextCache(_services.GetRequiredService<IServiceScopeFactory>(),
            _services.GetRequiredService<IMemoryCache>(), options);
    }

    public void Dispose()
    {
        Db.Dispose();
        _services.Dispose();
    }

    protected async Task<TrackedDriverEntity> GivenDriver(bool available = true, string status = "ACTIVE", Guid? vehicleId = null)
    {
        var driver = new TrackedDriverEntity
        {
            DriverId = Guid.NewGuid(), UserId = Guid.NewGuid(), Status = status, IsAvailable = available, VehicleId = vehicleId
        };
        Db.Drivers.Add(driver);
        await SaveAndForget();
        return driver;
    }

    protected async Task<TrackedShipmentEntity> GivenShipment(Guid? driverId = null, string status = "IN_TRANSIT", Guid? vehicleId = null)
    {
        var shipment = new TrackedShipmentEntity
        {
            ShipmentId = Guid.NewGuid(), TrackingNumber = $"LM-{Guid.NewGuid():N}"[..15].ToUpperInvariant(), Status = status,
            DriverId = driverId, VehicleId = vehicleId
        };
        Db.Shipments.Add(shipment);
        await SaveAndForget();
        return shipment;
    }

    protected async Task SaveAndForget()
    {
        await Db.SaveChangesAsync();
        Db.ChangeTracker.Clear();
    }
}
