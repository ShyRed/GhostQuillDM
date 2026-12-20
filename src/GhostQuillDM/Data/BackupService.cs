using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Data;

/// <summary>One backup file in the backups folder; its time is the UTC time in its name.</summary>
public sealed record BackupInfo(string Name, long Size, DateTimeOffset CreatedAt);

public static class BackupErrors
{
    /// <summary>The backups folder could not be read or written (disk full, no permission, ...); the server log has the details.</summary>
    public const string Failed = "backup_failed";
}

/// <summary>
/// Takes backups of the live database with SQLite's online backup API into the <c>backups</c> folder of the data directory,
/// lists them and deletes them. The server keeps serving meanwhile, and each backup is consistent: SQLite copies the database
/// as it stood when the copy began (one read transaction under WAL).
/// File names come only from the server (<c>ghostquill-yyyyMMdd-HHmmss[-n].db</c>, UTC); a name from a client is only ever
/// compared with the files found in the folder, never turned into a path.
/// </summary>
public sealed partial class BackupService(Db db, IOptions<GhostQuillOptions> options, TimeProvider clock, ILogger<BackupService> logger)
{
    public enum DeleteResult { Done, NotFound, Failed }

    private const string StampFormat = "yyyyMMdd-HHmmss";
    private const string PartialSuffix = ".partial";
    private const int SqliteBusy = 5;

    private readonly string _directory = Path.Join(options.Value.ResolveDataDirectory(), "backups");

    // One backup at a time: a second "Backup now" waits for the first and then writes its own file.
    private readonly SemaphoreSlim _gate = new(1, 1);

    [GeneratedRegex(@"^ghostquill-(?<stamp>\d{8}-\d{6})(-(?<n>\d{1,9}))?\.db$", RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex NamePattern();

    /// <summary>What an unfinished backup leaves behind: the partial file and SQLite's journal, WAL and shared-memory files.</summary>
    [GeneratedRegex(@"^ghostquill-\d{8}-\d{6}(-\d{1,9})?\.db\.partial(-journal|-wal|-shm)?$", RegexOptions.CultureInvariant)]
    private static partial Regex PartialPattern();

    /// <summary>The copy itself; a seam so tests can make it fail.</summary>
    internal Action<SqliteConnection, SqliteConnection> CopyDatabase { get; set; } = (source, destination) => source.BackupDatabase(destination);

    /// <summary>How long a copy retries a busy database: as long as every other database call waits (<see cref="Db"/>).</summary>
    internal TimeSpan BusyTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Writes a new backup and returns it, or null when the disk refused (logged).</summary>
    public async Task<BackupInfo?> CreateAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        string? partial = null;
        try
        {
            Directory.CreateDirectory(_directory);
            // No backup is running while the gate is held, so any partial file is left over from a crash or a kill: remove it,
            // or it would take up disk space for ever without showing in the list.
            RemoveUnfinished();
            var target = NewTarget();
            partial = target.FullName + PartialSuffix;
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
            File.Move(partial, target.FullName);
            partial = null;
            return Read(new FileInfo(target.FullName))!.ToInfo();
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

    /// <summary>The backups, newest first by the time and number in their names, or null when the folder cannot be read (logged).</summary>
    public List<BackupInfo>? List()
    {
        try
        {
            return Files()
                .Select(Read)
                .OfType<Entry>()
                .OrderByDescending(e => e.Time)
                .ThenByDescending(e => e.Number)
                .Select(e => e.ToInfo())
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
    /// Copies the whole database in one step, inside one read transaction. The copy is synchronous: it holds a thread-pool thread
    /// (and keeps checkpoints from resetting the WAL) for as long as it runs, which is fine for a rare admin action.
    /// Under WAL a reader can briefly get SQLITE_BUSY while another connection writes or checkpoints; Microsoft.Data.Sqlite retries
    /// that for commands but not for the backup API, so it is retried here. A failed step leaves the destination as it was.
    /// </summary>
    private async Task CopyAsync(SqliteConnection source, SqliteConnection destination)
    {
        var deadline = clock.GetUtcNow() + BusyTimeout;
        while (true)
        {
            try
            {
                CopyDatabase(source, destination);
                return;
            }
            // The low byte is the primary result code, also when extended result codes are on.
            catch (SqliteException ex) when ((ex.SqliteErrorCode & 0xFF) == SqliteBusy && clock.GetUtcNow() < deadline)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20), clock);
            }
        }
    }

    /// <summary>The backup files: only names of the generated pattern, never a file being written.</summary>
    private IEnumerable<FileInfo> Files() =>
        Directory.Exists(_directory)
            ? new DirectoryInfo(_directory).EnumerateFiles("ghostquill-*.db").Where(f => NamePattern().IsMatch(f.Name))
            : [];

    /// <summary>A backup file with the UTC time and number (1 without a suffix) from its name.</summary>
    private sealed record Entry(FileInfo File, DateTimeOffset Time, int Number)
    {
        public BackupInfo ToInfo() => new(File.Name, File.Length, Time);
    }

    /// <summary>The time and number in a backup's name, or null if the name is not a valid backup name.</summary>
    private static Entry? Read(FileInfo file)
    {
        var match = NamePattern().Match(file.Name);
        if (!match.Success
            || !DateTimeOffset.TryParseExact(match.Groups["stamp"].Value, StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
        {
            return null;
        }
        return new Entry(file, time, match.Groups["n"].Success ? int.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture) : 1);
    }

    /// <summary>A path for now (UTC) that nothing in the folder has yet, neither a backup nor its partial file (nor a folder).</summary>
    private FileInfo NewTarget()
    {
        var stamp = clock.GetUtcNow().ToString(StampFormat, CultureInfo.InvariantCulture);
        for (var n = 1; ; n++)
        {
            var name = n == 1 ? $"ghostquill-{stamp}.db" : string.Create(CultureInfo.InvariantCulture, $"ghostquill-{stamp}-{n}.db");
            var path = Path.Join(_directory, name);
            if (!Path.Exists(path) && !Path.Exists(path + PartialSuffix))
            {
                return new FileInfo(path);
            }
        }
    }

    /// <summary>
    /// Removes the files of unfinished backups: call only while holding the gate, when none is being written. Best effort: a file
    /// that cannot be removed now is logged and tried again before the next backup.
    /// </summary>
    private void RemoveUnfinished()
    {
        try
        {
            foreach (var file in new DirectoryInfo(_directory).EnumerateFiles("ghostquill-*.db.partial*").Where(f => PartialPattern().IsMatch(f.Name)))
            {
                file.Delete();
                logger.LogWarning("Removed {File}, left over from a backup that did not finish.", file.Name);
            }
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Files of an unfinished backup in {Directory} could not be removed.", _directory);
        }
        catch (UnauthorizedAccessException ex)
        {
            logger.LogWarning(ex, "Files of an unfinished backup in {Directory} could not be removed.", _directory);
        }
    }

    /// <summary>Logs a failed backup and removes its unfinished files (the partial file and SQLite's files next to it).</summary>
    private void WriteFailed(Exception ex, string? partial)
    {
        logger.LogError(ex, "Writing a backup into {Directory} failed.", _directory);
        if (partial is not null)
        {
            RemoveUnfinished();
        }
    }
}
