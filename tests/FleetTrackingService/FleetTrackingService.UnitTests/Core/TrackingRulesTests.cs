using LastMile.Tracking.Core;

namespace LastMile.Tracking.UnitTests.Core;

/// <summary>
/// The limits of a GPS ping (spec §4.2). These methods receive `now` as a parameter, so no clock is needed at all:
/// the simplest way of making time testable.
/// </summary>
public class TrackingRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 10, 0, 0, TimeSpan.Zero);

    /// <summary>A valid ping by default; each test changes only the value it is about.</summary>
    private static Ping Validate(double? lat = 36.75, double? lon = 3.05, double ageSeconds = 0, double? speed = null,
        double? heading = null, double? accuracy = null) =>
        TrackingRules.Validate(lat, lon, Now.AddSeconds(-ageSeconds), speed, heading, accuracy, Now,
            maxFutureSkew: TimeSpan.FromSeconds(30), maxAge: TimeSpan.FromMinutes(10));

    [Theory]
    [InlineData(85.05, 180)]
    [InlineData(-85.05, -180)]
    [InlineData(0, 0)]
    public void Coordinates_InRange_AreAccepted(double lat, double lon)
    {
        var ping = Validate(lat, lon);
        Assert.Equal((lat, lon), (ping.Latitude, ping.Longitude)); // also catches swapped latitude and longitude
    }

    [Theory]
    [InlineData(null, 3.0, "latitude")]
    [InlineData(85.06, 3.0, "latitude")]
    [InlineData(-85.06, 3.0, "latitude")]
    [InlineData(double.NaN, 3.0, "latitude")] // NaN < x and NaN > x are both false: it slips through naive range checks
    [InlineData(36.0, null, "longitude")]
    [InlineData(36.0, 180.01, "longitude")]
    [InlineData(36.0, double.NaN, "longitude")]
    public void Coordinates_OutOfRange_Throw(double? lat, double? lon, string field) =>
        Assert.StartsWith(field, Assert.Throws<DomainValidationException>(() => Validate(lat, lon)).Message);

    [Theory]
    [InlineData(600, true)]   // exactly 10 minutes old: the last accepted second
    [InlineData(601, false)]
    [InlineData(-30, true)]   // 30 s in the future: phone clocks are never exact
    [InlineData(-31, false)]
    public void Timestamp_MustBeRecent(double ageSeconds, bool accepted)
    {
        var error = Record.Exception(() => Validate(ageSeconds: ageSeconds));

        if (accepted) Assert.Null(error);
        else Assert.IsType<DomainValidationException>(error);
    }

    [Fact]
    public void Timestamp_Missing_Throws() =>
        Assert.Throws<DomainValidationException>(() => TrackingRules.Validate(36, 3, null, null, null, null, Now,
            TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(10)));

    [Fact]
    public void Timestamp_IsConvertedToUtc()
    {
        var inAlgiers = new DateTimeOffset(2026, 11, 11, 11, 0, 0, TimeSpan.FromHours(1)); // the same instant as Now

        var ping = TrackingRules.Validate(36, 3, inAlgiers, null, null, null, Now, TimeSpan.Zero, TimeSpan.Zero);

        // DateTimeOffset equality compares instants, so it would be equal even without conversion. Check the offset itself:
        // PostgreSQL (Npgsql) refuses a timestamptz whose offset isn't zero.
        Assert.Equal(TimeSpan.Zero, ping.RecordedAt.Offset);
    }

    [Theory]
    [InlineData(0, 0, 0, true)]
    [InlineData(300, 359.9, 50, true)]
    [InlineData(300.1, 0, 0, false)]
    [InlineData(-1, 0, 0, false)]
    [InlineData(0, 360, 0, false)] // 360° is 0°
    [InlineData(0, 0, -1, false)]
    public void SpeedHeadingAccuracy_Ranges(double speed, double heading, double accuracy, bool accepted) =>
        Assert.Equal(accepted, Record.Exception(() => Validate(speed: speed, heading: heading, accuracy: accuracy)) is null);

    // ---- The "on shift" rule (decision T4), as a truth table ----------------------------------------------------------------------------

    [Theory]
    //          status      available  carrying a shipment   on shift?
    [InlineData("ACTIVE",   true,      false,                true)]
    [InlineData("ACTIVE",   false,     true,                 true)]  // during a delivery, D3 sets available = false
    [InlineData("ACTIVE",   false,     false,                false)]
    [InlineData("INACTIVE", true,      true,                 false)]
    [InlineData("DELETED",  true,      true,                 false)]
    public void RequireOnShift(string status, bool available, bool carrying, bool onShift)
    {
        var ctx = new DriverContext(Guid.NewGuid(), Guid.NewGuid(), status, available, null,
            carrying ? Guid.NewGuid() : null, null, null);

        if (onShift) Assert.Same(ctx, TrackingRules.RequireOnShift(ctx));
        else Assert.Throws<ConflictException>(() => TrackingRules.RequireOnShift(ctx));
    }

    [Fact]
    public void RequireOnShift_UnknownDriver_ThrowsNotFound() =>
        Assert.Throws<NotFoundException>(() => TrackingRules.RequireOnShift(null));

    [Fact]
    public void EffectiveVehicle_TheOneOfTheShipmentWins()
    {
        var (fleet, shipment) = (Guid.NewGuid(), Guid.NewGuid());
        var ctx = new DriverContext(Guid.NewGuid(), Guid.NewGuid(), "ACTIVE", false, fleet, Guid.NewGuid(), shipment, "LM-1");

        Assert.Equal(shipment, ctx.EffectiveVehicleId);
        Assert.Equal(fleet, (ctx with { ShipmentVehicleId = null }).EffectiveVehicleId);
    }
}
