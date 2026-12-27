using LastMile.Profile.IntegrationTests.Infrastructure;
using LastMile.Profile.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace LastMile.Profile.IntegrationTests.Database;

/// <summary>
/// Rules that only PostgreSQL enforces, checked against the schema created by the MIGRATIONS. The same idea is
/// explained in ShipmentService.IntegrationTests/Database/DatabaseSchemaTests.cs.
/// </summary>
public class DatabaseSchemaTests(ProfileApiFactory factory) : ProfileIntegrationTest(factory)
{
    [Fact]
    public async Task Migrations_MatchTheModel() =>
        Assert.False(await Factory.WithDb(db => Task.FromResult(db.Database.HasPendingModelChanges())),
            "The EF model changed but no migration was added: run `dotnet ef migrations add ...`.");

    [Fact]
    public async Task OneUser_CannotHaveTwoClientProfiles()
    {
        var first = NewClient();
        var second = NewClient();
        second.UserId = first.UserId;
        await Insert(first);

        await AssertRejected(second, "idx_clients_user_id");
    }

    [Fact]
    public async Task UnknownStatus_IsRejected()
    {
        // The C# enum protects the API. The check constraint also protects against a manual UPDATE or a buggy script.
        var client = NewClient();
        client.Status = "BANNED";

        await AssertRejected(client, "ck_clients_status");
    }

    private async Task AssertRejected(ClientEntity client, string constraint)
    {
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => Insert(client));
        Assert.Equal(constraint, Assert.IsType<PostgresException>(ex.InnerException).ConstraintName);
    }

    private Task<int> Insert(ClientEntity client) => Factory.WithDb(db =>
    {
        db.Clients.Add(client);
        return db.SaveChangesAsync();
    });

    private static ClientEntity NewClient() => new()
    {
        Id = Guid.NewGuid(), UserId = Guid.NewGuid(), FirstName = "Jane", LastName = "Doe", PhoneNumber = "+213 555",
        Address = "12 Rue Didouche", Status = "ACTIVE", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };
}
