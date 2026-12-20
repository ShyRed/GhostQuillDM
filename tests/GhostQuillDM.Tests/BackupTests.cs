using System.Net;
using System.Net.Http.Json;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;

namespace GhostQuillDM.Tests;

public sealed record BackupRow(string Name, long Size, DateTimeOffset CreatedAt);

public sealed class BackupTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private string BackupsDirectory => Path.Join(_app.DataDirectory, "backups");

    private static async Task<BackupRow> BackupOk(HttpClient admin)
    {
        var response = await admin.PostAsync("/api/admin/backups", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<BackupRow>())!;
    }

    /// <summary>Opens a backup file read-only, outside the server's connection pool.</summary>
    private SqliteConnection OpenBackup(string name)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(BackupsDirectory, name),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }

    private static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    /// <summary>The backup passes SQLite's integrity check and holds between the given numbers of users.</summary>
    private void AssertIntactCopy(string name, long minUsers, long maxUsers)
    {
        using var copy = OpenBackup(name);
        Assert.Equal("ok", Scalar(copy, "PRAGMA integrity_check"));
        Assert.InRange((long)Scalar(copy, "SELECT COUNT(*) FROM users")!, minUsers, maxUsers);
    }

    private long LiveUserVersion()
    {
        using var connection = new SqliteConnection($"Data Source={_app.DatabasePath};Pooling=False");
        connection.Open();
        return (long)Scalar(connection, "PRAGMA user_version")!;
    }

    [Fact]
    public async Task Backup_now_writes_a_valid_copy_of_the_database_into_the_backups_folder()
    {
        var (admin, _) = await _app.Admin();
        await _app.Browser().RegisterOk("mira");

        var backup = await BackupOk(admin);

        Assert.Matches(@"^ghostquill-\d{8}-\d{6}(-\d+)?\.db$", backup.Name);
        Assert.Equal(new FileInfo(Path.Join(BackupsDirectory, backup.Name)).Length, backup.Size);
        using var copy = OpenBackup(backup.Name);
        Assert.Equal("ok", Scalar(copy, "PRAGMA integrity_check"));
        Assert.True(LiveUserVersion() > 0);
        Assert.Equal(LiveUserVersion(), (long)Scalar(copy, "PRAGMA user_version")!);
        Assert.Equal(2L, Scalar(copy, "SELECT COUNT(*) FROM users WHERE username IN ('admin', 'mira')"));
    }

    [Fact]
    public async Task Backups_taken_while_the_server_keeps_writing_are_consistent()
    {
        var (admin, _) = await _app.Admin();
        using var writing = new CancellationTokenSource();
        var writerRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = Task.Run(async () =>
        {
            var registered = 0;
            while (!writing.IsCancellationRequested)
            {
                await _app.Browser().RegisterOk($"player{registered++}");
                writerRunning.TrySetResult();
            }
            return registered;
        });
        await writerRunning.Task;

        var backups = new List<BackupRow>();
        for (var i = 0; i < 5; i++)
        {
            backups.Add(await BackupOk(admin));
        }
        await writing.CancelAsync();
        var registered = await writer;

        Assert.Equal(5, backups.Select(b => b.Name).Distinct().Count());
        Assert.All(backups, b => AssertIntactCopy(b.Name, minUsers: 1, maxUsers: registered + 1));
        Assert.Equal(registered + 1, _app.Count("users"));
    }

    [Fact]
    public async Task Two_backups_started_at_once_each_write_their_own_file()
    {
        var (admin, _) = await _app.Admin();

        var both = await Task.WhenAll(BackupOk(admin), BackupOk(admin));

        Assert.NotEqual(both[0].Name, both[1].Name);
        Assert.All(both, b => AssertIntactCopy(b.Name, minUsers: 1, maxUsers: 1));
        Assert.Equal(2, Directory.GetFiles(BackupsDirectory).Length);
    }

    [Fact]
    public async Task The_list_shows_existing_backups_newest_first()
    {
        var (admin, _) = await _app.Admin();
        Assert.Empty((await admin.GetFromJsonAsync<List<BackupRow>>("/api/admin/backups"))!);
        var first = await BackupOk(admin);
        var second = await BackupOk(admin);

        var list = (await admin.GetFromJsonAsync<List<BackupRow>>("/api/admin/backups"))!;

        Assert.Equal([second.Name, first.Name], list.Select(b => b.Name));
        Assert.All(list, b => Assert.True(b.Size > 0));
        Assert.All(list, b => Assert.InRange(b.CreatedAt, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    [Fact]
    public async Task The_list_leaves_out_files_that_are_not_finished_backups()
    {
        var (admin, _) = await _app.Admin();
        var backup = await BackupOk(admin);
        await File.WriteAllTextAsync(Path.Join(BackupsDirectory, "notes.txt"), "x");
        await File.WriteAllTextAsync(Path.Join(BackupsDirectory, "ghostquill-20260101-000000.db.partial"), "x");

        var list = (await admin.GetFromJsonAsync<List<BackupRow>>("/api/admin/backups"))!;

        Assert.Equal([backup.Name], list.Select(b => b.Name));
    }

    [Fact]
    public async Task Only_admins_may_take_list_or_delete_backups()
    {
        var (admin, _) = await _app.Admin();
        var backup = await BackupOk(admin);
        var (player, _) = await _app.ActiveUser(admin, "mira");
        var anonymous = _app.Browser();

        foreach (var (client, status) in new[] { (player, HttpStatusCode.Forbidden), (anonymous, HttpStatusCode.Unauthorized) })
        {
            Assert.Equal(status, (await client.PostAsync("/api/admin/backups", null)).StatusCode);
            Assert.Equal(status, (await client.GetAsync("/api/admin/backups")).StatusCode);
            Assert.Equal(status, (await client.DeleteAsync($"/api/admin/backups/{backup.Name}")).StatusCode);
        }
        Assert.Equal([backup.Name], Directory.GetFiles(BackupsDirectory).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_backup_requested_from_another_origin_is_rejected()
    {
        var (admin, _) = await _app.Admin();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/admin/backups");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        var response = await admin.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(GhostQuillDM.Web.CrossOriginGuard.ErrorCode, await response.ErrorCode());
        Assert.False(Directory.Exists(BackupsDirectory));
    }

    [Fact]
    public async Task An_admin_can_delete_a_backup()
    {
        var (admin, _) = await _app.Admin();
        var old = await BackupOk(admin);
        var kept = await BackupOk(admin);

        var response = await admin.DeleteAsync($"/api/admin/backups/{old.Name}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal([kept.Name], (await admin.GetFromJsonAsync<List<BackupRow>>("/api/admin/backups"))!.Select(b => b.Name));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/admin/backups/{old.Name}")).StatusCode);
    }

    [Theory]
    [InlineData("ghostquill.db")]
    [InlineData("..%2Fghostquill.db")]
    [InlineData("..%5Cghostquill.db")]
    [InlineData("notes.txt")]
    [InlineData("GHOSTQUILL-20260101-000000.DB")]
    public async Task Deleting_anything_but_a_backup_by_its_exact_name_is_not_found(string name)
    {
        var (admin, _) = await _app.Admin();
        await BackupOk(admin);
        await File.WriteAllTextAsync(Path.Join(BackupsDirectory, "notes.txt"), "x");
        var before = Directory.GetFiles(BackupsDirectory).Length;

        var response = await admin.DeleteAsync($"/api/admin/backups/{name}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("not_found", await response.ErrorCode());
        Assert.Equal(before, Directory.GetFiles(BackupsDirectory).Length);
        Assert.True(File.Exists(_app.DatabasePath));
    }

    [Fact]
    public async Task A_disk_error_returns_an_error_code_and_the_server_keeps_serving()
    {
        var (admin, _) = await _app.Admin();
        // A file where the backups folder should be: the folder cannot be created.
        await File.WriteAllTextAsync(BackupsDirectory, "in the way");

        var response = await admin.PostAsync("/api/admin/backups", null);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("""{"error":"backup_failed"}""", body);
        Assert.Equal("in the way", await File.ReadAllTextAsync(BackupsDirectory));
        Assert.Empty((await admin.GetFromJsonAsync<List<BackupRow>>("/api/admin/backups"))!);
        Assert.NotNull(await admin.MeOrNull());
    }
}
