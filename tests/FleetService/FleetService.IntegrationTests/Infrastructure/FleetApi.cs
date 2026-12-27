using System.Net.Http.Json;
using LastMile.Contracts;
using LastMile.Fleet.Controllers;
using LastMile.Fleet.Data;
using LastMile.Fleet.DTOs;
using LastMile.Messaging.Outbox;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Fleet.IntegrationTests.Infrastructure;

/// <summary>
/// FleetService with a real PostgreSQL and a real Kafka. It consumes TWO topics, so the tests play both AuthService and
/// ShipmentService. The shared part is in tests/LastMile/TestKit.Integration/ServiceApiFactory.cs.
/// </summary>
public sealed class FleetApiFactory : ServiceApiFactory<DriversController, FleetDbContext>
{
    protected override string ConnectionStringName => "FleetDb";
    protected override string[] ConsumedTopics => [Topics.AuthUserV1, Topics.ShipmentLifecycleV1];
    protected override string TablesToTruncate => "vehicles, drivers, inbox, outbox";
    protected override Type[] HostedServicesToRemove => [typeof(OutboxRelay<FleetDbContext>)];
}

[CollectionDefinition(Name)]
public sealed class FleetApiCollection : ICollectionFixture<FleetApiFactory>
{
    public const string Name = "FleetApi";
}

[Collection(FleetApiCollection.Name)]
public abstract class FleetIntegrationTest(FleetApiFactory factory) : IAsyncLifetime
{
    protected const string Drivers = "/api/v1/fleet/drivers";
    protected const string Vehicles = "/api/v1/fleet/vehicles";

    protected readonly FleetApiFactory Factory = factory;

    public Task InitializeAsync() => Factory.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    protected HttpClient AsDriver(Guid userId) => Factory.CreateClient().WithToken(TestTokens.User(userId, "DRIVER"));
    protected HttpClient AsAdmin() => Factory.CreateClient().WithToken(TestTokens.User(Guid.NewGuid(), "ADMIN"));

    protected static object DriverBody(string? license = null, string lastName = "Doe") => new
    {
        firstName = "Jane", lastName, phoneNumber = "+213 666", licenseNumber = license ?? $"LIC-{Guid.NewGuid():N}"
    };

    // ---- Arrange through the API: the same calls the portal makes ---------------------------------------------------------------

    protected Task<DriverDto> GivenDriver(Guid? userId = null, string? license = null, string lastName = "Doe") =>
        AsDriver(userId ?? Guid.NewGuid()).PutAsJsonAsync($"{Drivers}/me", DriverBody(license, lastName)).ReadAsync<DriverDto>();

    protected Task<VehicleDto> GivenVehicle(string? plate = null, string model = "Kangoo") => AsAdmin().PostAsJsonAsync(Vehicles,
        new { licensePlate = plate ?? $"P-{Guid.NewGuid():N}", model, capacityKg = 650 }).ReadAsync<VehicleDto>();

    protected Task<HttpResponseMessage> Assign(Guid vehicleId, Guid? driverId) =>
        AsAdmin().PutAsJsonAsync($"{Vehicles}/{vehicleId}/assignment", new { driverId });

    protected async Task<(DriverDto Driver, VehicleDto Vehicle)> GivenDriverOnShift()
    {
        var driver = await GivenDriver();
        var vehicle = await GivenVehicle();
        (await Assign(vehicle.Id, driver.Id)).EnsureSuccessStatusCode();
        driver = await AsDriver(driver.UserId).PutAsJsonAsync($"{Drivers}/me/availability", new { isAvailable = true })
            .ReadAsync<DriverDto>();
        return (driver, vehicle);
    }

    // ---- Assert helpers ---------------------------------------------------------------------------------------------------------

    protected Task<DriverDto> ReadDriver(Guid id) => AsAdmin().GetAsync($"{Drivers}/{id}").ReadAsync<DriverDto>();

    protected Task<List<string>> PublishedTypes() =>
        Factory.WithDb(db => db.Set<OutboxMessage>().OrderBy(m => m.Id).Select(m => m.EventType).ToListAsync());

    protected Task<int> ClearOutbox() => Factory.WithDb(db => db.Set<OutboxMessage>().ExecuteDeleteAsync());
}
