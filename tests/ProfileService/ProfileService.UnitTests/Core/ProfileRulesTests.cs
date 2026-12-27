using LastMile.Profile.Core;

namespace LastMile.Profile.UnitTests.Core;

// =====================================================================================================================
// PURE FUNCTIONS: the easiest and most valuable unit tests
// ---------------------------------------------------------------------------------------------------------------------
// ProfileRules has no dependency at all: text in, text out (or an exception). No database, no doubles, no setup.
//
// The technique to learn here is BOUNDARY TESTING. Bugs live at the edges: `<` written instead of `<=`. Testing a
// 5-character and a 5000-character name proves little, since both pass with either operator. Testing exactly the limit and
// the limit + 1 pins the rule down.
// =====================================================================================================================

public class ProfileRulesTests
{
    [Fact]
    public void Required_SurroundingSpaces_AreTrimmed() =>
        Assert.Equal("Jane", ProfileRules.Required("  Jane ", "First name", 100));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")] // only spaces = nothing
    public void Required_Missing_ThrowsNamingTheField(string? value)
    {
        var ex = Assert.Throws<DomainValidationException>(() => ProfileRules.Required(value, "First name", 100));

        // The message goes to the user: it must say WHICH field is wrong.
        Assert.Contains("First name", ex.Message);
    }

    [Fact]
    public void Required_ExactlyMaxLength_IsAccepted() =>
        Assert.Equal(10, ProfileRules.Required(new string('x', 10), "Field", maxLength: 10).Length);

    [Fact]
    public void Required_OneOverMaxLength_Throws() =>
        Assert.Throws<DomainValidationException>(() => ProfileRules.Required(new string('x', 11), "Field", maxLength: 10));

    [Fact]
    public void Required_TooLongOnlyBecauseOfSpaces_IsAccepted() =>
        // The order matters: trim first, measure after.
        Assert.Equal("1234567890", ProfileRules.Required("  1234567890  ", "Field", maxLength: 10));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Optional_Missing_BecomesNull(string? value) =>
        // One single way to say "no value" in the database: null, never an empty string.
        Assert.Null(ProfileRules.Optional(value, "Company name", 255));

    [Fact]
    public void Optional_TooLong_StillThrows() =>
        // Optional means "may be absent", not "anything goes".
        Assert.Throws<DomainValidationException>(() => ProfileRules.Optional(new string('x', 11), "Company name", 10));
}
