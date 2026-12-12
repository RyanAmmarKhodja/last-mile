using LastMile.Messaging.Outbox;
using LastMile.Shipments.Controllers;
using LastMile.Shipments.Data;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Testcontainers.PostgreSql;
using WireMock.Server;

namespace LastMile.Shipments.IntegrationTests.Infrastructure;

// =====================================================================================================================
// THE FACTORY: boots the REAL ShipmentService, in memory, wired to test infrastructure
// ---------------------------------------------------------------------------------------------------------------------
// WebApplicationFactory<T> (package Microsoft.AspNetCore.Mvc.Testing) runs ShipmentService's real Program.cs:
// the same DI registrations, middleware, controllers, JSON settings, exception handler and EF migrations. But instead
// of listening on a port, it uses an in-memory TestServer, and CreateClient() gives an HttpClient that talks to it.
//
// T can be ANY public type from the app's assembly; the factory only uses it to find the assembly and its entry
// point. We use ShipmentsController, so Program.cs needs no `public partial class Program` change.
//
// What is REAL and what is REPLACED:
//
//   Component                    In these tests                                    Why
//   ---------------------------  ------------------------------------------------  ----------------------------------
//   Program.cs, middleware,      REAL                                              that's what we're testing
//   controllers, services
//   PostgreSQL                   REAL Postgres 16 in a throwaway Docker container  constraints, indexes, migrations,
//                                (Testcontainers), same image as docker-compose     jsonb, transactions all real
//   AuthService/Profile/Fleet    WireMock: a real HTTP server on localhost that    real HttpClient, real timeouts,
//   HTTP APIs                    returns the JSON we tell it to                    real M2M token handler
//   AuthService token signing    our own RSA key (TestTokens)                      can't use AuthService's private key
//   Kafka (OutboxRelay)          REMOVED; we assert on the outbox TABLE instead   see below
//
// Why no Kafka? With the outbox pattern, ShipmentService's job ENDS when the event row is committed to the `outbox`
// table in the same transaction as the shipment. Shipping rows to Kafka is OutboxRelay's job, in the shared
// LastMile.Messaging library, and belongs in that library's own tests. Removing the relay keeps these tests fast and
// stops them from depending on a Kafka broker.
//
// LIFETIME: one factory = one app + one Postgres container + one WireMock server, shared by every test class in the
// "ShipmentApi" collection (see ShipmentApiCollection.cs). Starting a container takes seconds, so we do it once per
// run, not once per test. Isolation between tests comes from ResetAsync(), called before each test.
// =====================================================================================================================

public sealed class ShipmentApiFactory : WebApplicationFactory<ShipmentsController>, IAsyncLifetime
{
    // Same image as docker-compose.yml, so tests run against the version production uses.
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();

    /// <summary>Stub for AuthService, ProfileService and FleetService (their URL paths don't overlap, so one server is enough).</summary>
    public WireMockServer Downstream { get; private set; } = null!;

    // ---- Startup / teardown (xUnit's IAsyncLifetime) ----------------------------------------------------------------

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();      // docker run postgres:16-alpine, on a random free host port
        Downstream = WireMockServer.Start(); // also a random free port
        _ = Services; // touching Services builds the host: Program.cs runs, migrations are applied
    }

    // Explicit implementation: WebApplicationFactory already has a DisposeAsync() returning ValueTask.
    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();      // stop the app
        Downstream.Stop();
        await _postgres.DisposeAsync(); // the container is deleted: nothing left behind on your machine
    }

    // ---- How the app is configured for tests --------------------------------------------------------------------------

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // A dedicated environment name: appsettings.Development.json and Development-only code paths don't apply.
        builder.UseEnvironment("Testing");

        // UseSetting overrides configuration BEFORE Program.cs reads it. Program reads the connection string and the
        // service URLs directly from builder.Configuration at startup, so they must be set this way (not later).
        builder.UseSetting("ConnectionStrings:ShipmentDb", _postgres.GetConnectionString());
        builder.UseSetting("Services:AuthBaseUrl", Downstream.Url);
        builder.UseSetting("Services:ProfileBaseUrl", Downstream.Url);
        builder.UseSetting("Services:FleetBaseUrl", Downstream.Url);
        builder.UseSetting("Services:ClientSecret", "test-secret");
        builder.UseSetting("Services:TimeoutSeconds", "1"); // keeps the timeout test short
        builder.UseSetting("Jwt:MetadataAddress", "http://not-used.invalid/"); // replaced below

        // ConfigureTestServices runs AFTER Program.cs's registrations, so what we register here wins.
        builder.ConfigureTestServices(services =>
        {
            // 1. Trust our test signing key instead of downloading AuthService's keys.
            //    Setting Configuration makes JwtBearer use these values and never fetch the metadata address.
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                var config = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                config.SigningKeys.Add(TestTokens.SigningKey);
                o.Configuration = config;
            });

            // 2. Remove the background service that pushes outbox rows to Kafka (see the header comment).
            var relay = services.Single(d => d.ImplementationType == typeof(OutboxRelay<ShipmentDbContext>));
            services.Remove(relay);
        });
    }

    // ---- Per-test isolation -------------------------------------------------------------------------------------------

    /// <summary>
    /// Empties the tables and forgets the WireMock stubs, so every test starts from a clean slate.
    /// Tests in one collection run one after another, never in parallel, so this is safe.
    /// </summary>
    public async Task ResetAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShipmentDbContext>();
        // TRUNCATE is much faster than DELETE and resets the outbox identity counter. The schema (tables, indexes,
        // constraints) stays: it was created once by the migrations at startup.
        await db.Database.ExecuteSqlRawAsync("TRUNCATE shipment_status, shipments, outbox RESTART IDENTITY CASCADE");

        Downstream.Reset();
        DownstreamStubs.M2MTokenEndpoint(Downstream); // every test needs this one; see DownstreamStubs
    }
}
