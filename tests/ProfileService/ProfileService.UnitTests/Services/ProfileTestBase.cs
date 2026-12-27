using LastMile.Profile.Core;
using LastMile.Profile.Data;
using LastMile.Profile.Enums;
using LastMile.Profile.Services;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Profile.UnitTests.Services;

/// <summary>
/// What every service test needs: an empty in-memory database and a spy outbox. Same approach as ShipmentServiceTestBase in
/// the ShipmentService tests, which explains test doubles in detail. xUnit creates a new instance of the class for
/// each test, so nothing is shared between tests.
/// </summary>
public abstract class ProfileTestBase : IDisposable
{
    protected readonly ProfileDbContext Db = new(new DbContextOptionsBuilder<ProfileDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    protected readonly RecordingOutbox Outbox = new();

    /// <summary>The real publisher on top of the spy, so the tests also check how events are built.</summary>
    protected ClientEventPublisher Publisher => new(Outbox);

    public void Dispose() => Db.Dispose();

    protected async Task<ClientProfile> GivenClient(Guid? userId = null, ProfileStatus status = ProfileStatus.ACTIVE,
        string lastName = "Doe", string firstName = "Jane")
    {
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        var profile = ClientProfile.Rehydrate(Guid.NewGuid(), userId ?? Guid.NewGuid(), firstName, lastName, "Acme",
            "+213 555", "12 Rue Didouche", status, now, now);
        Db.Clients.Add(profile.ToEntity());
        await SaveAndForget();
        return profile;
    }

    protected async Task<AdminProfile> GivenAdmin(Guid? userId = null, ProfileStatus status = ProfileStatus.ACTIVE)
    {
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        var profile = AdminProfile.Rehydrate(Guid.NewGuid(), userId ?? Guid.NewGuid(), "Sam", "Admin", null, status, now, now);
        Db.Admins.Add(profile.ToEntity());
        await SaveAndForget();
        return profile;
    }

    /// <summary>
    /// Saves, then empties EF's change tracker. Without Clear(), later queries would return the same C# objects from memory,
    /// and a test could pass even though SaveChanges was never called.
    /// </summary>
    protected async Task SaveAndForget()
    {
        await Db.SaveChangesAsync();
        Db.ChangeTracker.Clear();
    }
}
