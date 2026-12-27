using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using LastMile.Contracts;
using LastMile.Messaging.Serialization;
using Testcontainers.Kafka;

namespace LastMile.TestKit.Integration;

// =====================================================================================================================
// A REAL KAFKA BROKER, and the test playing the role of the OTHER service
// ---------------------------------------------------------------------------------------------------------------------
// The ShipmentService integration tests had no Kafka: that service only PUBLISHES, and its job ends at the outbox table.
// ProfileService, FleetService and FleetTrackingService also CONSUME. Their main input is a Kafka topic, so here we need
// the broker: the test publishes an event the way AuthService (or Fleet, or Shipment) would, and the app's real
// background consumer picks it up.
//
// What that covers and no unit test can: the subscription, the 5-byte Schema Registry header, the envelope parsing, the
// routing by topic, the inbox de-duplication, the database transaction, and the dead-letter topic.
//
// The Schema Registry itself isn't started. Consumers only strip its header and never call it, and the image is 4 GB.
// =====================================================================================================================

public sealed class KafkaHarness : IAsyncDisposable
{
    private readonly KafkaContainer _container = new KafkaBuilder("apache/kafka:3.9.0").Build(); // as in docker-compose
    private IProducer<string, byte[]>? _producer;

    public string BootstrapServers => _container.GetBootstrapAddress();

    /// <summary>Starts the broker and creates each topic with its dead-letter topic.</summary>
    public async Task StartAsync(IEnumerable<string> topics)
    {
        await _container.StartAsync();

        // Create the topics BEFORE the app starts: subscribing to a missing topic makes the consumer back off for 5 s.
        // One partition each, so the order in which a test publishes is the order in which the app consumes.
        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = BootstrapServers }).Build();
        await admin.CreateTopicsAsync(topics.SelectMany(t => new[] { t, Topics.DeadLetter(t) })
            .Select(t => new TopicSpecification { Name = t, NumPartitions = 1, ReplicationFactor = 1 }));

        _producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = BootstrapServers }).Build();
    }

    /// <summary>Publishes an event exactly as another service's OutboxRelay would. Returns its event id.</summary>
    /// <param name="eventId">Pass the same id twice to simulate Kafka delivering one event twice.</param>
    public async Task<Guid> PublishAsync<TPayload>(string key, TPayload payload, Guid? eventId = null) where TPayload : notnull
    {
        var id = eventId ?? Guid.NewGuid();
        var entry = EventCatalog.For(typeof(TPayload));
        var envelope = new EventEnvelope<TPayload>(id, entry.Type, entry.SchemaVersion, "test", DateTimeOffset.UtcNow, null,
            key, payload);
        var json = JsonSerializer.SerializeToUtf8Bytes(envelope, ContractJson.Options);
        await _producer!.ProduceAsync(entry.Topic, new Message<string, byte[]>
        {
            Key = key,
            Value = EventSerializer.Frame(schemaId: 1, json)
        });
        return id;
    }

    /// <summary>Waits until a message with this key lands in the topic's dead-letter topic, and returns its error header.</summary>
    public Task<string> DeadLetterErrorAsync(string topic, string key) => Task.Run(() =>
    {
        // A brand-new group id per call + Earliest = read the topic from the start, whatever other tests did.
        using var consumer = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = BootstrapServers, GroupId = $"test-{Guid.NewGuid()}", AutoOffsetReset = AutoOffsetReset.Earliest
        }).Build();
        consumer.Subscribe(Topics.DeadLetter(topic));

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            var result = consumer.Consume(TimeSpan.FromMilliseconds(200));
            if (result?.Message.Key == key)
                return Encoding.UTF8.GetString(result.Message.Headers.GetLastBytes(EventHeaders.DlqError));
        }
        throw new TimeoutException($"No message with key {key} reached {Topics.DeadLetter(topic)} within 30 s.");
    });

    public async ValueTask DisposeAsync()
    {
        _producer?.Dispose();
        await _container.DisposeAsync();
    }
}
