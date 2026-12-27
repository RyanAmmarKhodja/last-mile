using LastMile.Contracts;
using LastMile.Messaging.Outbox;
using LastMile.Profile.Controllers;
using LastMile.Profile.Core;
using LastMile.Profile.Data;
using LastMile.Profile.Enums;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Profile.IntegrationTests.Infrastructure;

// =====================================================================================================================
// PROFILESERVICE, FOR REAL
// ---------------------------------------------------------------------------------------------------------------------
//   Program.cs, HTTP pipeline, JWT checks     REAL  (tokens signed with a test key)
//   PostgreSQL 16, migrations, constraints    REAL  (throwaway container)
//   Kafka, the background consumer            REAL  (throwaway container; the test publishes as if it were AuthService)
//   OutboxRelay (outbox table → Kafka)        REMOVED: it needs the Schema Registry. We check the outbox table instead.
//
// The work is done by ServiceApiFactory, in tests/LastMile/TestKit.Integration.
// =====================================================================================================================

public sealed class ProfileApiFactory : ServiceApiFactory<ClientProfilesController, ProfileDbContext>
{
    protected override string ConnectionStringName => "ProfileDb";
    protected override string[] ConsumedTopics => [Topics.AuthUserV1];
    protected override string TablesToTruncate => "clients, admins, inbox, outbox";
    protected override Type[] HostedServicesToRemove => [typeof(OutboxRelay<ProfileDbContext>)];
}

/// <summary>One app and one set of containers, shared by every class marked with this collection.</summary>
[CollectionDefinition(Name)]
public sealed class ProfileApiCollection : ICollectionFixture<ProfileApiFactory>
{
    public const string Name = "ProfileApi";
}

[Collection(ProfileApiCollection.Name)]
public abstract class ProfileIntegrationTest(ProfileApiFactory factory) : IAsyncLifetime
{
    protected readonly ProfileApiFactory Factory = factory;

    public Task InitializeAsync() => Factory.ResetAsync(); // before each test
    public Task DisposeAsync() => Task.CompletedTask;

    protected HttpClient AsClient(Guid userId) => Factory.CreateClient().WithToken(TestTokens.User(userId, "CLIENT"));
    protected HttpClient AsAdmin(Guid? userId = null) =>
        Factory.CreateClient().WithToken(TestTokens.User(userId ?? Guid.NewGuid(), "ADMIN"));

    protected static object Body(string firstName = "Jane", string lastName = "Doe", string? address = "12 Rue Didouche") =>
        new { firstName, lastName, companyName = "Acme", phoneNumber = "+213 555", address };

    protected Task<List<OutboxMessage>> OutboxRows() =>
        Factory.WithDb(db => db.Set<OutboxMessage>().AsNoTracking().OrderBy(m => m.Id).ToListAsync());

    /// <summary>Puts a client straight into the database, when the test is about something else than creating it.</summary>
    protected async Task<ClientProfile> GivenClient(string firstName = "Jane", string lastName = "Doe",
        string? company = "Acme", ProfileStatus status = ProfileStatus.ACTIVE)
    {
        var now = DateTimeOffset.UtcNow;
        var profile = ClientProfile.Rehydrate(Guid.NewGuid(), Guid.NewGuid(), firstName, lastName, company, "+213 555",
            "12 Rue Didouche", status, now, now);
        await Factory.WithDb(db =>
        {
            db.Clients.Add(profile.ToEntity());
            return db.SaveChangesAsync();
        });
        return profile;
    }
}
