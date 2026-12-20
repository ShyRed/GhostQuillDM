using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using GhostQuillDM.Data;
using GhostQuillDM.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace GhostQuillDM.Tests;

public sealed record BackupRow(string Name, long Size, DateTimeOffset CreatedAt);

public sealed class BackupTests : IDisposable
{
    private readonly TestApp _app = new();

    public void Dispose() => _app.Dispose();

    private string BackupsDirectory => Path.Join(_app.DataDirectory, "backups");

    private BackupService Service => _app.Services.GetRequiredService<BackupService>();

    private string[] BackupsFolderEntries() => Directory.GetFileSystemEntries(BackupsDirectory).Select(path => Path.GetFileName(path)).ToArray();

    /// <summary>The copy as the server does it, plus something to do once it has written the partial file.</summary>
    private static Action<SqliteConnection, SqliteConnection> CopyThen(Action<string> afterCopy) => (source, destination) =>
    {
        source.BackupDatabase(destination);
        afterCopy(destination.DataSource);
    };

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

        var response = await admin.PostAsync("/api/admin/backups", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var backup = (await response.Content.ReadFromJsonAsync<BackupRow>())!;

        Assert.Matches(@"^ghostquill-\d{8}-\d{6}(-\d+)?\.db$", backup.Name);
        Assert.Equal($"/api/admin/backups/{backup.Name}", response.Headers.Location?.OriginalString);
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

    [Fact]
    public async Task The_list_takes_order_and_time_from_the_names()
    {
        var (admin, _) = await _app.Admin();
        Directory.CreateDirectory(BackupsDirectory);
        string[] newestFirst =
        [
            "ghostquill-20260101-000000-10.db",
            "ghostquill-20260101-000000-9.db",
            "ghostquill-20260101-000000-2.db",
            "ghostquill-20260101-000000.db",
            "ghostquill-20251231-235959.db",
        ];
        // File times in the opposite order, as after a copy that does not keep them.
        for (var i = 0; i < newestFirst.Length; i++)
        {
            var path = Path.Join(BackupsDirectory, newestFirst[i]);
            await File.WriteAllTextAsync(path, "x");
            File.SetLastWriteTimeUtc(path, new DateTime(2030, 1, 1, 0, 0, i, DateTimeKind.Utc));
        }
        await File.WriteAllTextAsync(Path.Join(BackupsDirectory, "ghostquill-20261399-999999.db"), "not a real time");

        var list = (await admin.GetFromJsonAsync<List<BackupRow>>("/api/admin/backups"))!;

        Assert.Equal(newestFirst, list.Select(b => b.Name));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), list[0].CreatedAt);
        Assert.Equal(new DateTimeOffset(2025, 12, 31, 23, 59, 59, TimeSpan.Zero), list[^1].CreatedAt);
    }

    [Fact]
    public async Task A_folder_with_the_next_name_moves_the_backup_to_the_next_number()
    {
        var (admin, _) = await _app.Admin();
        var now = DateTime.UtcNow;
        for (var second = -1; second <= 3; second++)
        {
            Directory.CreateDirectory(Path.Join(BackupsDirectory,
                string.Create(CultureInfo.InvariantCulture, $"ghostquill-{now.AddSeconds(second):yyyyMMdd-HHmmss}.db")));
        }

        var backup = await BackupOk(admin);

        Assert.EndsWith("-2.db", backup.Name);
        using var copy = OpenBackup(backup.Name);
        Assert.Equal("ok", Scalar(copy, "PRAGMA integrity_check"));
    }

    [Fact]
    public async Task Files_left_by_a_backup_that_never_finished_are_removed_before_the_next()
    {
        var (admin, _) = await _app.Admin();
        Directory.CreateDirectory(BackupsDirectory);
        string[] leftovers = ["ghostquill-20260101-000000.db.partial", "ghostquill-20260101-000000.db.partial-journal", "ghostquill-20260101-000000-2.db.partial-wal"];
        foreach (var name in leftovers)
        {
            await File.WriteAllTextAsync(Path.Join(BackupsDirectory, name), "killed mid-backup");
        }
        await File.WriteAllTextAsync(Path.Join(BackupsDirectory, "notes.partial"), "not ours");

        var backup = await BackupOk(admin);

        Assert.Equal([backup.Name, "notes.partial"], BackupsFolderEntries().Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_copy_that_fails_leaves_no_files_behind()
    {
        var (admin, _) = await _app.Admin();
        Service.CopyDatabase = CopyThen(partial =>
        {
            File.WriteAllText(partial + "-journal", "half a transaction");
            throw new SqliteException("disk I/O error", 10);
        });

        var response = await admin.PostAsync("/api/admin/backups", null);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("backup_failed", await response.ErrorCode());
        Assert.Empty(BackupsFolderEntries());
    }

    [Fact]
    public async Task A_backup_never_overwrites_a_file_that_appears_under_its_name()
    {
        var (admin, _) = await _app.Admin();
        Service.CopyDatabase = CopyThen(partial => File.WriteAllText(partial[..^".partial".Length], "someone else's file"));

        var response = await admin.PostAsync("/api/admin/backups", null);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("backup_failed", await response.ErrorCode());
        var left = Assert.Single(BackupsFolderEntries());
        Assert.Equal("someone else's file", await File.ReadAllTextAsync(Path.Join(BackupsDirectory, left)));
    }

    [Fact]
    public async Task A_busy_database_is_retried_until_the_timeout_then_reported()
    {
        var (admin, _) = await _app.Admin();
        var attempts = 0;
        Service.BusyTimeout = TimeSpan.FromMilliseconds(200);
        Service.CopyDatabase = (_, _) =>
        {
            Interlocked.Increment(ref attempts);
            throw new SqliteException("database is locked", 5);
        };

        var response = await admin.PostAsync("/api/admin/backups", null);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("backup_failed", await response.ErrorCode());
        Assert.True(attempts > 1, $"only {attempts} attempt(s)");
        Assert.Empty(BackupsFolderEntries());
    }

    [Fact]
    public async Task A_briefly_busy_database_still_gets_its_backup()
    {
        var (admin, _) = await _app.Admin();
        var attempts = 0;
        Service.CopyDatabase = (source, destination) =>
        {
            if (++attempts <= 2)
            {
                // SQLITE_BUSY_RECOVERY: an extended code whose primary code is SQLITE_BUSY.
                throw new SqliteException("database is locked", 5 | (1 << 8));
            }
            source.BackupDatabase(destination);
        };

        var backup = await BackupOk(admin);

        Assert.Equal(3, attempts);
        AssertIntactCopy(backup.Name, minUsers: 1, maxUsers: 1);
    }

    [Fact]
    public async Task A_locked_database_is_not_retried()
    {
        var (admin, _) = await _app.Admin();
        var attempts = 0;
        Service.CopyDatabase = (_, _) =>
        {
            attempts++;
            throw new SqliteException("database table is locked", 6);
        };

        var response = await admin.PostAsync("/api/admin/backups", null);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, attempts);
    }
}
