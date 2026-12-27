using System.Diagnostics;

namespace LastMile.TestKit.Integration;

/// <summary>Waiting for something that happens in the background (a Kafka consumer, a timer...).</summary>
/// <remarks>
/// NEVER write <c>await Task.Delay(2000)</c> and hope. Too short: the test fails on a busy machine ("flaky"). Long enough
/// to be safe: every run pays the full wait. Polling gives both: it returns as soon as the condition is true (usually
/// milliseconds), and the generous timeout is only ever spent when something is really broken.
/// </remarks>
public static class Eventually
{
    public static async Task<T> GetAsync<T>(Func<Task<T?>> probe, string what, int timeoutSeconds = 30)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            if (await probe() is { } value) return value;
            if (clock.Elapsed.TotalSeconds > timeoutSeconds)
                throw new TimeoutException($"Waited {timeoutSeconds} s, but this never happened: {what}");
            await Task.Delay(50);
        }
    }

    public static Task TrueAsync(Func<Task<bool>> condition, string what, int timeoutSeconds = 30) =>
        GetAsync<object>(async () => await condition() ? new object() : null, what, timeoutSeconds);
}
