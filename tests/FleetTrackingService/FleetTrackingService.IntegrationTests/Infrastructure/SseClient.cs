using System.Net;

namespace LastMile.Tracking.IntegrationTests.Infrastructure;

/// <summary>
/// Reads a Server-Sent Events stream: an HTTP response that never ends, where the server writes blocks of
/// "event: name" + "data: json" + an empty line.
/// </summary>
/// <remarks>
/// Two traps when testing streams:
///   * a normal GetAsync waits for the END of the response, so it would hang forever. ResponseHeadersRead returns as soon as the
///     headers arrive;
///   * a missing event would also hang forever, so every read has a timeout.
/// </remarks>
public sealed class SseClient : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;

    private SseClient(HttpResponseMessage response, StreamReader reader) => (_response, _reader) = (response, reader);

    public static async Task<SseClient> OpenAsync(HttpClient http, string path)
    {
        var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        return new SseClient(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
    }

    /// <summary>The next event, or null when the server closed the stream.</summary>
    public async Task<(string Name, string Data)?> NextAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string name = "", data = "";
        while (await _reader.ReadLineAsync(timeout.Token) is { } line)
        {
            if (line.StartsWith("event: ")) name = line["event: ".Length..];
            else if (line.StartsWith("data: ")) data = line["data: ".Length..];
            else if (line.Length == 0 && name.Length > 0) return (name, data);
        }
        return null;
    }

    /// <summary>Skips everything (heartbeats...) until an event with this name.</summary>
    public async Task<string> WaitForAsync(string name)
    {
        while (await NextAsync() is { } evt)
            if (evt.Name == name) return evt.Data;
        throw new InvalidOperationException($"The stream ended without a '{name}' event.");
    }

    public ValueTask DisposeAsync()
    {
        _reader.Dispose();
        _response.Dispose(); // closes the connection, as a browser tab would
        return ValueTask.CompletedTask;
    }
}
