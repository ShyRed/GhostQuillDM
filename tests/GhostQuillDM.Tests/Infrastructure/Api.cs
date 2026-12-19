using System.Net;
using System.Net.Http.Json;
using System.Text;

namespace GhostQuillDM.Tests.Infrastructure;

public sealed record Me(long Id, string Username, bool IsAdmin, string Status, bool MustChangePassword, string UiLanguage);
public sealed record UserRow(long Id, string Username, bool IsAdmin, string Status, bool MustChangePassword);
public sealed record ErrorBody(string Error);
public sealed record TempPassword(string TemporaryPassword);
public sealed record ProviderRow(long Id, string Name, string BaseUrl, bool HasApiKey, string NarrationModel, string? UtilityModel, int ContextSize, int MaxParallel);
public sealed record SseEvent(string Type, string Data);

public static class Api
{
    public const string Password = "correct horse battery";

    public static Task<HttpResponseMessage> Register(this HttpClient client, string username, string password = Password) =>
        client.PostAsJsonAsync("/api/auth/register", new { username, password, uiLanguage = "de" });

    public static Task<HttpResponseMessage> Login(this HttpClient client, string username, string password = Password) =>
        client.PostAsJsonAsync("/api/auth/login", new { username, password });

    public static async Task<Me> RegisterOk(this HttpClient client, string username, string password = Password)
    {
        var response = await client.Register(username, password);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Me>())!;
    }

    public static async Task<Me?> MeOrNull(this HttpClient client)
    {
        var response = await client.GetAsync("/api/auth/me");
        return response.StatusCode == HttpStatusCode.Unauthorized ? null : (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Me>())!;
    }

    public static async Task<string> ErrorCode(this HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<ErrorBody>())!.Error;

    /// <summary>Signs up the first user, who becomes the admin.</summary>
    public static async Task<(HttpClient Client, Me Me)> Admin(this TestApp app)
    {
        var client = app.Browser();
        return (client, await client.RegisterOk("admin"));
    }

    public static async Task<List<SseEvent>> ReadEvents(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        var events = new List<SseEvent>();
        foreach (var block in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var type = "message";
            var data = new StringBuilder();
            foreach (var line in block.Split('\n'))
            {
                if (line.StartsWith("event:", StringComparison.Ordinal)) type = line[6..].Trim();
                else if (line.StartsWith("data:", StringComparison.Ordinal)) data.Append(line[5..].TrimStart());
            }
            events.Add(new SseEvent(type, data.ToString()));
        }
        return events;
    }
}
