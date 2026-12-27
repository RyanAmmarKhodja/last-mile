using LastMile.Messaging.Outbox;

namespace LastMile.TestKit;

/// <summary>
/// A hand-written SPY for <see cref="IEventOutbox"/>: it remembers every event so the test can look at them afterwards.
/// </summary>
/// <remarks>
/// In the ShipmentService tests this was an NSubstitute mock. Both work. A hand-written spy wins here because
/// <c>Enqueue&lt;T&gt;</c> is generic, and NSubstitute matches generic calls by exact T: "did not receive
/// Enqueue&lt;object&gt;" is always true, so such an assertion can never fail. With a plain list there is no trap:
/// <c>Assert.Empty(outbox.Events)</c> means what it says.
/// Rule of thumb: reach for a mocking library when the interface is big, write five lines when it is small.
/// </remarks>
public sealed class RecordingOutbox : IEventOutbox
{
    private readonly List<(string Key, object Payload)> _events = [];

    /// <summary>Everything published, in order. Key = the Kafka message key.</summary>
    public IReadOnlyList<(string Key, object Payload)> Events => _events;

    /// <summary>Just the payloads, in order: handy for <c>Assert.Equal</c>, because event records compare by value.</summary>
    public IEnumerable<object> Payloads => _events.Select(e => e.Payload);

    public Guid Enqueue<TPayload>(string subject, TPayload payload) where TPayload : notnull
    {
        _events.Add((subject, payload));
        return Guid.NewGuid();
    }

    /// <summary>Forget what happened during Arrange, so that Assert only sees what Act published.</summary>
    public void Clear() => _events.Clear();
}
