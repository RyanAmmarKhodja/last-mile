using LastMile.Contracts.Auth;
using LastMile.Contracts.Profile;
using LastMile.Messaging.Inbox;
using LastMile.Profile.Enums;
using LastMile.Profile.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Profile.UnitTests.Services;

// =====================================================================================================================
// TESTING AN EVENT HANDLER
// ---------------------------------------------------------------------------------------------------------------------
// AuthService publishes "a user registered", and this class creates the profile. Two questions dominate any handler:
//
//   1. IDEMPOTENCE: Kafka guarantees "at least once", so the same event CAN arrive twice. The second time must change
//      nothing. So we handle every event twice and check that nothing more happened.
//   2. WHAT IT IGNORES: a topic carries events for everybody. Wrongly reacting is as bad as not reacting.
//
// Note that the handler doesn't call SaveChanges: the consumer's base class does, together with the inbox row. The Handle()
// helper below plays that role. Forgetting it would make every test fail with "Sequence contains no elements".
// =====================================================================================================================

public class UserEventHandlerTests : ProfileTestBase
{
    private async Task Handle<T>(T payload) where T : notnull
    {
        var sut = new UserEventHandler(Db, Publisher, NullLogger<UserEventHandler>.Instance);
        await sut.HandleAsync(TestEvents.Consumed(payload), default);
        await SaveAndForget();
    }

    private static UserRegistered Registered(Guid userId, UserRole role, string? address = "12 Rue Didouche") =>
        new(userId, "jane@example.com", role, new RegistrationProfile("Jane", "Doe", "+213 555", "Acme", address, "LIC-1"));

    // ---- UserRegistered -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task Registered_Client_CreatesProfileAndPublishesClientCreated()
    {
        var userId = Guid.NewGuid();

        await Handle(Registered(userId, UserRole.CLIENT));

        var row = await Db.Clients.SingleAsync();
        Assert.Equal((userId, "ACTIVE", "12 Rue Didouche"), (row.UserId, row.Status, row.Address));
        Assert.Equal(new ClientCreated(row.Id, userId, "Jane", "Doe", "Acme", "+213 555", "12 Rue Didouche"),
            Assert.Single(Outbox.Payloads));
        Assert.Empty(Db.Admins);
    }

    [Fact]
    public async Task Registered_Admin_CreatesAdminProfileAndPublishesNothing()
    {
        await Handle(Registered(Guid.NewGuid(), UserRole.ADMIN));

        Assert.Single(Db.Admins);
        Assert.Empty(Db.Clients);
        Assert.Empty(Outbox.Events); // spec §8: no service consumes admin profiles
    }

    [Fact]
    public async Task Registered_Driver_IsIgnored()
    {
        await Handle(Registered(Guid.NewGuid(), UserRole.DRIVER)); // FleetService owns drivers

        Assert.Empty(Db.Clients);
        Assert.Empty(Db.Admins);
    }

    [Theory]
    [InlineData(UserRole.CLIENT)]
    [InlineData(UserRole.ADMIN)]
    public async Task Registered_Twice_CreatesOneProfile(UserRole role)
    {
        var evt = Registered(Guid.NewGuid(), role);
        await Handle(evt);
        Outbox.Clear();

        await Handle(evt);

        Assert.Equal(1, await Db.Clients.CountAsync() + await Db.Admins.CountAsync());
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task Registered_InvalidProfile_ThrowsPermanentFailure()
    {
        // A client without an address can never succeed, however often we retry. PermanentEventException tells the
        // consumer to send the message to the dead-letter topic right away instead of blocking the queue with retries.
        var ex = await Assert.ThrowsAsync<PermanentEventException>(
            () => Handle(Registered(Guid.NewGuid(), UserRole.CLIENT, address: null)));

        Assert.Contains("Address", ex.Message); // someone will read this in the dead-letter topic: it must help them
    }

    // ---- Account status -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Deactivated_ThenReactivated_FollowsTheAccount()
    {
        var client = await GivenClient();

        await Handle(new UserDeactivated(client.UserId, UserRole.CLIENT));
        Assert.Equal("INACTIVE", (await Db.Clients.SingleAsync()).Status);

        Db.ChangeTracker.Clear();
        await Handle(new UserReactivated(client.UserId, UserRole.CLIENT));
        Assert.Equal("ACTIVE", (await Db.Clients.SingleAsync()).Status);

        Assert.Equal(
            [new ClientDeactivated(client.Id, client.UserId), new ClientReactivated(client.Id, client.UserId)],
            Outbox.Payloads);
    }

    [Fact]
    public async Task Deleted_KeepsTheRowAsDeleted()
    {
        var client = await GivenClient();

        await Handle(new UserDeleted(client.UserId, UserRole.CLIENT));

        // "Soft delete": shipments still refer to this client, so the row must survive.
        Assert.Equal("DELETED", (await Db.Clients.SingleAsync()).Status);
        Assert.Equal(new ClientDeleted(client.Id, client.UserId), Assert.Single(Outbox.Payloads));
    }

    [Fact]
    public async Task Deleted_Twice_PublishesOnce()
    {
        var client = await GivenClient();

        await Handle(new UserDeleted(client.UserId, UserRole.CLIENT));
        await Handle(new UserDeleted(client.UserId, UserRole.CLIENT));

        Assert.Single(Outbox.Events);
    }

    [Fact]
    public async Task Deactivated_OnlyTouchesThatUser()
    {
        var other = await GivenClient();
        var client = await GivenClient();

        await Handle(new UserDeactivated(client.UserId, UserRole.CLIENT));

        Assert.Equal("ACTIVE", (await Db.Clients.SingleAsync(c => c.Id == other.Id)).Status);
    }

    [Fact]
    public async Task AnyStatusEvent_UserWithoutProfile_IsANoOp()
    {
        await Handle(new UserDeactivated(Guid.NewGuid(), UserRole.CLIENT)); // e.g. an account older than this service

        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task EmailChanged_IsIgnored()
    {
        var client = await GivenClient();

        await Handle(new UserEmailChanged(client.UserId, "new@example.com"));

        Assert.Empty(Outbox.Events);
    }

    // ---- Role changes: the tricky part ---------------------------------------------------------------------------------

    [Fact]
    public async Task RoleChanged_ClientToAdmin_SwapsWhichProfileIsActive()
    {
        var userId = Guid.NewGuid();
        await GivenClient(userId);
        await GivenAdmin(userId, ProfileStatus.INACTIVE); // was an admin before

        await Handle(new UserRoleChanged(userId, PreviousRole: UserRole.CLIENT, Role: UserRole.ADMIN));

        Assert.Equal("INACTIVE", (await Db.Clients.SingleAsync()).Status);
        Assert.Equal("ACTIVE", (await Db.Admins.SingleAsync()).Status);
    }

    [Fact]
    public async Task RoleChanged_ToClient_WithoutProfile_CreatesNothing()
    {
        // We don't know their address, so no profile can be created. The user fills it in with PUT /me (spec FR-3).
        await Handle(new UserRoleChanged(Guid.NewGuid(), UserRole.DRIVER, UserRole.CLIENT));

        Assert.Empty(Db.Clients);
    }

    [Fact]
    public async Task Reactivated_OnlyTheProfileOfTheCurrentRoleComesBack()
    {
        // This user is now an ADMIN. Reactivating the account must not bring the old client profile back to life.
        var userId = Guid.NewGuid();
        await GivenClient(userId, ProfileStatus.INACTIVE);
        await GivenAdmin(userId, ProfileStatus.INACTIVE);

        await Handle(new UserReactivated(userId, UserRole.ADMIN));

        Assert.Equal("ACTIVE", (await Db.Admins.SingleAsync()).Status);
        Assert.Equal("INACTIVE", (await Db.Clients.SingleAsync()).Status);
    }
}
