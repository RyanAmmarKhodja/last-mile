using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LastMile.Shipments.UnitTests.TestDoubles;

// =====================================================================================================================
// WHY THIS CLASS EXISTS: the "seam" problem
// ---------------------------------------------------------------------------------------------------------------------
// A unit test must not talk to the network. ShipmentService calls ProfileService and AuthService through
// `ProfileClient` and `AuthClient`. Those are `sealed` classes, not interfaces, so mocking libraries like NSubstitute
// or Moq CANNOT replace them (they only fake interfaces and virtual members).
//
// We therefore look one level lower for a "seam" (a place where we can plug in a fake):
//
//     ShipmentService ──► ProfileClient ──► HttpClient ──► HttpMessageHandler ──► (network)
//                                                          ▲
//                                                          └── we replace THIS with FakeHttpHandler
//
// `HttpClient` sends every request through an `HttpMessageHandler`. If we give HttpClient our own handler, the real
// ProfileClient / AuthClient code runs unchanged, but no request ever leaves the process: we decide the answer.
//
// Bonus: this also exercises the real RemoteCall logic (404 → null, 5xx → DependencyUnavailableException), so our
// tests check how ShipmentService reacts to the *real* client behaviour, not to an imagined one.
//
// (If you ever refactor ShipmentService to depend on interfaces such as IProfileClient, you could use NSubstitute
//  directly instead. That's a common design-for-testability change, but it's a production-code decision.)
// =====================================================================================================================

/// <summary>An in-process HTTP "server": maps a request path to a canned response and records every request.</summary>
public sealed class FakeHttpHandler : HttpMessageHandler
{
    // Same JSON settings as the real services (camelCase + enums as strings), so the clients can parse our replies.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every path+query that was requested, in order. Lets a test assert "this service was never called".</summary>
    public List<string> Requests { get; } = [];

    /// <summary>Answer GET <paramref name="pathAndQuery"/> with 200 and <paramref name="body"/> as JSON.</summary>
    public FakeHttpHandler RespondJson(string pathAndQuery, object body)
    {
        _routes[pathAndQuery] = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body, options: Json) };
        return this;
    }

    /// <summary>Answer GET <paramref name="pathAndQuery"/> with an empty response of the given status (e.g. 500).</summary>
    public FakeHttpHandler RespondStatus(string pathAndQuery, HttpStatusCode status)
    {
        _routes[pathAndQuery] = () => new HttpResponseMessage(status);
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.PathAndQuery.TrimStart('/');
        Requests.Add(path);

        // Anything we did not set up behaves like "not found" — exactly what ProfileService/AuthService do for an
        // unknown id or email, and the real clients turn a 404 into `null`.
        var response = _routes.TryGetValue(path, out var make) ? make() : new HttpResponseMessage(HttpStatusCode.NotFound);
        return Task.FromResult(response);
    }

    /// <summary>An HttpClient that uses this handler. The base address is fake; nothing is ever resolved.</summary>
    public HttpClient CreateClient(string baseAddress) => new(this) { BaseAddress = new Uri(baseAddress) };
}
