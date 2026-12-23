using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GhostQuillDM.Data;
using GhostQuillDM.Diagnostics;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests;

public sealed class PlatformTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    [Fact]
    public void System_checks_pass_fts5_trigram_and_german_casing()
    {
        var report = SystemChecks.Run();

        Assert.All(report.Checks, c => Assert.True(c.Passed, $"{c.Name}: {c.Detail}"));
        // The export's JSON contract reads back as written (#26); --self-check proves it in the AOT binary.
        Assert.Contains(report.Checks, c => c.Name == "export_json_round_trip");
        Assert.True(report.InvariantGlobalization);
        Assert.False(report.NativeAot); // Tests run on the JIT; CI checks the AOT binary with --self-check.
    }

    [Fact]
    public async Task Diagnostics_are_available_to_admins()
    {
        var (admin, _) = await _app.Admin();

        var report = await admin.GetFromJsonAsync<JsonElement>("/api/admin/diagnostics");

        Assert.True(report.GetProperty("allPassed").GetBoolean());
        // The version comes from the release tag (#80). A build without one, as here, does not pass for a release.
        Assert.StartsWith("0.0.0-dev", report.GetProperty("version").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Diagnostics_with_the_version_are_refused_to_everyone_else()
    {
        var (admin, _) = await _app.Admin();
        var (player, _) = await _app.ActiveUser(admin, "mira");

        Assert.Equal(HttpStatusCode.Forbidden, (await player.GetAsync("/api/admin/diagnostics")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _app.Browser().GetAsync("/api/admin/diagnostics")).StatusCode);
    }

    [Fact]
    public async Task Health_endpoint_answers_without_signing_in()
    {
        Assert.Equal("ok", await _app.Browser().GetStringAsync("/health"));
    }

    [Fact]
    public async Task The_embedded_web_ui_is_served_with_security_headers()
    {
        var client = _app.Browser();

        var index = await client.GetAsync("/");
        var german = await client.GetFromJsonAsync<Dictionary<string, string>>("/i18n/de.json");

        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Contains("js/app.js", await index.Content.ReadAsStringAsync());
        Assert.Contains("default-src 'self'", index.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", index.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("Anmelden", german!["auth.login.submit"]);
    }

    private static Dictionary<string, string> LoadDictionary(string lang)
    {
        using var stream = typeof(Program).Assembly.GetManifestResourceStream($"GhostQuillDM.wwwroot.i18n.{lang}.json")
            ?? throw new InvalidOperationException($"Missing embedded {lang}.json");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    [Fact]
    public void German_and_english_dictionaries_have_the_same_keys()
    {
        Assert.Equal(LoadDictionary("en").Keys.Order(), LoadDictionary("de").Keys.Order());
    }

    [Theory]
    [InlineData("en")]
    [InlineData("de")]
    public void The_backups_page_explains_the_keys_folder_and_how_to_restore(string lang)
    {
        var dictionary = LoadDictionary(lang);

        Assert.Contains("keys", dictionary["backups.keys"], StringComparison.Ordinal);
        Assert.Contains("ghostquill.db-wal", dictionary["backups.restore"], StringComparison.Ordinal);
        Assert.Contains("keys", dictionary["backups.restore"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_older_binary_refuses_a_database_from_a_newer_version()
    {
        await _app.Admin();
        using (var connection = new SqliteConnection($"Data Source={_app.DatabasePath}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version = 999";
            command.ExecuteNonQuery();
        }

        var error = Assert.Throws<InvalidOperationException>(() => Migrator.Migrate(new Db(_app.DatabasePath)));

        Assert.Contains("schema version 999", error.Message);
    }

    [Fact]
    public async Task Migrations_are_applied_once_and_tracked_in_user_version()
    {
        await _app.Admin(); // starts the server, which migrates
        var db = new Db(_app.DatabasePath);

        var appliedAgain = Migrator.Migrate(db);

        Assert.Equal(0, appliedAgain);
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        Assert.Equal((long)Migrator.Scripts().Max(s => s.Number), (long)command.ExecuteScalar()!);
        command.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", command.ExecuteScalar());
    }
}
