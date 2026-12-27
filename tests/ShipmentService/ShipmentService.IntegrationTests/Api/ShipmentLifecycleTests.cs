using System.Net;
using System.Net.Http.Json;
using LastMile.Shipments.DTOs;
using LastMile.Shipments.Enums;
using LastMile.Shipments.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace LastMile.Shipments.IntegrationTests.Api;

// =====================================================================================================================
// A shipment's whole life over HTTP, and the race that only a real database can settle
// ---------------------------------------------------------------------------------------------------------------------
// This is the closest thing to "a user story as a test": several actors (client, admin, driver, anonymous recipient)
// make several requests, and each request sees the state the previous ones committed. That proves the pieces fit:
// routes, roles, the state machine, persistence between requests, the outbox and public tracking.
// =====================================================================================================================

public class ShipmentLifecycleTests(ShipmentApiFactory factory) : IntegrationTestBase(factory)
{
    [Fact]
    public async Task HappyPath_CreateDispatchPickupDeliver_TrackableAndFourEventsInOrder()
    {
        // ---- Client creates
        var (created, senderUserId) = await GivenCreatedShipment(weightKg: 10m);

        // ---- Admin dispatches to a driver that the (stubbed) FleetService knows
        var driverId = Guid.NewGuid();
        var driverUserId = Guid.NewGuid();
        DownstreamStubs.Driver(Factory.Downstream, driverId, driverUserId, capacityKg: 500m);
        var dispatch = await AsAdmin().PostAsJsonAsync($"/api/v1/shipments/{created.Id}/dispatch", new { driverId }, Json);
        Assert.Equal(HttpStatusCode.OK, dispatch.StatusCode);

        // ---- The driver picks it up and delivers it, with THEIR token (sub = driverUserId)
        var driver = AsDriver(driverUserId);
        Assert.Equal(HttpStatusCode.OK, (await driver.PostAsync($"/api/v1/shipments/{created.Id}/pickup", null)).StatusCode);
        var delivered = await driver.PostAsJsonAsync($"/api/v1/shipments/{created.Id}/deliver", new { notes = "Signed by J." }, Json);
        Assert.Equal(HttpStatusCode.OK, delivered.StatusCode);

        // ---- The sender sees the full audit trail
        var final = await AsClient(senderUserId).GetFromJsonAsync<ShipmentDto>($"/api/v1/shipments/{created.Id}", Json);
        Assert.Equal(ShipmentStatus.DELIVERED, final!.Status);
        Assert.Equal(driverId, final.AssignedDriverId);
        Assert.Equal(
            [ShipmentStatus.CREATED, ShipmentStatus.DISPATCHED, ShipmentStatus.IN_TRANSIT, ShipmentStatus.DELIVERED],
            final.History.Select(h => h.Status));

        // ---- Anyone with the tracking number sees the timeline, but NOT private data
        var tracking = await Anonymous().GetAsync($"/api/v1/shipments/track/{created.TrackingNumber.ToLowerInvariant()}");
        Assert.Equal(HttpStatusCode.OK, tracking.StatusCode);
        var trackingJson = await tracking.Content.ReadAsStringAsync();
        Assert.DoesNotContain("Signed by J.", trackingJson);  // notes are private (decision S3)
        Assert.DoesNotContain("Sender St", trackingJson);     // so are addresses

        // ---- One event per transition, in commit order, all keyed by the shipment id
        var events = await OutboxRows();
        Assert.Equal(["ShipmentCreated", "ShipmentDispatched", "ShipmentInTransit", "ShipmentDelivered"],
            events.Select(e => e.EventType));
        Assert.All(events, e => Assert.Equal(created.Id.ToString(), e.MessageKey));
    }

    [Fact]
    public async Task Pickup_ByAnotherDriver_Returns403AndStateUnchanged()
    {
        var (created, _) = await GivenCreatedShipment();
        var driverId = Guid.NewGuid();
        DownstreamStubs.Driver(Factory.Downstream, driverId, userId: Guid.NewGuid());
        await AsAdmin().PostAsJsonAsync($"/api/v1/shipments/{created.Id}/dispatch", new { driverId }, Json);

        var response = await AsDriver(Guid.NewGuid()).PostAsync($"/api/v1/shipments/{created.Id}/pickup", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var status = await WithDb(db => db.Shipments.Where(s => s.Id == created.Id).Select(s => s.CurrentStatus).SingleAsync());
        Assert.Equal("DISPATCHED", status);
    }

    [Fact]
    public async Task Get_ByUnrelatedClient_Returns403()
    {
        var (created, _) = await GivenCreatedShipment();

        var response = await AsClient(Guid.NewGuid()).GetAsync($"/api/v1/shipments/{created.Id}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Cancel_BySenderBeforeDispatch_Returns200AndEnqueuesCancelledEvent()
    {
        var (created, senderUserId) = await GivenCreatedShipment();

        var response = await AsClient(senderUserId).PostAsJsonAsync($"/api/v1/shipments/{created.Id}/cancel",
            new { notes = "Wrong address" }, Json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ShipmentCancelled", (await OutboxRows()).Last().EventType);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // THE RACE: two admins dispatch two different shipments to the SAME driver at the same moment.
    //
    // DispatchService first checks "is this driver busy?" in C#. But if both requests run that check before either
    // has saved, BOTH see "not busy" (a classic check-then-act race). The real protection is the database:
    // the unique partial index ux_shipments_driver_active (one DISPATCHED/IN_TRANSIT shipment per driver) makes the
    // second INSERT/UPDATE fail, and ApiExceptionHandler turns that unique violation into 409.
    //
    // The EF InMemory provider ignores that index, so the unit tests can't check this at all. Here, whichever path
    // each request takes (C# check or DB index), the outcome must be: exactly one 200 and one 409.
    // -----------------------------------------------------------------------------------------------------------------
    [Fact]
    public async Task Dispatch_TwoShipmentsToSameDriverConcurrently_ExactlyOneSucceeds()
    {
        var (first, _) = await GivenCreatedShipment();
        var (second, _) = await GivenCreatedShipment();
        var driverId = Guid.NewGuid();
        DownstreamStubs.Driver(Factory.Downstream, driverId, Guid.NewGuid());

        // Task.WhenAll fires both requests without waiting for the first to finish.
        var responses = await Task.WhenAll(
            AsAdmin().PostAsJsonAsync($"/api/v1/shipments/{first.Id}/dispatch", new { driverId }, Json),
            AsAdmin().PostAsJsonAsync($"/api/v1/shipments/{second.Id}/dispatch", new { driverId }, Json));

        Assert.Equal(
            [HttpStatusCode.OK, HttpStatusCode.Conflict],
            responses.Select(r => r.StatusCode).Order()); // sorted: we don't care WHICH one won
        var dispatched = await WithDb(db => db.Shipments.CountAsync(s => s.AssignedDriverId == driverId));
        Assert.Equal(1, dispatched);
    }
}
