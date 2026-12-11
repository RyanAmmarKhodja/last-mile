using LastMile.Messaging.Outbox;
using LastMile.Shipments.Core;
using LastMile.Shipments.Data;
using LastMile.Shipments.Services;
using LastMile.Shipments.Services.Clients;
using LastMile.Shipments.UnitTests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace LastMile.Shipments.UnitTests.Services;

// =====================================================================================================================
// THE TEST BASE: how we build a ShipmentService with no network, no Postgres and no Kafka
// ---------------------------------------------------------------------------------------------------------------------
// ShipmentService's constructor needs 5 things. For each, we pick a TEST DOUBLE (a stand-in for the real thing):
//
//   Dependency              Real thing                    Test double used here               Kind of double
//   ----------------------  ----------------------------  ----------------------------------  -----------------
//   ShipmentDbContext       PostgreSQL                    EF Core InMemory provider           Fake (works, simplified)
//   AuthClient              HTTP → AuthService            real AuthClient + FakeHttpHandler   Stub (canned answers)
//   ProfileClient           HTTP → ProfileService         real ProfileClient + FakeHttpHandler Stub (canned answers)
//   ShipmentEventPublisher  IEventOutbox → outbox table   real publisher + NSubstitute IEventOutbox  Mock (we verify calls)
//   ILogger                 console/OTel                  NullLogger (discards everything)   Dummy (just fills a slot)
//
// Vocabulary (you'll see these words everywhere):
//   * SUT    = "System Under Test", the one class we are testing. Here: ShipmentService.
//   * Dummy  = passed in only because the constructor demands it; never used meaningfully.
//   * Stub   = returns pre-programmed answers so the SUT can run ("ProfileService says this client is ACTIVE").
//   * Mock   = something we ASSERT on afterwards ("was a ShipmentCreated event enqueued exactly once?").
//   * Fake   = a real, working but lightweight implementation (an in-memory database).
//
// xUnit creates a NEW instance of the test class for EVERY test method. So this constructor runs before each test,
// and every test gets a brand-new empty database and fresh fakes. Tests can't leak state into each other, and they
// can run in any order. That's why the database name is a new Guid each time.
//
// A note on the InMemory database: it is NOT Postgres. It ignores check constraints, unique filtered indexes
// (e.g. "one active shipment per driver") and SQL defaults. That's fine for UNIT tests of the service logic.
// Behaviour that depends on real SQL belongs in tests/ShipmentService/IntegrationTests (e.g. with Testcontainers).
// =====================================================================================================================

public abstract class ShipmentServiceTestBase : IDisposable
{
    protected readonly ShipmentDbContext Db;
    protected readonly FakeHttpHandler ProfileApi = new();
    protected readonly FakeHttpHandler AuthApi = new();
    protected readonly IEventOutbox Outbox = Substitute.For<IEventOutbox>();
    protected readonly ShipmentService Sut;

    protected ShipmentServiceTestBase()
    {
        var options = new DbContextOptionsBuilder<ShipmentDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        Db = new ShipmentDbContext(options);

        Sut = new ShipmentService(
            Db,
            new AuthClient(AuthApi.CreateClient("http://auth.test/")),
            new ProfileClient(ProfileApi.CreateClient("http://profile.test/")),
            new ShipmentEventPublisher(Outbox),
            NullLogger<ShipmentService>.Instance);
    }

    public void Dispose() => Db.Dispose(); // xUnit calls Dispose after each test: our "teardown".

    // ---- Arrange helpers: keep the tests themselves short and readable -------------------------------------------

    /// <summary>Registers a client profile in the fake ProfileService (reachable by profile id AND by user id).</summary>
    protected ClientProfile GivenClientProfile(Guid? userId = null, string address = "1 Default St", string status = "ACTIVE")
    {
        var profile = new ClientProfile(Guid.NewGuid(), userId ?? Guid.NewGuid(), "Test", "Client", address, status);
        ProfileApi.RespondJson($"api/v1/profiles/clients/{profile.Id}", profile);
        ProfileApi.RespondJson($"api/v1/profiles/clients/by-user/{profile.UserId}", profile);
        return profile;
    }

    /// <summary>Registers an account in the fake AuthService's email lookup.</summary>
    protected void GivenAccount(string email, Guid userId, string role = "CLIENT", bool isActive = true) =>
        AuthApi.RespondJson($"api/v1/users/lookup?email={Uri.EscapeDataString(email)}", new UserLookup(userId, role, isActive));

    /// <summary>
    /// Puts an existing shipment straight into the database, already moved to the state the test needs.
    /// We build it with the real domain model (Shipment.Create / Dispatch / Pickup) so the data is always valid.
    /// </summary>
    protected async Task<Shipment> GivenShipmentInDb(Guid? senderUserId = null, Guid? recipientUserId = null,
        Guid? driverUserId = null, bool pickedUp = false)
    {
        var parties = new ShipmentParties(Guid.NewGuid(), senderUserId ?? Guid.NewGuid(), Guid.NewGuid(), recipientUserId ?? Guid.NewGuid());
        var shipment = Shipment.Create(parties, "1 Origin St", "2 Destination Ave", 3m, "seed", notes: null);
        if (driverUserId is { } d) shipment.Dispatch(Guid.NewGuid(), d, Guid.NewGuid(), "seed");
        if (pickedUp) shipment.Pickup("seed");

        Db.Shipments.Add(shipment.ToEntity());
        await Db.SaveChangesAsync();

        // IMPORTANT: forget everything EF is tracking. Otherwise the SUT would get our in-memory objects back
        // instead of loading them from the database, which is not what happens in a real HTTP request.
        Db.ChangeTracker.Clear();
        return shipment;
    }
}
