using System.Text.Json;
using LastMile.Contracts;
using LastMile.Messaging.Inbox;

namespace LastMile.TestKit;

/// <summary>Builds the <see cref="ConsumedEvent"/> a Kafka handler receives, without Kafka.</summary>
public static class TestEvents
{
    /// <summary>
    /// Wraps a payload in the real envelope, turns it into JSON and parses it back, exactly what happens between two
    /// services. So the handler under test really deserializes, and a payload that can't make the trip fails here too.
    /// </summary>
    public static ConsumedEvent Consumed<TPayload>(TPayload payload, string key = "test-key") where TPayload : notnull
    {
        var entry = EventCatalog.For(typeof(TPayload)); // topic + type come from [IntegrationEvent] on the record
        var eventId = Guid.NewGuid();
        var envelope = new EventEnvelope<TPayload>(eventId, entry.Type, entry.SchemaVersion, "test", DateTimeOffset.UtcNow,
            null, key, payload);

        return new ConsumedEvent
        {
            Topic = entry.Topic, Partition = 0, Offset = 0, Key = key,
            EventId = eventId, Type = entry.Type, SchemaVersion = entry.SchemaVersion,
            Envelope = JsonSerializer.SerializeToElement(envelope, ContractJson.Options)
        };
    }
}
