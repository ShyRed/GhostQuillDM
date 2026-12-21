using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// The server's HTTP API as one user of a run calls it, with JSON bodies; a refused request throws <see cref="HarnessException"/> with the
/// server's error code. Request bodies never reach the console (the provider's one holds the API key).
/// </summary>
internal sealed class ServerApi(HttpClient client, string user)
{
    /// <summary>Who calls, for the messages of refusals.</summary>
    public string User { get; } = user;

    /// <summary>GETs <paramref name="path"/>.</summary>
    public Task<JsonNode> GetAsync(string path, CancellationToken ct) => SendAsync(HttpMethod.Get, path, null, ct);

    /// <summary>POSTs <paramref name="body"/> (none: an empty body) to <paramref name="path"/>.</summary>
    public Task<JsonNode> PostAsync(string path, JsonNode? body, CancellationToken ct) => SendAsync(HttpMethod.Post, path, body, ct);

    /// <summary>PUTs <paramref name="body"/> to <paramref name="path"/>.</summary>
    public Task<JsonNode> PutAsync(string path, JsonNode body, CancellationToken ct) => SendAsync(HttpMethod.Put, path, body, ct);

    private async Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }
        using var response = await client.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var code = ErrorCode(text);
            throw new HarnessException(string.Create(CultureInfo.InvariantCulture,
                $"{method} {path} as {User} was refused with HTTP {(int)response.StatusCode}: {code ?? "no error code"}."), code);
        }
        return response.StatusCode == HttpStatusCode.NoContent || text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) ?? new JsonObject();
    }

    private static string? ErrorCode(string text)
    {
        try
        {
            return JsonNode.Parse(text)?["error"]?.GetValue<string>();
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
