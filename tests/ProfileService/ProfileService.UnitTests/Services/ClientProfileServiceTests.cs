using LastMile.Contracts.Profile;
using LastMile.Profile.Core;
using LastMile.Profile.DTOs;
using LastMile.Profile.Enums;
using LastMile.Profile.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Profile.UnitTests.Services;

// =====================================================================================================================
// ClientProfileService: who may see what, and which event goes out
// ---------------------------------------------------------------------------------------------------------------------
// Profiles are personal data, so the access rules are the most important thing here. For access rules, the tests that
// matter are the REFUSALS. If someone deletes the owner check, every "happy" test still passes: the owner can still read
// their own profile. Only a test where a stranger tries, and must fail, notices.
// =====================================================================================================================

public class ClientProfileServiceTests : ProfileTestBase
{
    private readonly ClientProfileService _sut;

    public ClientProfileServiceTests() =>
        _sut = new ClientProfileService(Db, Publisher, NullLogger<ClientProfileService>.Instance);

    private static UpdateClientProfileDto Dto(string address = "1 New Street") => new()
    {
        FirstName = "Jane", LastName = "Doe", CompanyName = "Acme", PhoneNumber = "+213 555", Address = address
    };

    // ---- GetMineAsync -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetMine_ReturnsTheCallersProfile_NotSomeoneElses()
    {
        var userId = Guid.NewGuid();
        await GivenClient(); // a second profile: without it, a query with no WHERE would pass this test
        var mine = await GivenClient(userId);

        var result = await _sut.GetMineAsync(TestUsers.Client(userId), default);

        Assert.Equal(mine.Id, result.Id);
    }

    [Fact]
    public async Task GetMine_NoProfileYet_ThrowsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.GetMineAsync(TestUsers.Client(Guid.NewGuid()), default));

    [Fact]
    public async Task GetMine_Deleted_ThrowsNotFound()
    {
        var userId = Guid.NewGuid();
        await GivenClient(userId, ProfileStatus.DELETED);

        await Assert.ThrowsAsync<NotFoundException>(() => _sut.GetMineAsync(TestUsers.Client(userId), default));
    }

    // ---- GetAsync / GetByUserAsync: access rules -----------------------------------------------------------------------

    [Fact]
    public async Task Get_Owner_CanRead()
    {
        var userId = Guid.NewGuid();
        var profile = await GivenClient(userId);

        Assert.Equal(profile.Id, (await _sut.GetAsync(profile.Id, TestUsers.Client(userId), default)).Id);
        Assert.Equal(profile.Id, (await _sut.GetByUserAsync(userId, TestUsers.Client(userId), default)).Id);
    }

    [Fact]
    public async Task Get_AnotherClient_ThrowsForbidden()
    {
        var profile = await GivenClient();
        var stranger = TestUsers.Client(Guid.NewGuid());

        // Both doors lead to the same data, so both need the lock.
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.GetAsync(profile.Id, stranger, default));
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.GetByUserAsync(profile.UserId, stranger, default));
    }

    [Fact]
    public async Task Get_Admin_CanReadAnyone()
    {
        var profile = await GivenClient();
        Assert.Equal(profile.Id, (await _sut.GetAsync(profile.Id, TestUsers.Admin(), default)).Id);
    }

    [Fact]
    public async Task Get_ServiceWithScope_CanReadAnyone()
    {
        var profile = await GivenClient();
        var shipmentService = TestUsers.Service("fleet:read", "profiles:read"); // the scope is one among several

        Assert.Equal(profile.Id, (await _sut.GetAsync(profile.Id, shipmentService, default)).Id);
    }

    [Fact]
    public async Task Get_ServiceWithoutTheScope_ThrowsForbidden()
    {
        var profile = await GivenClient();
        await Assert.ThrowsAsync<ForbiddenException>(
            () => _sut.GetAsync(profile.Id, TestUsers.Service("fleet:read"), default));
    }

    [Fact]
    public async Task Get_Deleted_IsVisibleToAdminButNotToTheOwner()
    {
        // Spec §7: DELETED profiles stay readable for shipment history, but never to the owner.
        var userId = Guid.NewGuid();
        var profile = await GivenClient(userId, ProfileStatus.DELETED);

        Assert.Equal(ProfileStatus.DELETED, (await _sut.GetAsync(profile.Id, TestUsers.Admin(), default)).Status);
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.GetAsync(profile.Id, TestUsers.Client(userId), default));
    }

    // ---- UpsertMineAsync: "update or insert" ---------------------------------------------------------------------------

    [Fact]
    public async Task UpsertMine_NoProfile_CreatesItAndPublishesClientCreated()
    {
        var userId = Guid.NewGuid();

        var (profile, created) = await _sut.UpsertMineAsync(TestUsers.Client(userId), Dto(), default);

        Assert.True(created); // the controller turns this into 201 instead of 200
        Db.ChangeTracker.Clear();
        Assert.Equal(userId, (await Db.Clients.SingleAsync()).UserId);

        // Records compare by value, so this one line checks every field of the event.
        var (key, payload) = Assert.Single(Outbox.Events);
        Assert.Equal(new ClientCreated(profile.Id, userId, "Jane", "Doe", "Acme", "+213 555", "1 New Street"), payload);
        Assert.Equal(profile.Id.ToString(), key); // the Kafka key keeps the events of one client in order
    }

    [Fact]
    public async Task UpsertMine_ExistingProfile_UpdatesItAndPublishesClientUpdated()
    {
        var userId = Guid.NewGuid();
        var existing = await GivenClient(userId);

        var (profile, created) = await _sut.UpsertMineAsync(TestUsers.Client(userId), Dto("1 New Street"), default);

        Assert.False(created);
        Assert.Equal(existing.Id, profile.Id); // same profile, not a second one
        Db.ChangeTracker.Clear();
        Assert.Equal("1 New Street", (await Db.Clients.SingleAsync()).Address);
        Assert.Equal("1 New Street", Assert.IsType<ClientUpdated>(Assert.Single(Outbox.Payloads)).Address);
    }

    [Fact]
    public async Task UpsertMine_NothingChanged_PublishesNothing()
    {
        var userId = Guid.NewGuid();
        await GivenClient(userId);

        await _sut.UpsertMineAsync(TestUsers.Client(userId), Dto("12 Rue Didouche"), default); // what GivenClient stored

        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task UpsertMine_DeletedProfile_ThrowsConflictAndPublishesNothing()
    {
        var userId = Guid.NewGuid();
        await GivenClient(userId, ProfileStatus.DELETED);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.UpsertMineAsync(TestUsers.Client(userId), Dto(), default));
        Assert.Empty(Outbox.Events);
    }

    [Fact]
    public async Task UpsertMine_ServiceToken_ThrowsForbidden() =>
        // A service isn't a person: there is no "me".
        await Assert.ThrowsAsync<ForbiddenException>(
            () => _sut.UpsertMineAsync(TestUsers.Service("profiles:read"), Dto(), default));

    // ---- UpdateAsync (admin) --------------------------------------------------------------------------------------------

    [Fact]
    public async Task Update_UnknownId_ThrowsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.UpdateAsync(Guid.NewGuid(), Dto(), TestUsers.Admin(), default));

    // ---- ListAsync: paging ------------------------------------------------------------------------------------------------
    // The `search` filter uses PostgreSQL's ILIKE, which the in-memory provider can't run. Searching is covered by the
    // integration tests. When a double can't do something, test it with the real thing instead of bending the code.

    [Fact]
    public async Task List_ByDefault_ShowsActiveOnly_SortedByName()
    {
        await GivenClient(lastName: "Zidane");
        await GivenClient(lastName: "Amrani", firstName: "Yasmine");
        await GivenClient(lastName: "Amrani", firstName: "Bilal");
        await GivenClient(lastName: "Hidden", status: ProfileStatus.INACTIVE);

        var page = await _sut.ListAsync(1, 20, null, null, default);

        Assert.Equal(["Bilal Amrani", "Yasmine Amrani", "Jane Zidane"], page.Items.Select(c => $"{c.FirstName} {c.LastName}"));
        Assert.Equal(3, page.TotalCount);
    }

    [Fact]
    public async Task List_SecondPage_ContinuesWhereTheFirstEnded()
    {
        foreach (var name in new[] { "A", "B", "C" }) await GivenClient(lastName: name);

        var page = await _sut.ListAsync(page: 2, pageSize: 2, null, null, default);

        Assert.Equal("C", Assert.Single(page.Items).LastName);
        Assert.Equal(3, page.TotalCount); // the total of ALL pages: the portal needs it to draw "page 2 of 2"
    }

    [Theory]
    [InlineData(0, 0, 1, 1)]
    [InlineData(-5, 1000, 1, 100)] // at most 100 per page (spec §7), whatever the client asks
    public async Task List_OutOfRangePaging_IsCorrected(int page, int pageSize, int expectedPage, int expectedSize)
    {
        var result = await _sut.ListAsync(page, pageSize, null, null, default);

        Assert.Equal((expectedPage, expectedSize), (result.Page, result.PageSize));
    }
}
