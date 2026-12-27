using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LastMile.Messaging.Outbox;
using LastMile.Shipments.Data;
using LastMile.Shipments.DTOs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LastMile.Shipments.IntegrationTests.Infrastructure;

// =====================================================================================================================
// SHARING ONE APP BETWEEN TEST CLASSES: xUnit "collection fixtures"
// ---------------------------------------------------------------------------------------------------------------------
// In unit tests every test got brand-new objects. That's too slow here (a Docker container per test!), so:
//   * [CollectionDefinition] declares a group named "ShipmentApi" that shares ONE ShipmentApiFactory;
//   * every test class marked [Collection("ShipmentApi")] receives that same factory in its constructor;
//   * xUnit runs the tests of a collection ONE AT A TIME, so they never step on each other's data.
// xUnit creates the fixture before the first test of the collection and disposes it after the last one.
// =====================================================================================================================

[CollectionDefinition(Name)]
public sealed class ShipmentApiCollection : ICollectionFixture<ShipmentApiFactory>
{
    public const string Name = "ShipmentApi";
}

/// <summary>
/// Base class for every integration test: resets state before each test and offers small helpers.
/// </summary>
/// <remarks>
/// IAsyncLifetime on a TEST CLASS means: InitializeAsync runs before EACH test (xUnit builds a new instance per
/// test), DisposeAsync after it. That's our per-test "setup".
/// </remarks>
[Collection(ShipmentApiCollection.Name)]
public abstract class IntegrationTestBase(ShipmentApiFactory factory) : IAsyncLifetime
{
    protected readonly ShipmentApiFactory Factory = factory;

    /// <summary>Must match the API's JSON: camelCase and enums as strings ("CREATED", not 0).</summary>
    protected static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public Task InitializeAsync() => Factory.ResetAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    // ---- HTTP clients -----------------------------------------------------------------------------------------------

    /// <summary>An HttpClient for the in-memory app, logged in with the given JWT (or anonymous when null).</summary>
    protected HttpClient ClientWithToken(string? jwt)
    {
        var client = Factory.CreateClient();
        if (jwt is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    protected HttpClient AsClient(Guid userId) => ClientWithToken(TestTokens.Client(userId));
    protected HttpClient AsDriver(Guid userId) => ClientWithToken(TestTokens.Driver(userId));
    protected HttpClient AsAdmin() => ClientWithToken(TestTokens.Admin());
    protected HttpClient Anonymous() => ClientWithToken(null);

    // ---- Arrange helpers ------------------------------------------------------------------------------------------------

    /// <summary>A sender and a recipient that the stubbed Profile/Auth services know about.</summary>
    protected (Guid SenderUserId, Guid RecipientProfileId, string RecipientEmail) GivenSenderAndRecipient()
    {
        var sender = (Id: Guid.NewGuid(), UserId: Guid.NewGuid());
        var recipient = (Id: Guid.NewGuid(), UserId: Guid.NewGuid());
        var email = $"recipient-{recipient.UserId:N}@example.com";
        DownstreamStubs.ClientProfile(Factory.Downstream, sender.Id, sender.UserId, "1 Sender St");
        DownstreamStubs.ClientProfile(Factory.Downstream, recipient.Id, recipient.UserId, "2 Recipient Ave");
        DownstreamStubs.Account(Factory.Downstream, email, recipient.UserId);
        return (sender.UserId, recipient.Id, email);
    }

    /// <summary>Creates a shipment through the API (POST), as a client, and returns it.</summary>
    protected async Task<(ShipmentDto Shipment, Guid SenderUserId)> GivenCreatedShipment(decimal weightKg = 3m)
    {
        var (senderUserId, _, recipientEmail) = GivenSenderAndRecipient();
        var response = await AsClient(senderUserId).PostAsJsonAsync("/api/v1/shipments",
            new { recipientEmail, weightKg }, Json);
        response.EnsureSuccessStatusCode(); // a failing ARRANGE step should fail loudly, not hide behind a later assert
        return ((await response.Content.ReadFromJsonAsync<ShipmentDto>(Json))!, senderUserId);
    }

    // ---- Looking straight into the database ------------------------------------------------------------------------
    // The API's answer isn't the whole truth. We also check what was really COMMITTED, with a fresh DbContext
    // (a new DI scope), exactly like the next HTTP request would see it.

    protected async Task<T> WithDb<T>(Func<ShipmentDbContext, Task<T>> query)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<ShipmentDbContext>());
    }

    protected Task<List<OutboxMessage>> OutboxRows() =>
        WithDb(db => db.Set<OutboxMessage>().AsNoTracking().OrderBy(m => m.Id).ToListAsync());
}
