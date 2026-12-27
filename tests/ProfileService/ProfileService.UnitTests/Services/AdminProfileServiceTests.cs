using LastMile.Profile.Core;
using LastMile.Profile.DTOs;
using LastMile.Profile.Enums;
using LastMile.Profile.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace LastMile.Profile.UnitTests.Services;

/// <summary>
/// Admin profiles have no access rules in the service: the controller's [Authorize(Roles = "ADMIN")] protects them, so that is
/// tested in ProfileService.IntegrationTests. They publish no events either, and the constructor proves it: there
/// is no publisher to pass in.
/// </summary>
public class AdminProfileServiceTests : ProfileTestBase
{
    private readonly AdminProfileService _sut;

    public AdminProfileServiceTests() => _sut = new AdminProfileService(Db, NullLogger<AdminProfileService>.Instance);

    private static readonly UpdateAdminProfileDto Dto = new() { FirstName = "Sam", LastName = "Renamed" };

    [Fact]
    public async Task UpsertMine_NoProfile_CreatesIt()
    {
        var userId = Guid.NewGuid();

        var (_, created) = await _sut.UpsertMineAsync(TestUsers.Admin(userId), Dto, default);

        Assert.True(created);
        Db.ChangeTracker.Clear();
        Assert.Equal(userId, (await Db.Admins.SingleAsync()).UserId);
    }

    [Fact]
    public async Task UpsertMine_ExistingProfile_UpdatesIt()
    {
        var userId = Guid.NewGuid();
        var existing = await GivenAdmin(userId);

        var (profile, created) = await _sut.UpsertMineAsync(TestUsers.Admin(userId), Dto, default);

        Assert.False(created);
        Assert.Equal(existing.Id, profile.Id);
        Db.ChangeTracker.Clear();
        Assert.Equal("Renamed", (await Db.Admins.SingleAsync()).LastName);
    }

    [Fact]
    public async Task GetMine_Deleted_ThrowsNotFound()
    {
        var userId = Guid.NewGuid();
        await GivenAdmin(userId, ProfileStatus.DELETED);

        await Assert.ThrowsAsync<NotFoundException>(() => _sut.GetMineAsync(TestUsers.Admin(userId), default));
    }

    [Fact]
    public async Task Update_Deleted_ThrowsConflict()
    {
        var deleted = await GivenAdmin(status: ProfileStatus.DELETED);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.UpdateAsync(deleted.Id, Dto, TestUsers.Admin(), default));
    }

    [Fact]
    public async Task List_FilterByStatus_ReturnsOnlyThatStatus()
    {
        await GivenAdmin();
        var inactive = await GivenAdmin(status: ProfileStatus.INACTIVE);

        var page = await _sut.ListAsync(1, 20, null, ProfileStatus.INACTIVE, default);

        Assert.Equal(inactive.Id, Assert.Single(page.Items).Id);
    }
}
