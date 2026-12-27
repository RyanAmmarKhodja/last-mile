using System.Text.Json;
using System.Text.Json.Nodes;
using LastMile.Contracts;
using LastMile.Contracts.Shipment;
using LastMile.Messaging.Inbox;
using LastMile.Messaging.Serialization;
using LastMile.Shipments.ContractTests.Infrastructure;
using LastMile.Shipments.Core;
using LastMile.Shipments.Services;

namespace LastMile.Shipments.ContractTests.Events;

// =====================================================================================================================
// CONSUMER-DRIVEN CONTRACT: what FleetService needs from shipment.lifecycle.v1
// ---------------------------------------------------------------------------------------------------------------------
// The schema tests protect EVERY field equally. But consumers rarely read everything. FleetService's
// ShipmentEventHandler (FleetService/Services/ShipmentEventHandler.cs) only reads:
//
//     ShipmentDispatched.driverId   → make the driver unavailable
//     ShipmentDelivered.driverId    → available again
//     ShipmentFailed.driverId       → available again
//     ShipmentCancelled.driverId    → available again, only if not null (cancelled after dispatch)
//
// A CONSUMER-DRIVEN contract writes down exactly that: "these are the fields I depend on". It's the core idea
// behind Pact. Benefits:
//   * The provider knows precisely what it may NOT touch (driverId) and what it's free to change (everything else
//     FleetService ignores), as long as other consumers don't need it either.
//   * When a test here fails, the message names the CONSUMER that would break, so you know whom to talk to.
//
// With Pact, FleetService's team would write these expectations in THEIR repo, publish them to a "Pact Broker", and
// ShipmentService's CI would download and verify them. In a monorepo with shared C# contracts we can do the same
// thing more simply: the expectations live here, and we run FleetService's real deserialization code
// (ConsumedEvent.Is<T> / Data<T>, from LastMile.Messaging) against the messages ShipmentService really produces.
// Ownership rule: FleetService's team owns the list below. Changes to it should be reviewed by them.
// =====================================================================================================================

public class FleetServiceConsumerContractTests
{
    /// <summary>FleetService's expectations: event type → the data fields it reads, and whether null is acceptable.</summary>
    public static TheoryData<string, string, bool> FleetExpectations() => new()
    {
        // event type,           field,      may be null?
        { "ShipmentDispatched", "driverId", false },
        { "ShipmentDelivered",  "driverId", false },
        { "ShipmentFailed",     "driverId", false },
        { "ShipmentCancelled",  "driverId", true  }, // FleetService handles null: cancelled before dispatch
    };

    // We check the CURRENT schema (generated from the code about to ship), not the approved file. The approved file
    // only changes when someone approves a change, so checking it would stay green while the code drifts.
    // (Found the hard way: renaming driverId on the wire was caught by EventSchemaContractTests, but this test, then
    //  reading the approved file, stayed green and never named FleetService as the consumer that would break.)
    [Theory]
    [MemberData(nameof(FleetExpectations))]
    public void CurrentContract_ProvidesWhatFleetServiceReads(string eventType, string field, bool mayBeNull)
    {
        var entry = EventCatalog.All.Single(e => e.Topic == Topics.ShipmentLifecycleV1 && e.Type == eventType);
        var schema = JsonNode.Parse(EventSchemas.For(entry.PayloadType))!;
        var data = schema["properties"]!["data"]!;

        var property = data["properties"]?[field];
        Assert.True(property is not null, $"FleetService reads {eventType}.{field}, but the contract no longer has it.");

        Assert.Contains(field, data["required"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Equal("uuid", property["format"]?.GetValue<string>());

        var types = property["type"] is JsonArray a ? a.Select(t => t!.GetValue<string>()).ToList() : [property["type"]!.GetValue<string>()];
        if (!mayBeNull)
            Assert.False(types.Contains("null"),
                $"FleetService assumes {eventType}.{field} is never null, but the contract allows null.");
    }

    // A trap to know about: this round trip uses the SAME C# record on both sides, so a wire-level rename (e.g. a
    // [JsonPropertyName("courierId")] on DriverId) round-trips fine here. In production, the FleetService already
    // deployed was compiled with the OLD record and would break. That's why the schema-based checks above exist:
    // a round trip inside one build can't represent the old consumer; the approved schema can.
    [Fact]
    public void FleetServiceCodePath_ReadsDriverIdFromRealMessages()
    {
        // Arrange: ShipmentService really publishes a dispatch and a delivery.
        var outbox = new CapturingOutbox();
        var publisher = new ShipmentEventPublisher(outbox);
        var shipment = Shipment.Create(new ShipmentParties(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
            "A", "B", 1m, "client", null);
        var driverId = Guid.NewGuid();
        publisher.Transitioned(shipment, shipment.Dispatch(driverId, Guid.NewGuid(), Guid.NewGuid(), "admin"));
        publisher.Transitioned(shipment, shipment.Pickup("driver"));
        publisher.Transitioned(shipment, shipment.Deliver("driver", null));

        // Act + Assert: read them with the exact calls ShipmentEventHandler makes.
        var dispatched = AsConsumed(outbox.Messages[0]);
        Assert.True(dispatched.Is<ShipmentDispatched>());
        Assert.Equal(driverId, dispatched.Data<ShipmentDispatched>().DriverId);

        var delivered = AsConsumed(outbox.Messages[2]);
        Assert.True(delivered.Is<ShipmentDelivered>());
        Assert.Equal(driverId, delivered.Data<ShipmentDelivered>().DriverId);
    }

    [Fact]
    public void CancelledBeforeDispatch_FleetServiceSeesNullDriverId()
    {
        // FleetService skips cancellations with no driver. That only works if the null survives serialization.
        var outbox = new CapturingOutbox();
        var shipment = Shipment.Create(new ShipmentParties(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
            "A", "B", 1m, "client", null);
        new ShipmentEventPublisher(outbox).Transitioned(shipment, shipment.Cancel("client", null, byAdmin: false));

        var cancelled = AsConsumed(Assert.Single(outbox.Messages));

        Assert.Null(cancelled.Data<ShipmentCancelled>().DriverId);
    }

    [Fact]
    public void OlderFleetService_ToleratesFieldsAddedByANewerShipmentService()
    {
        // FORWARD compatibility in action, the "tolerant reader" rule: a newer ShipmentService may add a field that
        // the FleetService currently in production has never heard of. Its deserializer must ignore it, not crash.
        // (ContractJson.Options sets UnmappedMemberHandling.Skip. This test fails if someone changes that to Disallow.)
        var outbox = new CapturingOutbox();
        var shipment = Shipment.Create(new ShipmentParties(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
            "A", "B", 1m, "client", null);
        var driverId = Guid.NewGuid();
        new ShipmentEventPublisher(outbox).Transitioned(shipment, shipment.Dispatch(driverId, Guid.NewGuid(), Guid.NewGuid(), "admin"));

        // Simulate the newer producer: add an unknown field to the payload and to the envelope.
        var json = JsonNode.Parse(outbox.Messages[0].Json)!;
        json["data"]!["estimatedArrival"] = "2026-12-24T10:00:00Z";
        json["priority"] = "HIGH";

        var evt = AsConsumed(("ShipmentDispatched", shipment.Id.ToString(), json.ToJsonString()));

        Assert.Equal(driverId, evt.Data<ShipmentDispatched>().DriverId);
    }

    /// <summary>Wraps a captured message the way FleetService's Kafka consumer does before calling the handler.</summary>
    private static ConsumedEvent AsConsumed((string Type, string Key, string Json) message)
    {
        using var document = JsonDocument.Parse(message.Json);
        return new ConsumedEvent
        {
            Topic = Topics.ShipmentLifecycleV1,
            Partition = 0,
            Offset = 0,
            Key = message.Key,
            EventId = document.RootElement.GetProperty("eventId").GetGuid(),
            Type = message.Type,
            SchemaVersion = 1,
            Envelope = document.RootElement.Clone() // Clone: the element must outlive the JsonDocument
        };
    }
}
