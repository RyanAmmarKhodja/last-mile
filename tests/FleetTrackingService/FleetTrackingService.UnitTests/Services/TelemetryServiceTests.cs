using LastMile.Tracking.Core;
using LastMile.Tracking.DTOs;
using LastMile.Tracking.Services;
using LastMile.Tracking.UnitTests.TestDoubles;

namespace LastMile.Tracking.UnitTests.Services;

// =====================================================================================================================
// TelemetryService: whose ping is it, and may it be stored?
// ---------------------------------------------------------------------------------------------------------------------
// Decision T1: the client sends only coordinates. WHO is driving comes from the token, and the vehicle and shipment come
// from our own data. So the key tests are about a driver who pretends to be somebody else.
// =====================================================================================================================

public class TelemetryServiceTests : TrackingTestBase
{
    private readonly TelemetryService _sut;

    public TelemetryServiceTests() =>
        _sut = new TelemetryService(Contexts, Live, Microsoft.Extensions.Options.Options.Create(Options), Clock);

    private static PingDto Ping(Guid? driverId = null, double lat = 36.75, int ageMinutes = 0) =>
        new(lat, 3.05, Now.AddMinutes(-ageMinutes), DriverId: driverId);

    private static readonly System.Security.Claims.ClaimsPrincipal Gateway = TestUsers.Service("tracking:ingest");

    // ---- One ping ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Ingest_DriverOnShift_IsStoredUnderTheDriverOfTheToken()
    {
        var driver = await GivenDriver();

        Assert.True(await _sut.IngestAsync(Ping(), TestUsers.Driver(driver.UserId), default));

        Assert.Equal(driver.DriverId.ToString(), Assert.Single(Redis.Writes)[0].ToString());
    }

    [Fact]
    public async Task Ingest_DuringADelivery_IsTaggedWithTheShipmentByTheServer()
    {
        var driver = await GivenDriver(available: false);
        var shipment = await GivenShipment(driver.DriverId);

        await _sut.IngestAsync(Ping(), TestUsers.Driver(driver.UserId), default);

        var sent = Assert.Single(Redis.Writes).Select(v => v.ToString());
        Assert.Contains(shipment.ShipmentId.ToString(), sent);
        Assert.Contains(shipment.TrackingNumber, sent);
    }

    [Fact]
    public async Task Ingest_OlderThanTheStoredPing_ReturnsFalse()
    {
        var driver = await GivenDriver();
        Redis.WriteReturns(0);

        Assert.False(await _sut.IngestAsync(Ping(), TestUsers.Driver(driver.UserId), default));
    }

    [Fact]
    public async Task Ingest_DriverNamingSomeoneElse_ThrowsForbidden()
    {
        var driver = await GivenDriver();
        var victim = await GivenDriver();

        await Assert.ThrowsAsync<ForbiddenException>(
            () => _sut.IngestAsync(Ping(victim.DriverId), TestUsers.Driver(driver.UserId), default));
        Assert.Empty(Redis.Writes);
    }

    [Fact]
    public async Task Ingest_OffShift_ThrowsConflictAndStoresNothing()
    {
        // Also a privacy rule: nobody tracks drivers in their free time.
        var driver = await GivenDriver(available: false);

        await Assert.ThrowsAsync<ConflictException>(() => _sut.IngestAsync(Ping(), TestUsers.Driver(driver.UserId), default));
        Assert.Empty(Redis.Writes);
    }

    [Fact]
    public async Task Ingest_UnknownDriver_ThrowsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => _sut.IngestAsync(Ping(), TestUsers.Driver(Guid.NewGuid()), default));

    [Fact]
    public async Task Ingest_Admin_ThrowsForbidden() =>
        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.IngestAsync(Ping(), TestUsers.Admin(), default));

    [Fact]
    public async Task Ingest_SamePingALittleLater_BecomesStale()
    {
        // The fake clock at work: 11 minutes pass in a microsecond.
        var driver = await GivenDriver();
        var ping = Ping();
        Clock.Advance(TimeSpan.FromMinutes(11));

        await Assert.ThrowsAsync<DomainValidationException>(() => _sut.IngestAsync(ping, TestUsers.Driver(driver.UserId), default));
    }

    [Fact]
    public async Task Ingest_Gateway_MustNameTheDriver()
    {
        var driver = await GivenDriver();

        Assert.True(await _sut.IngestAsync(Ping(driver.DriverId), Gateway, default));
        await Assert.ThrowsAsync<DomainValidationException>(() => _sut.IngestAsync(Ping(driverId: null), Gateway, default));
    }

    // ---- Batches --------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Batch_OneBadPing_DoesNotFailTheOthers()
    {
        var driver = await GivenDriver();
        var batch = new PingBatchDto([Ping(driver.DriverId), Ping(driver.DriverId, lat: 999), Ping(driverId: null), Ping(Guid.NewGuid())]);

        var result = await _sut.IngestBatchAsync(batch, Gateway, default);

        Assert.Equal(1, result.Accepted);
        Assert.Equal([1, 2, 3], result.Rejected.Select(r => r.Index)); // the index tells the sender which ping to fix
        Assert.Contains("latitude", result.Rejected[0].Reason);
    }

    [Fact]
    public async Task Batch_OlderPings_AreCountedAsIgnored()
    {
        var driver = await GivenDriver();
        Redis.WriteReturns(0);

        var result = await _sut.IngestBatchAsync(new([Ping(driver.DriverId)]), Gateway, default);

        Assert.Equal((0, 1), (result.Accepted, result.Ignored));
        Assert.Empty(result.Rejected); // ignored isn't an error
    }

    [Fact]
    public async Task Batch_DriverWithOneForeignPing_RefusesTheWholeBatch()
    {
        var driver = await GivenDriver();
        var batch = new PingBatchDto([Ping(), Ping(Guid.NewGuid())]);

        await Assert.ThrowsAsync<ForbiddenException>(() => _sut.IngestBatchAsync(batch, TestUsers.Driver(driver.UserId), default));
        Assert.Empty(Redis.Writes); // a mistake is tolerated, an attempt to cheat is not
    }

    [Fact]
    public async Task Batch_EmptyOrTooBig_Throws()
    {
        Options.MaxBatchSize = 2; // small limit, small test: no need to build 501 pings

        await Assert.ThrowsAsync<DomainValidationException>(() => _sut.IngestBatchAsync(new([]), Gateway, default));
        await Assert.ThrowsAsync<DomainValidationException>(() => _sut.IngestBatchAsync(new(null), Gateway, default));
        await Assert.ThrowsAsync<DomainValidationException>(
            () => _sut.IngestBatchAsync(new([Ping(), Ping(), Ping()]), Gateway, default));
    }
}
