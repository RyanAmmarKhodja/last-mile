using System.Text.Json;
using Json.Schema;
using LastMile.Contracts;
using LastMile.Shipments.ContractTests.Infrastructure;
using LastMile.Shipments.Core;
using LastMile.Shipments.Services;

namespace LastMile.Shipments.ContractTests.Events;

// =====================================================================================================================
// PROVIDER VERIFICATION: do the messages ShipmentService REALLY sends match the approved contract?
// ---------------------------------------------------------------------------------------------------------------------
// EventSchemaContractTests checks the SHAPE of the C# records. But a correct shape can still carry wrong data:
// ShipmentEventPublisher could put a null where the contract promises a value, or skip an event type entirely.
//
// So here we drive the real domain model (Shipment) and the real ShipmentEventPublisher through every transition,
// capture the JSON exactly as the outbox would store it, and VALIDATE each message against the APPROVED schema file
// with a JSON Schema validator (JsonSchema.Net). This is the same idea as "provider verification" in Pact:
// replay realistic interactions against the provider and check that its output satisfies the contract.
//
// No database, no HTTP, no Kafka: contract tests are as fast as unit tests.
// =====================================================================================================================

public class PublishedEventsConformTests
{
    private readonly CapturingOutbox _outbox = new();
    private readonly ShipmentEventPublisher _publisher;

    public PublishedEventsConformTests() => _publisher = new ShipmentEventPublisher(_outbox);

    [Fact]
    public void FullLifecycle_EveryMessageValidatesAgainstApprovedSchema()
    {
        // created → dispatched → in transit → delivered (with a note)
        var delivered = NewShipment();
        _publisher.Created(delivered);
        _publisher.Transitioned(delivered, delivered.Dispatch(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "admin"));
        _publisher.Transitioned(delivered, delivered.Pickup("driver"));
        _publisher.Transitioned(delivered, delivered.Deliver("driver", "Left at reception"));

        // in transit → failed (reason is mandatory)
        var failed = NewShipment();
        failed.Dispatch(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "admin");
        failed.Pickup("driver");
        _publisher.Transitioned(failed, failed.Fail("driver", "Nobody home"));

        // cancelled BEFORE dispatch: driverId and reason are null. The edge cases are where contracts break.
        var cancelledEarly = NewShipment();
        _publisher.Transitioned(cancelledEarly, cancelledEarly.Cancel("sender", null, byAdmin: false));

        // cancelled AFTER dispatch: driverId is set
        var cancelledLate = NewShipment();
        cancelledLate.Dispatch(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "admin");
        _publisher.Transitioned(cancelledLate, cancelledLate.Cancel("admin", "Customer request", byAdmin: true));

        // Every published event type must have been exercised at least once, or this test has a blind spot.
        var expectedTypes = EventCatalog.All.Where(e => e.Topic == Topics.ShipmentLifecycleV1).Select(e => e.Type);
        Assert.Equivalent(expectedTypes, _outbox.Messages.Select(m => m.Type).Distinct());

        // Assert.All reports EVERY failing message, not just the first one.
        Assert.All(_outbox.Messages, message => AssertConforms(message.Type, message.Json));
    }

    [Fact]
    public void MessageKey_IsTheShipmentId()
    {
        // Part of the contract that isn't in the schema: the Kafka key. Same key = same partition = events of one
        // shipment are consumed in order. If the key changed, FleetService could see "Delivered" before "Dispatched".
        var shipment = NewShipment();
        _publisher.Created(shipment);

        Assert.Equal(shipment.Id.ToString(), Assert.Single(_outbox.Messages).Key);
    }

    private static void AssertConforms(string eventType, string json)
    {
        var schemaText = ApprovedContracts.Read(Topics.ShipmentLifecycleV1, eventType)
                         ?? throw new InvalidOperationException($"No approved contract for {eventType}");
        var schema = JsonSchema.FromText(schemaText);

        using var document = JsonDocument.Parse(json);
        // OutputFormat.List flattens the result so each error comes with its location in the message.
        // RequireFormatValidation: in draft-07, "format": "uuid" is only a hint unless the validator is told to
        // enforce it. We want "driverId": "not-a-guid" to FAIL, so we turn it on.
        var result = schema.Evaluate(document.RootElement,
            new EvaluationOptions { OutputFormat = OutputFormat.List, RequireFormatValidation = true });

        var errors = (result.Details ?? [])
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation}: {e.Value}"));
        Assert.True(result.IsValid, $"{eventType} does not match its approved contract:\n  {string.Join("\n  ", errors)}\n{json}");
    }

    private static Shipment NewShipment() => Shipment.Create(
        new ShipmentParties(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()),
        "1 Origin St", "2 Destination Ave", 12.5m, "client", notes: null);
}
