using LastMile.Contracts.Shipment;
using LastMile.Shipments.Core;
using LastMile.Shipments.Enums;
using LastMile.Shipments.UnitTests.TestDoubles;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace LastMile.Shipments.UnitTests.Services;

// =====================================================================================================================
// ShipmentService transitions: PickupAsync, DeliverAsync, FailAsync, CancelAsync
// ---------------------------------------------------------------------------------------------------------------------
// The state machine itself (CREATED → DISPATCHED → IN_TRANSIT → DELIVERED | FAILED, CANCELLED) belongs to the
// Shipment aggregate in Core/. Tests for those rules alone would go in the test project's Core/ folder.
//
// Here we test what the SERVICE adds on top:
//   * WHO may trigger a transition (assigned driver / sender / admin),
//   * that a successful transition is PERSISTED (status column + one new history row),
//   * that the matching event is ENQUEUED,
//   * and that a rejected transition changes NOTHING.
// =====================================================================================================================

public class ShipmentServiceTransitionTests : ShipmentServiceTestBase
{
    // ---- Pickup / Deliver / Fail (assigned driver or admin) ----------------------------------------------------------

    [Fact]
    public async Task PickupAsync_AssignedDriver_MovesToInTransitAndEnqueuesEvent()
    {
        var driver = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(driverUserId: driver);

        var result = await Sut.PickupAsync(seeded.Id, TestUsers.Driver(driver), CancellationToken.None);

        Assert.Equal(ShipmentStatus.IN_TRANSIT, result.Status);
        await AssertStoredStatus(seeded.Id, "IN_TRANSIT", expectedHistoryRows: 3); // CREATED, DISPATCHED, IN_TRANSIT
        Outbox.Received(1).Enqueue(seeded.Id.ToString(), Arg.Is<ShipmentInTransit>(e => e.ShipmentId == seeded.Id));
    }

    [Fact]
    public async Task PickupAsync_DifferentDriver_ThrowsForbiddenAndChangesNothing()
    {
        var seeded = await GivenShipmentInDb(driverUserId: Guid.NewGuid());

        await Assert.ThrowsAsync<ForbiddenException>(
            () => Sut.PickupAsync(seeded.Id, TestUsers.Driver(Guid.NewGuid()), CancellationToken.None));

        await AssertStoredStatus(seeded.Id, "DISPATCHED", expectedHistoryRows: 2);
        Assert.Empty(Outbox.ReceivedCalls());
    }

    [Fact]
    public async Task PickupAsync_NotYetDispatched_ThrowsForbiddenEvenForAnyDriver()
    {
        // Nobody is assigned yet, so no driver can be "the assigned driver".
        var seeded = await GivenShipmentInDb();

        await Assert.ThrowsAsync<ForbiddenException>(
            () => Sut.PickupAsync(seeded.Id, TestUsers.Driver(Guid.NewGuid()), CancellationToken.None));
    }

    [Fact]
    public async Task DeliverAsync_BeforePickup_ThrowsConflict()
    {
        // Allowed user, wrong state: the service lets the aggregate's ConflictException through.
        var driver = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(driverUserId: driver); // DISPATCHED, not IN_TRANSIT

        await Assert.ThrowsAsync<ConflictException>(
            () => Sut.DeliverAsync(seeded.Id, null, TestUsers.Driver(driver), CancellationToken.None));

        await AssertStoredStatus(seeded.Id, "DISPATCHED", expectedHistoryRows: 2);
    }

    [Fact]
    public async Task DeliverAsync_InTransit_StoresProofOfDeliveryNote()
    {
        var driver = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(driverUserId: driver, pickedUp: true);

        var result = await Sut.DeliverAsync(seeded.Id, "Left with concierge", TestUsers.Driver(driver), CancellationToken.None);

        Assert.Equal(ShipmentStatus.DELIVERED, result.Status);
        Assert.Equal("Left with concierge", result.History[^1].Notes); // [^1] = last element
        Outbox.Received(1).Enqueue(seeded.Id.ToString(), Arg.Is<ShipmentDelivered>(e => e.Notes == "Left with concierge"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task FailAsync_BlankReason_ThrowsValidation(string reason)
    {
        var driver = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(driverUserId: driver, pickedUp: true);

        await Assert.ThrowsAsync<DomainValidationException>(
            () => Sut.FailAsync(seeded.Id, reason, TestUsers.Driver(driver), CancellationToken.None));

        await AssertStoredStatus(seeded.Id, "IN_TRANSIT", expectedHistoryRows: 3);
    }

    [Fact]
    public async Task FailAsync_AdminWithReason_MarksFailed()
    {
        var seeded = await GivenShipmentInDb(driverUserId: Guid.NewGuid(), pickedUp: true);

        var result = await Sut.FailAsync(seeded.Id, "Recipient absent", TestUsers.Admin(), CancellationToken.None);

        Assert.Equal(ShipmentStatus.FAILED, result.Status);
        Outbox.Received(1).Enqueue(seeded.Id.ToString(), Arg.Is<ShipmentFailed>(e => e.Reason == "Recipient absent"));
    }

    // ---- Cancel (sender before dispatch, or admin) -------------------------------------------------------------------

    [Fact]
    public async Task CancelAsync_SenderWhileCreated_Cancels()
    {
        var sender = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(senderUserId: sender);

        var result = await Sut.CancelAsync(seeded.Id, "Changed my mind", TestUsers.Client(sender), CancellationToken.None);

        Assert.Equal(ShipmentStatus.CANCELLED, result.Status);
        await AssertStoredStatus(seeded.Id, "CANCELLED", expectedHistoryRows: 2);
        Outbox.Received(1).Enqueue(seeded.Id.ToString(), Arg.Is<ShipmentCancelled>(e => e.Reason == "Changed my mind"));
    }

    [Fact]
    public async Task CancelAsync_SenderAfterDispatch_ThrowsConflict()
    {
        var sender = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(senderUserId: sender, driverUserId: Guid.NewGuid());

        await Assert.ThrowsAsync<ConflictException>(
            () => Sut.CancelAsync(seeded.Id, null, TestUsers.Client(sender), CancellationToken.None));
    }

    [Fact]
    public async Task CancelAsync_AdminAfterDispatch_Cancels()
    {
        var seeded = await GivenShipmentInDb(driverUserId: Guid.NewGuid());

        var result = await Sut.CancelAsync(seeded.Id, null, TestUsers.Admin(), CancellationToken.None);

        Assert.Equal(ShipmentStatus.CANCELLED, result.Status);
    }

    [Fact]
    public async Task CancelAsync_Recipient_ThrowsForbidden()
    {
        // Only the SENDER may cancel; the recipient is a party to the shipment but not allowed to.
        var recipient = Guid.NewGuid();
        var seeded = await GivenShipmentInDb(recipientUserId: recipient);

        await Assert.ThrowsAsync<ForbiddenException>(
            () => Sut.CancelAsync(seeded.Id, null, TestUsers.Client(recipient), CancellationToken.None));

        await AssertStoredStatus(seeded.Id, "CREATED", expectedHistoryRows: 1);
    }

    // Re-reads from the DB with a cleared change tracker, so we see what was really SAVED, not what EF has in memory.
    private async Task AssertStoredStatus(Guid id, string expectedStatus, int expectedHistoryRows)
    {
        Db.ChangeTracker.Clear();
        var stored = await Db.Shipments.Include(s => s.StatusHistory).SingleAsync(s => s.Id == id);
        Assert.Equal(expectedStatus, stored.CurrentStatus);
        Assert.Equal(expectedHistoryRows, stored.StatusHistory.Count);
    }
}
