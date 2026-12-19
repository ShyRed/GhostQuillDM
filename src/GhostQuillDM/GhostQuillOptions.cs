namespace GhostQuillDM;

/// <summary>Server settings, bound from the "GhostQuill" configuration section.</summary>
public sealed class GhostQuillOptions
{
    public const string Section = "GhostQuill";

    /// <summary>Folder for the SQLite database and Data Protection keys. Relative paths resolve against the executable's folder.</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>PBKDF2-HMAC-SHA512 iterations for password hashes (OWASP: at least 210,000).</summary>
    public int PasswordIterations { get; set; } = 210_000;

    /// <summary>Requests per minute and client IP allowed on sign-in and registration.</summary>
    public int AuthRequestsPerMinute { get; set; } = 20;

    /// <summary>Optional folder to serve the web UI from instead of the embedded copy (for live UI editing during development).</summary>
    public string? WwwrootDirectory { get; set; }

    public string ResolveDataDirectory() =>
        Path.GetFullPath(Path.IsPathRooted(DataDirectory)
            ? DataDirectory
            : Path.Combine(AppContext.BaseDirectory, DataDirectory));
}
