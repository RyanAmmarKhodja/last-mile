using LastMile.Messaging.Inbox;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Testcontainers.PostgreSql;
using Xunit;

namespace LastMile.TestKit.Integration;

// =====================================================================================================================
// THE COMMON FACTORY: boots a real service against a real PostgreSQL and a real Kafka
// ---------------------------------------------------------------------------------------------------------------------
// Same idea as ShipmentApiFactory (read that one first: it explains WebApplicationFactory step by step). Profile, Fleet
// and Tracking need the same setup three times, so the common part lives here, and each service has a small subclass that
// says what differs: the connection string's name, the topics it consumes, the tables to empty between tests.
//
// TEntryPoint = any public type of the service's assembly (we use a controller). TDbContext = the service's DbContext.
// =====================================================================================================================

public abstract class ServiceApiFactory<TEntryPoint, TDbContext> : WebApplicationFactory<TEntryPoint>, IAsyncLifetime
    where TEntryPoint : class
    where TDbContext : DbContext
{
    private PostgreSqlContainer _postgres = null!;

    public KafkaHarness Kafka { get; } = new();

    // ---- What each service fills in -----------------------------------------------------------------------------------

    protected abstract string ConnectionStringName { get; }
    protected abstract string[] ConsumedTopics { get; }

    /// <summary>Tables to empty before each test, comma-separated. Include "inbox", and "outbox" if the service has one.</summary>
    protected abstract string TablesToTruncate { get; }

    protected virtual string PostgresImage => "postgres:16-alpine"; // same as docker-compose.yml

    /// <summary>Background services that would disturb the tests.</summary>
    protected virtual Type[] HostedServicesToRemove => [];

    protected virtual Task StartExtraContainersAsync() => Task.CompletedTask;
    protected virtual Task StopExtraContainersAsync() => Task.CompletedTask;
    protected virtual void ConfigureMore(IWebHostBuilder builder) { }
    protected virtual Task ResetMoreAsync() => Task.CompletedTask;

    // ---- Startup / teardown: once per test run -------------------------------------------------------------------------

    public async Task InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder(PostgresImage).Build();
        // Containers don't depend on each other: start them in parallel.
        await Task.WhenAll(_postgres.StartAsync(), Kafka.StartAsync(ConsumedTopics), StartExtraContainersAsync());
        _ = Services; // runs the real Program.cs: migrations, then the Kafka consumer starts
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync(); // the app first (it closes its consumer cleanly), then what it was connected to
        await Kafka.DisposeAsync();
        await StopExtraContainersAsync();
        await _postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing"); // appsettings.Development.json (e.g. demo vehicles) doesn't apply
        builder.UseSetting($"ConnectionStrings:{ConnectionStringName}", _postgres.GetConnectionString());
        builder.UseSetting("Kafka:BootstrapServers", Kafka.BootstrapServers);
        builder.UseSetting("Jwt:MetadataAddress", "http://not-used.invalid/");
        ConfigureMore(builder);

        builder.ConfigureTestServices(services =>
        {
            // Trust the test key instead of downloading AuthService's public keys.
            services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
            {
                var config = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                config.SigningKeys.Add(TestTokens.SigningKey);
                o.Configuration = config;
            });

            foreach (var type in HostedServicesToRemove)
                services.Remove(services.Single(d => d.ImplementationType == type));
        });
    }

    // ---- For the tests ------------------------------------------------------------------------------------------------

    /// <summary>Empties the tables. Called before each test; tests of one collection run one at a time, so it's safe.</summary>
    public async Task ResetAsync()
    {
#pragma warning disable EF1002 // table names can't be SQL parameters, and these come from our own code, not from a user
        await WithDb(db => db.Database.ExecuteSqlRawAsync($"TRUNCATE {TablesToTruncate} RESTART IDENTITY CASCADE"));
#pragma warning restore EF1002
        await ResetMoreAsync();
    }

    /// <summary>Runs a query on a fresh DbContext, so we see what was really committed.</summary>
    public async Task<T> WithDb<T>(Func<TDbContext, Task<T>> query)
    {
        await using var scope = Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<TDbContext>());
    }

    /// <summary>Publishes an event, then waits until the app has fully processed it.</summary>
    /// <remarks>
    /// How do we know it's "fully processed"? The consumer inserts the event id into the `inbox` table in the SAME
    /// transaction as the change. So the moment the inbox row is visible, the change is committed too. That makes the
    /// inbox a precise signal, with no guessing and no sleeping. It also works for events that change nothing.
    /// </remarks>
    public async Task PublishAndWaitAsync<TPayload>(string key, TPayload payload, Guid? eventId = null) where TPayload : notnull
    {
        var id = await Kafka.PublishAsync(key, payload, eventId);
        await Eventually.TrueAsync(() => WithDb(db => db.Set<InboxMessage>().AnyAsync(m => m.EventId == id)),
            $"{typeof(TPayload).Name} {id} processed (a row in the inbox table)");
    }
}
