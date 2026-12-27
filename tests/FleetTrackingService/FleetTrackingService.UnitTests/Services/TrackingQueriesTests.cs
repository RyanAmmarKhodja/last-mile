using LastMile.Tracking.Core;
using LastMile.Tracking.Models;
using LastMile.Tracking.Services;
using LastMile.Tracking.UnitTests.TestDoubles;

namespace LastMile.Tracking.UnitTests.Services;

public class TrackingQueriesTests : TrackingTestBase
{
    private readonly TrackingQueries _sut;

    public TrackingQueriesTests() => _sut = new TrackingQueries(Db, Contexts, Clock);

    private async Task GivenHistory(Guid driverId, params DateTimeOffset[] recordedAt)
    {
        Db.History.AddRange(recordedAt.Select(t => new LocationHistoryEntity
        {
            DriverId = driverId, RecordedAt = t, ReceivedAt = t, Latitude = 36, Longitude = 3
        }));
        await SaveAndForget();
    }

    [Fact]
    public async Task History_ByDefault_IsTheLast24Hours_OldestFirst()
    {
        var driver = Guid.NewGuid();
        await GivenHistory(driver, Now.AddHours(-1), Now.AddHours(-25), Now.AddHours(-23));
        await GivenHistory(Guid.NewGuid(), Now.AddHours(-2)); // someone else's track

        var points = await _sut.HistoryAsync(driver, null, null, null, default);

        Assert.Equal([Now.AddHours(-23), Now.AddHours(-1)], points.Select(p => p.RecordedAt));
    }

    [Fact]
    public async Task History_StartIsIncluded_EndIsNot()
    {
        // "Half-open" ranges: asking for Monday and then Tuesday returns the midnight point once, not twice.
        var driver = Guid.NewGuid();
        await GivenHistory(driver, Now.AddHours(-2), Now.AddHours(-1));

        var points = await _sut.HistoryAsync(driver, from: Now.AddHours(-2), to: Now.AddHours(-1), null, default);

        Assert.Equal(Now.AddHours(-2), Assert.Single(points).RecordedAt);
    }

    [Fact]
    public async Task History_SevenDaysIsTheMaximum()
    {
        Assert.Empty(await _sut.HistoryAsync(Guid.NewGuid(), Now.AddDays(-7), Now, null, default));

        await Assert.ThrowsAsync<DomainValidationException>(
            () => _sut.HistoryAsync(Guid.NewGuid(), Now.AddDays(-7).AddSeconds(-1), Now, null, default));
    }

    [Fact]
    public async Task History_FromAfterTo_Throws() =>
        await Assert.ThrowsAsync<DomainValidationException>(
            () => _sut.HistoryAsync(Guid.NewGuid(), Now, Now.AddHours(-1), null, default));

    [Fact]
    public async Task History_Limit_KeepsAtLeastOnePoint()
    {
        var driver = Guid.NewGuid();
        await GivenHistory(driver, Now.AddHours(-2), Now.AddHours(-1));

        Assert.Single(await _sut.HistoryAsync(driver, null, null, limit: 1, default));
        Assert.Single(await _sut.HistoryAsync(driver, null, null, limit: -5, default)); // corrected to 1
    }

    [Fact]
    public async Task Route_UnknownShipment_ThrowsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.RouteAsync(Guid.NewGuid(), default));

    [Fact]
    public async Task ResolveTracking_IgnoresCaseAndSpaces()
    {
        var shipment = await GivenShipment();

        var found = await _sut.ResolveTrackingAsync($" {shipment.TrackingNumber.ToLowerInvariant()} ", default);

        Assert.Equal(shipment.ShipmentId, found?.ShipmentId); // people paste tracking numbers from emails
    }

    [Fact]
    public async Task EnsureCanReadDriver_OnlyThemselvesAdminsAndServices()
    {
        var driver = await GivenDriver();
        var colleague = await GivenDriver();

        await _sut.EnsureCanReadDriverAsync(TestUsers.Driver(driver.UserId), driver.DriverId, default);
        await _sut.EnsureCanReadDriverAsync(TestUsers.Admin(), driver.DriverId, default);
        await _sut.EnsureCanReadDriverAsync(TestUsers.Service("tracking:read"), driver.DriverId, default);

        await Assert.ThrowsAsync<ForbiddenException>(
            () => _sut.EnsureCanReadDriverAsync(TestUsers.Driver(colleague.UserId), driver.DriverId, default));
        await Assert.ThrowsAsync<ForbiddenException>(
            () => _sut.EnsureCanReadDriverAsync(TestUsers.Client(Guid.NewGuid()), driver.DriverId, default));
        // "tracking:ingest" may WRITE positions. It must not give the right to read them.
        await Assert.ThrowsAsync<ForbiddenException>(
            () => _sut.EnsureCanReadDriverAsync(TestUsers.Service("tracking:ingest"), driver.DriverId, default));
    }
}
