using System.Text.Json.Nodes;
using LastMile.Contracts;
using LastMile.Messaging.Serialization;
using LastMile.Shipments.ContractTests.Infrastructure;

namespace LastMile.Shipments.ContractTests.Events;

// =====================================================================================================================
// PROVIDER CONTRACT: the events ShipmentService publishes on shipment.lifecycle.v1
// ---------------------------------------------------------------------------------------------------------------------
// WHAT IS A CONTRACT TEST?
//   Two services that talk to each other agree on a message format: the contract. Each side is tested and deployed
//   separately, so nothing stops ShipmentService from shipping a change that FleetService can't read. Unit tests
//   don't notice (each side agrees with itself), and integration tests only start ONE service.
//   A contract test pins the agreement down and fails the moment one side drifts from it.
//
// HOW IT WORKS HERE (a "schema snapshot" contract test):
//   1. The JSON Schema of every event is GENERATED from the C# records in shared/LastMile.Contracts, by the same
//      code (EventSchemas) that registers it with the Schema Registry in production.
//   2. It is compared with the APPROVED schema in Approved/shipment.lifecycle.v1/<EventType>.schema.json.
//   3. Identical: pass. Different: the test lists every change and classifies it (SchemaCompatibility):
//        BREAKING → fail. Don't approve it: publish a new topic version (.v2) instead.
//        ADDITIVE → fail until a human approves it (APPROVE_CONTRACTS=1), so the change is reviewed in the PR.
//
// TRY IT (then undo with git checkout): in shared/LastMile.Contracts/Shipment/ShipmentEvents.cs,
//   * rename ShipmentDispatched.DriverId to CourierId              → BREAKING: $.data.driverId removed
//   * add `string? Note = null` as the last ShipmentCreated param  → ADDITIVE: $.data.note new optional field
//   * add `string Note` (no default)                              → BREAKING: new required field
// =====================================================================================================================

public class EventSchemaContractTests
{
    private const string Topic = Topics.ShipmentLifecycleV1;

    /// <summary>Every event type bound to the topic by [IntegrationEvent], found by reflection, so a NEW event type
    /// is automatically covered (and fails until its contract is approved).</summary>
    public static TheoryData<string> PublishedEventTypes()
    {
        var data = new TheoryData<string>();
        foreach (var entry in EventCatalog.All.Where(e => e.Topic == Topic)) data.Add(entry.Type);
        return data;
    }

    [Theory]
    [MemberData(nameof(PublishedEventTypes))]
    public void CurrentSchema_MatchesApprovedContract(string eventType)
    {
        var entry = EventCatalog.All.Single(e => e.Topic == Topic && e.Type == eventType);
        var currentText = Pretty(EventSchemas.For(entry.PayloadType)); // exactly what the Schema Registry receives
        var approvedText = ApprovedContracts.Read(Topic, eventType);

        // ---- No approved contract yet: a brand-new event type
        if (approvedText is null)
        {
            if (ApprovedContracts.ApproveMode)
            {
                ApprovedContracts.Write(Topic, eventType, currentText);
                return;
            }
            Assert.Fail($"{eventType} has no approved contract. Review the schema, then run with APPROVE_CONTRACTS=1 " +
                        $"to create {ApprovedContracts.PathFor(Topic, eventType)} and commit it.");
        }

        var changes = SchemaCompatibility.Compare(JsonNode.Parse(approvedText)!, JsonNode.Parse(currentText)!);
        if (changes.Count == 0) return; // the code still honours the agreement

        // ---- Breaking: never approvable
        var breaking = changes.Where(c => c.Kind == ChangeKind.Breaking).ToList();
        Assert.True(breaking.Count == 0,
            $"BREAKING change to {Topic} {eventType}. Consumers that haven't upgraded would fail:\n  " +
            string.Join("\n  ", breaking) +
            $"\nRevert it, or publish the new shape on a new topic version (e.g. shipment.lifecycle.v2). " +
            "See documents/kafka-architecture.md §4.");

        // ---- Additive only: allowed, but a human must approve it
        if (ApprovedContracts.ApproveMode)
        {
            ApprovedContracts.Write(Topic, eventType, currentText);
            return;
        }
        Assert.Fail($"{eventType} changed in a backward-safe way:\n  {string.Join("\n  ", changes)}\n" +
                    "If intended, approve with APPROVE_CONTRACTS=1 and commit the updated Approved/ file.");
    }

    [Fact]
    public void ApprovedContracts_AllStillPublished()
    {
        // The reverse direction: deleting an event type (or renaming it, e.g. ShipmentFailed → DeliveryFailed) leaves
        // an approved contract nobody honours anymore. Consumers waiting for that event would silently stop working.
        var folder = Path.Combine(ApprovedContracts.Folder, Topic);
        var approvedTypes = Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.schema.json").Select(f => Path.GetFileName(f).Replace(".schema.json", ""))
            : [];
        var publishedTypes = EventCatalog.All.Where(e => e.Topic == Topic).Select(e => e.Type).ToHashSet();

        var orphans = approvedTypes.Where(t => !publishedTypes.Contains(t)).ToList();

        Assert.True(orphans.Count == 0,
            $"Approved event types no longer published on {Topic}: {string.Join(", ", orphans)}. " +
            "Removing or renaming an event type is a breaking change.");
    }

    // Stored indented so a change shows up as a readable line-by-line diff in code review.
    private static string Pretty(string json) =>
        JsonNode.Parse(json)!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
}
