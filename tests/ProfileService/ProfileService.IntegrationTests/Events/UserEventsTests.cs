using LastMile.Contracts;
using LastMile.Contracts.Auth;
using LastMile.Messaging.Inbox;
using LastMile.Profile.DTOs;
using LastMile.Profile.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Profile.IntegrationTests.Events;

// =====================================================================================================================
// KAFKA IN, DATABASE OUT
// ---------------------------------------------------------------------------------------------------------------------
// The test plays AuthService: it publishes to a real broker, and the app's own background consumer does the rest.
//
//   test ──PublishAsync──▶ Kafka (auth.user.v1) ──▶ AuthUserConsumer ──▶ one transaction: inbox + clients + outbox
//     ▲                                                                                         │
//     └────────────── PublishAndWaitAsync polls until the inbox row is committed ◀──────────────┘
//
// The unit tests already check what each event does. These check the machinery around the handler.
// =====================================================================================================================

public class UserEventsTests(ProfileApiFactory factory) : ProfileIntegrationTest(factory)
{
    private static UserRegistered Registered(Guid userId, string? address = "12 Rue Didouche") => new(userId,
        "jane@example.com", UserRole.CLIENT, new RegistrationProfile("Jane", "Doe", "+213 555", null, address, null));

    [Fact]
    public async Task UserRegistered_MakesTheProfileAvailableOverHttp()
    {
        var userId = Guid.NewGuid();

        await Factory.PublishAndWaitAsync(userId.ToString(), Registered(userId));

        // The complete story: sign up in AuthService, open "my profile" in the portal.
        var me = await AsClient(userId).GetAsync("/api/v1/profiles/clients/me").ReadAsync<ClientProfileDto>();
        Assert.Equal("12 Rue Didouche", me.Address);
        Assert.Equal("ClientCreated", Assert.Single(await OutboxRows()).EventType);
    }

    [Fact]
    public async Task SameEventDeliveredTwice_IsProcessedOnce()
    {
        var userId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        await Factory.PublishAndWaitAsync(userId.ToString(), Registered(userId), eventId);
        await AsClient(userId).GetAsync("/api/v1/profiles/clients/me").ReadAsync<ClientProfileDto>();

        // To prove the INBOX skips the duplicate (and not the handler's own "already exists" check), remove the profile
        // first. If the event were handled again, the profile would come back.
        await Factory.WithDb(db => db.Clients.ExecuteDeleteAsync());
        await Factory.Kafka.PublishAsync(userId.ToString(), Registered(userId), eventId);

        // How do you wait for something that must NOT happen? Publish another event behind it. The topic has one partition,
        // so once the second event is processed, the duplicate before it has been dealt with as well.
        await Factory.PublishAndWaitAsync("marker", new UserEmailChanged(Guid.NewGuid(), "marker@example.com"));

        Assert.Equal(0, await Factory.WithDb(db => db.Clients.CountAsync()));
    }

    [Fact]
    public async Task EventsOfOneUser_AreAppliedInOrder()
    {
        var userId = Guid.NewGuid();
        var key = userId.ToString();

        await Factory.Kafka.PublishAsync(key, Registered(userId));
        await Factory.Kafka.PublishAsync(key, new UserDeactivated(userId, UserRole.CLIENT));
        await Factory.Kafka.PublishAsync(key, new UserReactivated(userId, UserRole.CLIENT));
        await Factory.PublishAndWaitAsync(key, new UserDeleted(userId, UserRole.CLIENT)); // waiting for the last is enough

        Assert.Equal("DELETED", await Factory.WithDb(db => db.Clients.Select(c => c.Status).SingleAsync()));
        Assert.Equal(["ClientCreated", "ClientDeactivated", "ClientReactivated", "ClientDeleted"],
            (await OutboxRows()).Select(m => m.EventType));
    }

    [Fact]
    public async Task InvalidEvent_GoesToTheDeadLetterTopic_AndDoesNotBlockTheNextOne()
    {
        // A "poison message": it will fail every time. If the consumer retried it forever, nobody could register anymore.
        var broken = Guid.NewGuid();
        var healthy = Guid.NewGuid();

        var brokenEventId = await Factory.Kafka.PublishAsync(broken.ToString(), Registered(broken, address: null));
        await Factory.PublishAndWaitAsync(healthy.ToString(), Registered(healthy));

        var error = await Factory.Kafka.DeadLetterErrorAsync(Topics.AuthUserV1, broken.ToString());
        Assert.Contains("Address is required", error);
        Assert.Equal(healthy, await Factory.WithDb(db => db.Clients.Select(c => c.UserId).SingleAsync()));
        // The failed event's transaction was rolled back completely, inbox row included: it can be replayed once fixed.
        Assert.False(await Factory.WithDb(db => db.Set<InboxMessage>().AnyAsync(m => m.EventId == brokenEventId)));
    }
}
