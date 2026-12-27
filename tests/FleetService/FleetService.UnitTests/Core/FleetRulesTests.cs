using LastMile.Fleet.Core;

namespace LastMile.Fleet.UnitTests.Core;

/// <summary>Pure field rules. See ProfileRulesTests for the idea of boundary testing.</summary>
public class FleetRulesTests
{
    [Theory]
    [InlineData("DZ-123", "DZ-123")]
    [InlineData("  dz-123 ", "DZ-123")]
    [InlineData("dz   12 3", "DZ 12 3")]
    public void NormalizeLicense_IgnoresCaseAndExtraSpaces(string typed, string stored) =>
        // Why it matters: the unique index compares text exactly. Without this, one person could register the same
        // license twice by typing it in lower case.
        Assert.Equal(stored, FleetRules.NormalizeLicense(typed));

    [Fact]
    public void NormalizePlate_Missing_ThrowsNamingTheField() =>
        Assert.Contains("License plate", Assert.Throws<DomainValidationException>(() => FleetRules.NormalizePlate(" ")).Message);

    // decimal isn't allowed in an attribute, so the rows use double and the test converts.
    [Theory]
    [InlineData(0.01)]
    [InlineData(650)]
    [InlineData(100_000)] // exactly the maximum
    public void Capacity_InRange_IsAccepted(double kg) => Assert.Equal((decimal)kg, FleetRules.Capacity((decimal)kg));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(100_000.01)]
    public void Capacity_OutOfRange_Throws(double kg) =>
        Assert.Throws<DomainValidationException>(() => FleetRules.Capacity((decimal)kg));

    [Fact]
    public void Capacity_Missing_Throws() => Assert.Throws<DomainValidationException>(() => FleetRules.Capacity(null));

    [Fact]
    public void Capacity_IsRoundedToTwoDecimals() => Assert.Equal(650.13m, FleetRules.Capacity(650.129m)); // the column is DECIMAL(10,2)
}
