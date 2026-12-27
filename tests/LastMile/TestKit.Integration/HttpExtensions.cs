using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LastMile.TestKit.Integration;

public static class HttpExtensions
{
    /// <summary>The services' JSON convention: camelCase, enums as strings.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Logs the client in with a JWT (null = anonymous).</summary>
    public static HttpClient WithToken(this HttpClient client, string? jwt)
    {
        client.DefaultRequestHeaders.Authorization = jwt is null ? null : new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    /// <summary>Reads the body, failing with the server's error message when the status isn't 2xx.</summary>
    public static async Task<T> ReadAsync<T>(this Task<HttpResponseMessage> request)
    {
        var response = await request;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }
}
