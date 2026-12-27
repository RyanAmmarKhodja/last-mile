using System.Text.Json;
using LastMile.Contracts;
using LastMile.Messaging.Outbox;

namespace LastMile.Shipments.ContractTests.Infrastructure;

/// <summary>
/// A hand-written fake <see cref="IEventOutbox"/> that keeps every event the publisher enqueues, already wrapped in
/// the same envelope and serialized with the same JSON options as the real outbox, i.e. the exact bytes that would
/// reach Kafka (minus the 5-byte Schema Registry header).
/// </summary>
/// <remarks>
/// A mock library could record the calls too, but here we need the ACTUAL serialized JSON, so a tiny class that
/// does the serialization is simpler than configuring a mock to do it.
/// </remarks>
public sealed class CapturingOutbox : IEventOutbox
{
    public List<(string Type, string Key, string Json)> Messages { get; } = [];

    public Guid Enqueue<TPayload>(string subject, TPayload payload) where TPayload : notnull
    {
        var entry = EventCatalog.For(typeof(TPayload)); // topic + type name from [IntegrationEvent]
        var envelope = new EventEnvelope<TPayload>(Guid.CreateVersion7(), entry.Type, entry.SchemaVersion,
            "shipment-service", DateTimeOffset.UtcNow, "contract-test", subject, payload);
        Messages.Add((entry.Type, subject, JsonSerializer.Serialize(envelope, ContractJson.Options)));
        return envelope.EventId;
    }
}
