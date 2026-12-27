using System.Net.Http.Json;
using LastMile.Contracts;
using LastMile.Tracking.Controllers;
using LastMile.Tracking.Data;
using LastMile.Tracking.Models;
using LastMile.Tracking.Services.Background;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Testcontainers.Redis;

namespace LastMile.Tracking.IntegrationTests.Infrastructure;

// =====================================================================================================================
// THREE CONTAINERS: PostgreSQL + PostGIS, Kafka, and Redis
// ---------------------------------------------------------------------------------------------------------------------
// The unit tests replace Redis with a stub, so they never run the Lua scripts, where half of this service's logic lives
// (the "newer than the stored ping" check, the map index, the live messages). Here they run for real.
//
// The three timer jobs are switched off: a job that fires in the middle of another test would change its data at random.
// Background/BackgroundJobsTests starts them itself, one at a time, when it is ready.
// =====================================================================================================================

public sealed class TrackingApiFactory : ServiceApiFactory<LiveController, TrackingDbContext>
{
    private readonly RedisContainer _redis = new RedisBuilder("redis:7.4-alpine").Build();

    protected override string ConnectionStringName => "TrackingDb";
    protected override string PostgresImage => "postgis/postgis:16-3.4-alpine"; // location_history has a GEOGRAPHY column
    protected override string[] ConsumedTopics => [Topics.FleetDriverV1, Topics.ShipmentLifecycleV1];
    protected override string TablesToTruncate => "tracked_drivers, tracked_shipments, location_history, inbox";
    protected override Type[] HostedServicesToRemove =>
        [typeof(PositionSampler), typeof(LiveSweeper), typeof(HistoryMaintenance)];

    public IDatabase Redis => Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();

    protected override Task StartExtraContainersAsync() => _redis.StartAsync();
    protected override Task StopExtraContainersAsync() => _redis.DisposeAsync().AsTask();

    protected override void ConfigureMore(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Redis", $"{_redis.GetConnectionString()},abortConnect=false");
        // Faster than production (15 s and 1 s), so the stream tests don't have to wait.
        builder.UseSetting("Tracking:HeartbeatInterval", "00:00:00.500");
        builder.UseSetting("Tracking:FleetStreamInterval", "00:00:00.100");
    }

    protected override async Task ResetMoreAsync()
    {
        var keys = (RedisKey[])(await Redis.ExecuteAsync("KEYS", "tracking:*"))!;
        if (keys.Length > 0) await Redis.KeyDeleteAsync(keys);
    }
}

[CollectionDefinition(Name)]
public sealed class TrackingApiCollection : ICollectionFixture<TrackingApiFactory>
{
    public const string Name = "TrackingApi";
}

[Collection(TrackingApiCollection.Name)]
public abstract class TrackingIntegrationTest(TrackingApiFactory factory) : IAsyncLifetime
{
    protected const string Api = "/api/v1/tracking";

    protected readonly TrackingApiFactory Factory = factory;

    public Task InitializeAsync() => Factory.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    protected HttpClient Anonymous() => Factory.CreateClient();
    protected HttpClient AsDriver(Guid userId) => Factory.CreateClient().WithToken(TestTokens.User(userId, "DRIVER"));
    protected HttpClient AsAdmin() => Factory.CreateClient().WithToken(TestTokens.User(Guid.NewGuid(), "ADMIN"));
    protected HttpClient AsGateway() => Factory.CreateClient().WithToken(TestTokens.Service("tracking-service", "tracking:ingest"));

    /// <summary>A driver in the read model. (Filling it from Kafka is tested in Events/; here we go straight to the table.)</summary>
    protected async Task<TrackedDriverEntity> GivenDriver(bool available = true)
    {
        var driver = new TrackedDriverEntity
        {
            DriverId = Guid.NewGuid(), UserId = Guid.NewGuid(), IsAvailable = available, UpdatedAt = DateTimeOffset.UtcNow
        };
        await Save(driver);
        return driver;
    }

    /// <summary>A shipment being carried by a driver.</summary>
    protected async Task<(TrackedDriverEntity Driver, TrackedShipmentEntity Shipment)> GivenDelivery(string status = "IN_TRANSIT")
    {
        var driver = await GivenDriver(available: false);
        var shipment = new TrackedShipmentEntity
        {
            ShipmentId = Guid.NewGuid(), TrackingNumber = $"LM-{Guid.NewGuid():N}"[..15].ToUpperInvariant(), Status = status,
            DriverId = driver.DriverId, VehicleId = Guid.NewGuid(), UpdatedAt = DateTimeOffset.UtcNow
        };
        await Save(shipment);
        return (driver, shipment);
    }

    protected Task<int> Save(object entity) => Factory.WithDb(db =>
    {
        db.Add(entity);
        return db.SaveChangesAsync();
    });

    protected Task<int> SetStatus(TrackedShipmentEntity shipment, string status) => Factory.WithDb(db =>
        db.Shipments.Where(s => s.ShipmentId == shipment.ShipmentId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, status)));

    /// <summary>Posts a ping as the driver's phone would.</summary>
    protected Task<HttpResponseMessage> Ping(TrackedDriverEntity driver, double lat = 36.75, double lon = 3.05, int secondsAgo = 0) =>
        AsDriver(driver.UserId).PostAsJsonAsync($"{Api}/telemetry",
            new { latitude = lat, longitude = lon, timestamp = DateTimeOffset.UtcNow.AddSeconds(-secondsAgo) });
}
