using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Data;

/// <summary>One backup file in the backups folder.</summary>
public sealed record BackupInfo(string Name, long Size, DateTimeOffset CreatedAt);

public static class BackupErrors
{
    /// <summary>The backups folder could not be read or written (disk full, no permission, ...); the server log has the details.</summary>
    public const string Failed = "backup_failed";
}

/// <summary>
/// Takes backups of the live database with SQLite's online backup API into the <c>backups</c> folder of the data directory,
/// lists them and deletes them. The server keeps serving meanwhile: under WAL the copy reads one consistent snapshot.
/// File names come only from the server (<c>ghostquill-yyyyMMdd-HHmmss[-n].db</c>, UTC); a name from a client is only ever
/// compared with the files found in the folder, never turned into a path.
/// </summary>
public sealed partial class BackupService(Db db, IOptions<GhostQuillOptions> options, TimeProvider time, ILogger<BackupService> logger)
{
    public enum DeleteResult { Done, NotFound, Failed }

    private const string PartialSuffix = ".partial";
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    /// <summary>How long a backup retries a busy database: as long as every other database call waits (<see cref="Db"/>).</summary>
    private static readonly TimeSpan BusyTimeout = TimeSpan.FromSeconds(30);

    private readonly string _directory = Path.Join(options.Value.ResolveDataDirectory(), "backups");

    // One backup at a time: a second "Backup now" waits for the first and then writes its own file.
    private readonly SemaphoreSlim _gate = new(1, 1);

    [GeneratedRegex(@"^ghostquill-\d{8}-\d{6}(-\d+)?\.db$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>Writes a new backup and returns it, or null when the disk refused (logged).</summary>
    public async Task<BackupInfo?> CreateAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        string? partial = null;
        try
        {
            Directory.CreateDirectory(_directory);
            var target = NewTargetPath();
            partial = target + PartialSuffix;
            // Once started, the copy runs to the end even if the admin's request goes away, so no half-written file is left.
            await using (var source = await db.OpenAsync(CancellationToken.None))
            await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = partial,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString()))
            {
                destination.Open();
                await CopyAsync(source, destination);
                // A self-contained single file: no -wal file next to it once the connection closes.
                await using var journal = destination.Command("PRAGMA journal_mode = DELETE;");
                await journal.ExecuteNonQueryAsync(CancellationToken.None);
            }
            // The finished file appears under its final name only now; File.Move never overwrites an existing file.
            File.Move(partial, target);
            partial = null;
            return Describe(new FileInfo(target));
        }
        catch (IOException ex)
        {
            WriteFailed(ex, partial);
        }
        catch (UnauthorizedAccessException ex)
        {
            WriteFailed(ex, partial);
        }
        catch (SqliteException ex)
        {
            WriteFailed(ex, partial);
        }
        finally
        {
            _gate.Release();
        }
        return null;
    }

    /// <summary>The backups, newest first, or null when the folder cannot be read (logged).</summary>
    public List<BackupInfo>? List()
    {
        try
        {
            return Files()
                .Select(Describe)
                .OrderByDescending(b => b.CreatedAt)
                .ThenByDescending(b => b.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (IOException ex)
        {
            logger.LogError(ex, "Listing the backups in {Directory} failed.", _directory);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogError(ex, "Listing the backups in {Directory} failed.", _directory);
        }
        return null;
    }

    /// <summary>Deletes the backup with exactly this name; any other name, including any path, is simply not found.</summary>
    public DeleteResult Delete(string name)
    {
        try
        {
            var file = Files().FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
            if (file is null)
            {
                return DeleteResult.NotFound;
            }
            file.Delete();
            return DeleteResult.Done;
        }
        catch (IOException ex)
        {
            logger.LogError(ex, "Deleting a backup in {Directory} failed.", _directory);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogError(ex, "Deleting a backup in {Directory} failed.", _directory);
        }
        return DeleteResult.Failed;
    }

    /// <summary>
    /// Copies the whole database in one step, which reads one consistent snapshot. Under WAL a reader can briefly get SQLITE_BUSY
    /// while another connection writes or checkpoints; Microsoft.Data.Sqlite retries that for commands but not for the backup API,
    /// so it is retried here. A failed step leaves the destination as it was, so the next attempt starts clean.
    /// </summary>
    private async Task CopyAsync(SqliteConnection source, SqliteConnection destination)
    {
        var deadline = time.GetUtcNow() + BusyTimeout;
        while (true)
        {
            try
            {
                source.BackupDatabase(destination);
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is SqliteBusy or SqliteLocked && time.GetUtcNow() < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), time);
            }
        }
    }

    /// <summary>The finished backup files: only names of the generated pattern, never a file being written.</summary>
    private IEnumerable<FileInfo> Files() =>
        Directory.Exists(_directory)
            ? new DirectoryInfo(_directory).EnumerateFiles("ghostquill-*.db").Where(f => NamePattern().IsMatch(f.Name))
            : [];

    /// <summary>A file name for now (UTC) that neither a finished backup nor one being written has.</summary>
    private string NewTargetPath()
    {
        var stamp = time.GetUtcNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? $"ghostquill-{stamp}.db" : string.Create(CultureInfo.InvariantCulture, $"ghostquill-{stamp}-{n}.db");
            var path = Path.Join(_directory, name);
            if (!File.Exists(path) && !File.Exists(path + PartialSuffix))
            {
                return path;
            }
        }
    }

    private static BackupInfo Describe(FileInfo file) =>
        new(file.Name, file.Length, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));

    /// <summary>Logs a failed backup and removes its unfinished file, if one was started.</summary>
    private void WriteFailed(Exception ex, string? partial)
    {
        logger.LogError(ex, "Writing a backup into {Directory} failed.", _directory);
        if (partial is null)
        {
            return;
        }
        try
        {
            File.Delete(partial);
        }
        catch (IOException deleteError)
        {
            logger.LogWarning(deleteError, "The unfinished backup {Path} could not be removed.", partial);
        }
        catch (UnauthorizedAccessException deleteError)
        {
            logger.LogWarning(deleteError, "The unfinished backup {Path} could not be removed.", partial);
        }
    }
}
