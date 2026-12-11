using LastMile.Shipments.Core;
using LastMile.Shipments.Enums;
using LastMile.Shipments.Services;
using LastMile.Shipments.UnitTests.TestDoubles;

namespace LastMile.Shipments.UnitTests.Services;

// =====================================================================================================================
// ShipmentService reads: GetAsync, ListAsync, TrackAsync
// ---------------------------------------------------------------------------------------------------------------------
// Reads don't call other services, so the "Arrange" step is mostly: put shipments in the in-memory DB
// (GivenShipmentInDb) and pick WHO is asking (TestUsers). Most of what we check here is AUTHORIZATION:
// "who may see what" is exactly the kind of rule that breaks silently and leaks data, so it deserves tests.
// =====================================================================================================================

public class ShipmentServiceReadTests : ShipmentServiceTestBase
{
    // ---- GetAsync ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task GetAsync_Sender_ReturnsShipmentWithHistory()
    {
        var senderUserId = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(senderUserId: senderUserId);

        var result = await Sut.GetAsync(seeded.Id, TestUsers.Client(senderUserId), CancellationToken.None);

        Assert.Equal(seeded.TrackingNumber, result.TrackingNumber);
        Assert.Equal(ShipmentStatus.CREATED, Assert.Single(result.History).Status);
    }

    [Fact]
    public async Task GetAsync_AssignedDriver_IsAllowed()
    {
        var driverUserId = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(driverUserId: driverUserId);

        var result = await Sut.GetAsync(seeded.Id, TestUsers.Driver(driverUserId), CancellationToken.None);

        Assert.Equal(seeded.Id, result.Id);
    }

    [Fact]
    public async Task GetAsync_Admin_CanReadAnyShipment()
    {
        var seeded = await GivenShipmentInDb();

        var result = await Sut.GetAsync(seeded.Id, TestUsers.Admin(), CancellationToken.None);

        Assert.Equal(seeded.Id, result.Id);
    }

    [Fact]
    public async Task GetAsync_UnrelatedClient_ThrowsForbidden()
    {
        var seeded = await GivenShipmentInDb();

        await Assert.ThrowsAsync<ForbiddenException>(
            () => Sut.GetAsync(seeded.Id, TestUsers.Client(Guid.NewGuid()), CancellationToken.None));
    }

    [Fact]
    public async Task GetAsync_UnknownId_ThrowsNotFound()
    {
        await Assert.ThrowsAsync<NotFoundException>(
            () => Sut.GetAsync(Guid.NewGuid(), TestUsers.Admin(), CancellationToken.None));
    }

    // ---- ListAsync ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ListAsync_Client_SeesOnlyShipmentsTheySendOrReceive()
    {
        var me = Guid.NewGuid();
        var sent = await GivenShipmentInDb(senderUserId: me);
        var received = await GivenShipmentInDb(recipientUserId: me);
        await GivenShipmentInDb(); // someone else's: must NOT be listed

        var page = await Sut.ListAsync(1, 20, null, null, null, null, TestUsers.Client(me), CancellationToken.None);

        Assert.Equal(2, page.TotalCount);
        // Compare as sets: we care WHICH shipments come back here, not their order.
        Assert.Equivalent(new[] { sent.Id, received.Id }, page.Items.Select(i => i.Id));
    }

    [Theory]
    [InlineData("sender")]
    [InlineData("SENDER")] // the filter is case-insensitive
    public async Task ListAsync_ClientAsSender_ExcludesShipmentsTheyReceive(string asParty)
    {
        var me = Guid.NewGuid();
        var sent = await GivenShipmentInDb(senderUserId: me);
        await GivenShipmentInDb(recipientUserId: me);

        var page = await Sut.ListAsync(1, 20, null, asParty, null, null, TestUsers.Client(me), CancellationToken.None);

        Assert.Equal(sent.Id, Assert.Single(page.Items).Id);
    }

    [Fact]
    public async Task ListAsync_InvalidAsParty_ThrowsValidation()
    {
        await Assert.ThrowsAsync<DomainValidationException>(() =>
            Sut.ListAsync(1, 20, null, "courier", null, null, TestUsers.Client(Guid.NewGuid()), CancellationToken.None));
    }

    [Fact]
    public async Task ListAsync_Driver_SeesOnlyShipmentsAssignedToThem()
    {
        var driver = Guid.NewGuid();
        var mine = await GivenShipmentInDb(driverUserId: driver);
        await GivenShipmentInDb(driverUserId: Guid.NewGuid());
        await GivenShipmentInDb();

        var page = await Sut.ListAsync(1, 20, null, null, null, null, TestUsers.Driver(driver), CancellationToken.None);

        Assert.Equal(mine.Id, Assert.Single(page.Items).Id);
    }

    [Fact]
    public async Task ListAsync_StatusFilter_ReturnsOnlyMatchingStatus()
    {
        await GivenShipmentInDb();                                 // CREATED
        var dispatched = await GivenShipmentInDb(driverUserId: Guid.NewGuid()); // DISPATCHED

        var page = await Sut.ListAsync(1, 20, ShipmentStatus.DISPATCHED, null, null, null, TestUsers.Admin(), CancellationToken.None);

        Assert.Equal(dispatched.Id, Assert.Single(page.Items).Id);
    }

    [Theory]
    // page, pageSize asked → page, pageSize actually used. Edge cases (0, negatives, too large) are where bugs hide.
    [InlineData(0, 20, 1, 20)]
    [InlineData(-5, 0, 1, 1)]
    [InlineData(1, 5000, 1, ShipmentService.MaxPageSize)]
    public async Task ListAsync_OutOfRangePaging_IsClamped(int page, int pageSize, int expectedPage, int expectedPageSize)
    {
        var result = await Sut.ListAsync(page, pageSize, null, null, null, null, TestUsers.Admin(), CancellationToken.None);

        Assert.Equal(expectedPage, result.Page);
        Assert.Equal(expectedPageSize, result.PageSize);
    }

    [Fact]
    public async Task ListAsync_SecondPage_SkipsFirstPageItems()
    {
        for (var i = 0; i < 3; i++) await GivenShipmentInDb();

        var page2 = await Sut.ListAsync(2, 2, null, null, null, null, TestUsers.Admin(), CancellationToken.None);

        Assert.Equal(3, page2.TotalCount); // the total counts everything...
        Assert.Single(page2.Items);         // ...but page 2 of size 2 holds only the 3rd item
    }

    // ---- TrackAsync (public tracking, no user needed) ----------------------------------------------------------------

    [Fact]
    public async Task TrackAsync_LowercaseNumberWithSpaces_IsNormalisedAndFound()
    {
        var seeded = await GivenShipmentInDb(driverUserId: Guid.NewGuid());

        var result = await Sut.TrackAsync($"  {seeded.TrackingNumber.ToLowerInvariant()} ", CancellationToken.None);

        Assert.Equal(ShipmentStatus.DISPATCHED, result.Status);
        // Assert.Collection checks each element in order, one lambda per expected element.
        Assert.Collection(result.Timeline,
            e => Assert.Equal(ShipmentStatus.CREATED, e.Status),
            e => Assert.Equal(ShipmentStatus.DISPATCHED, e.Status));
    }

    [Fact]
    public async Task TrackAsync_UnknownNumber_ThrowsNotFound()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => Sut.TrackAsync("LM-000000000000", CancellationToken.None));
    }
}
