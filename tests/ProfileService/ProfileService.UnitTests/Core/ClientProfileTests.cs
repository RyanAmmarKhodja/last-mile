using LastMile.Profile.Core;
using LastMile.Profile.Enums;

namespace LastMile.Profile.UnitTests.Core;

// =====================================================================================================================
// TESTING A DOMAIN MODEL (a state machine)
// ---------------------------------------------------------------------------------------------------------------------
// ClientProfile moves between ACTIVE, INACTIVE and DELETED. A state machine is best tested as a TABLE: every starting
// state × every operation. [Theory] makes that readable, and the table makes a missing case obvious.
//
// Each operation returns a bool: "did something change?". That bool looks like a detail, but the caller uses it to decide
// whether to save and to PUBLISH AN EVENT. Returning true for nothing would spam every other service.
// =====================================================================================================================

public class ClientProfileTests
{
    private static readonly ClientDetails Details = new("Jane", "Doe", "Acme", "+213 555 12 34", "12 Rue Didouche, Alger");

    /// <summary>A profile already in the given state, with old timestamps so that a change of UpdatedAt is visible.</summary>
    private static ClientProfile InState(ProfileStatus status)
    {
        var yesterday = DateTimeOffset.UtcNow.AddDays(-1);
        return ClientProfile.Rehydrate(Guid.NewGuid(), Guid.NewGuid(), "Jane", "Doe", "Acme", "+213 555 12 34",
            "12 Rue Didouche, Alger", status, yesterday, yesterday);
    }

    [Fact]
    public void Create_ValidDetails_IsActiveAndKeepsTheUserId()
    {
        var userId = Guid.NewGuid();

        var profile = ClientProfile.Create(userId, Details);

        Assert.Equal(userId, profile.UserId);
        Assert.Equal(ProfileStatus.ACTIVE, profile.Status);
        Assert.NotEqual(Guid.Empty, profile.Id);
        Assert.Equal(profile.CreatedAt, profile.UpdatedAt); // never updated yet
    }

    [Fact]
    public void Create_EmptyUserId_Throws() =>
        Assert.Throws<DomainValidationException>(() => ClientProfile.Create(Guid.Empty, Details));

    // [MemberData] is for test data that isn't a constant. `with` copies a record and changes one property, so each row shows
    // exactly one thing that is wrong.
    public static TheoryData<string, ClientDetails> MissingFields => new()
    {
        { "First name", Details with { FirstName = null } },
        { "Last name", Details with { LastName = " " } },
        { "Phone number", Details with { PhoneNumber = null } },
        { "Address", Details with { Address = "" } }
    };

    [Theory]
    [MemberData(nameof(MissingFields))]
    public void Create_RequiredFieldMissing_Throws(string field, ClientDetails details)
    {
        var ex = Assert.Throws<DomainValidationException>(() => ClientProfile.Create(Guid.NewGuid(), details));
        Assert.Contains(field, ex.Message);
    }

    [Fact]
    public void Create_NoCompany_IsAllowed() =>
        Assert.Null(ClientProfile.Create(Guid.NewGuid(), Details with { CompanyName = null }).CompanyName);

    // ---- Update -----------------------------------------------------------------------------------------------------

    [Fact]
    public void Update_NewValues_ChangesThemAndReturnsTrue()
    {
        var profile = InState(ProfileStatus.ACTIVE);
        var before = profile.UpdatedAt;

        var changed = profile.Update(Details with { Address = "1 New Street" });

        Assert.True(changed);
        Assert.Equal("1 New Street", profile.Address);
        Assert.True(profile.UpdatedAt > before);
    }

    [Fact]
    public void Update_SameValues_ReturnsFalseAndLeavesUpdatedAt()
    {
        var profile = InState(ProfileStatus.ACTIVE);
        var before = profile.UpdatedAt;

        // Extra spaces: equal once cleaned, so still "nothing changed".
        Assert.False(profile.Update(Details with { FirstName = " Jane " }));
        Assert.Equal(before, profile.UpdatedAt);
    }

    [Fact]
    public void Update_Inactive_IsAllowed() =>
        Assert.True(InState(ProfileStatus.INACTIVE).Update(Details with { LastName = "Smith" }));

    [Fact]
    public void Update_Deleted_ThrowsConflict() =>
        Assert.Throws<ConflictException>(() => InState(ProfileStatus.DELETED).Update(Details));

    // ---- Status: the full table ---------------------------------------------------------------------------------------

    [Theory]
    //          starting state           operation      changed?  final state
    [InlineData(ProfileStatus.ACTIVE,   "deactivate",  true,     ProfileStatus.INACTIVE)]
    [InlineData(ProfileStatus.INACTIVE, "deactivate",  false,    ProfileStatus.INACTIVE)]
    [InlineData(ProfileStatus.DELETED,  "deactivate",  false,    ProfileStatus.DELETED)]
    [InlineData(ProfileStatus.ACTIVE,   "reactivate",  false,    ProfileStatus.ACTIVE)]
    [InlineData(ProfileStatus.INACTIVE, "reactivate",  true,     ProfileStatus.ACTIVE)]
    [InlineData(ProfileStatus.DELETED,  "reactivate",  false,    ProfileStatus.DELETED)] // deletion is final
    [InlineData(ProfileStatus.ACTIVE,   "delete",      true,     ProfileStatus.DELETED)]
    [InlineData(ProfileStatus.INACTIVE, "delete",      true,     ProfileStatus.DELETED)]
    [InlineData(ProfileStatus.DELETED,  "delete",      false,    ProfileStatus.DELETED)]
    public void StatusTransitions(ProfileStatus from, string operation, bool expectedChanged, ProfileStatus expected)
    {
        var profile = InState(from);
        var before = profile.UpdatedAt;

        var changed = operation switch
        {
            "deactivate" => profile.Deactivate(),
            "reactivate" => profile.Reactivate(),
            _ => profile.MarkDeleted()
        };

        Assert.Equal(expectedChanged, changed);
        Assert.Equal(expected, profile.Status);
        Assert.Equal(expectedChanged, profile.UpdatedAt > before); // the timestamp moves only when something changed
    }
}
