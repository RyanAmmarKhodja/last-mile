using LastMile.Profile.Core;
using LastMile.Profile.Services;

namespace LastMile.Profile.UnitTests.Services;

/// <summary>Security helpers: small, used everywhere, and a mistake here opens every endpoint at once.</summary>
public class ClaimsPrincipalExtensionsTests
{
    [Theory]
    [InlineData("profiles:read", true)]
    [InlineData("fleet:read profiles:read", true)]
    [InlineData("profiles:readonly", false)] // would be true with a careless scope.Contains("profiles:read")
    [InlineData("PROFILES:READ", false)]     // scopes are case-sensitive
    [InlineData("", false)]
    public void CanReadAllClients_DependsOnTheExactScope(string scopes, bool expected) =>
        Assert.Equal(expected, TestUsers.Service(scopes).CanReadAllClients());

    [Fact]
    public void CanReadAllClients_ClientUser_IsFalse() =>
        Assert.False(TestUsers.Client(Guid.NewGuid()).CanReadAllClients());

    [Fact]
    public void GetUserId_ServiceToken_ThrowsForbidden() =>
        Assert.Throws<ForbiddenException>(() => TestUsers.Service("profiles:read").GetUserId());
}
