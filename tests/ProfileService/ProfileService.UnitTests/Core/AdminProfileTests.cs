using LastMile.Profile.Core;
using LastMile.Profile.Enums;

namespace LastMile.Profile.UnitTests.Core;

/// <summary>
/// AdminProfile is a separate class with the same rules written again, so it needs its own tests: nothing guarantees that the
/// two copies stay identical. These cover what matters most plus the one difference (the phone number is optional).
/// </summary>
public class AdminProfileTests
{
    private static readonly AdminDetails Details = new("Sam", "Admin", null);

    [Fact]
    public void Create_WithoutPhone_IsAllowed()
    {
        var profile = AdminProfile.Create(Guid.NewGuid(), Details);

        Assert.Null(profile.PhoneNumber); // for a client this would be rejected
        Assert.Equal(ProfileStatus.ACTIVE, profile.Status);
    }

    [Fact]
    public void Create_WithoutLastName_Throws() =>
        Assert.Throws<DomainValidationException>(() => AdminProfile.Create(Guid.NewGuid(), Details with { LastName = null }));

    [Fact]
    public void Update_SameValues_ReturnsFalse() =>
        Assert.False(AdminProfile.Create(Guid.NewGuid(), Details).Update(Details));

    [Fact]
    public void Deleted_IsFinal()
    {
        var profile = AdminProfile.Create(Guid.NewGuid(), Details);
        Assert.True(profile.MarkDeleted());

        Assert.False(profile.Reactivate());
        Assert.Equal(ProfileStatus.DELETED, profile.Status);
        Assert.Throws<ConflictException>(() => profile.Update(Details));
    }
}
