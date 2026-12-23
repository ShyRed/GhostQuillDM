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

    /// <summary>Join requests (invite code attempts) per minute and signed-in user.</summary>
    public int JoinRequestsPerMinute { get; set; } = 10;

    /// <summary>
    /// Reverse proxies whose X-Forwarded-For/-Proto headers are trusted, as a comma-separated list of
    /// IP addresses and CIDR networks (e.g. "172.16.0.0/12" for a proxy container). Loopback is always trusted.
    /// </summary>
    public string? TrustedProxies { get; set; }

    /// <summary>Mark the session cookie Secure even on plain-HTTP requests (set when only HTTPS reaches users).</summary>
    public bool AlwaysSecureCookies { get; set; }

    /// <summary>How long a streaming LLM reply may stay silent before it counts as failed.</summary>
    public TimeSpan LlmIdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The longest a DM call (a DM turn or the campaign bible) may run once it has left its provider's queue before it ends as
    /// <c>timeout</c>, so a model that loops cannot hold an adventure for ever. Waiting in the queue does not count.
    /// </summary>
    public TimeSpan LlmCallTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long an LLM call that failed with HTTP 429 or 503 and no usable <c>Retry-After</c> (missing or unparseable) waits before its one
    /// automatic retry (ADR-0018): a
    /// busy or loading provider rarely recovers within milliseconds.
    /// </summary>
    public TimeSpan LlmRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest a DM turn waits, before its prompt is built, for actions of its round that are still being condensed (#23). After
    /// it, the DM reads those actions cut, as if condensing had failed.
    /// </summary>
    public TimeSpan CondenseWaitTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether the DM turn's prompt reads memory (#19: threads, round summaries, the scene, entity cards; ADR-0025), so that a DM turn waits for an
    /// Archivist pass still under way (ADR-0003, ADR-0021). On by default; off, the prompt is built without memory (as before #19) and a turn
    /// stops a pass whose call would hold it up instead of waiting.
    /// </summary>
    public bool DmTurnReadsMemory { get; set; } = true;

    /// <summary>
    /// The longest a DM turn waits, before its prompt is built, for an Archivist pass of its adventure that is still under way, once the prompt
    /// reads memory (<see cref="DmTurnReadsMemory"/>; #17, ADR-0003, ADR-0021). After it, the pass is stopped and set aside without counting as a
    /// try, it runs again after the turn, and the turn goes ahead with the memory as it is.
    /// </summary>
    public TimeSpan ArchivistWaitTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a failed "turn final" job (ADR-0017) waits before its first retry; each further retry waits twice as long as the one
    /// before.
    /// </summary>
    public TimeSpan TurnFinalRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a "turn final" job's background work (e.g. the Archivist's LLM call) may run without reporting before the job counts as
    /// failed and is tried again (ADR-0017); its late report is then ignored.
    /// </summary>
    public TimeSpan TurnFinalLeaseTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The shortest turn deadline a host may set (#12); the longest is 14 days. Five minutes by default: lower it only for tests and the
    /// smoke test, which need a deadline that passes in seconds.
    /// </summary>
    public TimeSpan TurnDeadlineMinimum { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How many times a "turn final" job is tried before it is given up and left failed for admins (ADR-0017).</summary>
    public int TurnFinalMaxAttempts { get; set; } = 8;

    /// <summary>
    /// How often call log entries older than the admin's retention are deleted (besides at startup and when the retention is changed).
    /// </summary>
    public TimeSpan CallLogPruneInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How much text (in bytes, about two per character) call log entries may hold while they wait to be written; while the database is
    /// that far behind, further entries are dropped.
    /// </summary>
    public long CallLogQueueBytes { get; set; } = 64L * 1024 * 1024;

    /// <summary>
    /// The most tokens a DM call (a DM turn, the opening or the campaign bible) asks the model for (<c>max_tokens</c>); never more than a quarter
    /// of the provider's context (<see cref="Turns.DmPrompts.ReplyReserve"/>). A campaign bible cut off by it gets one more call with up to four times
    /// as many (<see cref="Turns.DmPrompts.LargerReply"/>, #87).
    /// </summary>
    public int DmMaxTokens { get; set; } = 2048;

    /// <summary>
    /// How long a DM turn's retrieval waits for its query to be embedded (#24, ADR-0029) before it goes on without the embeddings, once the call
    /// has left the queue; the full-text search runs meanwhile, so a query embedded in time costs the turn next to nothing. A cold embedding
    /// model (LM Studio loads one on its first call, some 11 s) misses it, and the turn's retrieval is the full-text one.
    /// </summary>
    public TimeSpan EmbeddingQueryTimeout { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The longest one call that embeds memories in the background may run once it has left the queue (#24).</summary>
    public TimeSpan EmbeddingCallTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long the background embedding of memories (#24) waits between two calls while it has memories to embed: the bounded rate at which the
    /// memories of an adventure written before its provider had an embeddings endpoint are backfilled (16 a call).
    /// </summary>
    public TimeSpan EmbeddingBatchInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How often the background embedding of memories looks for memories without a vector, besides when it is told of new ones (#24).</summary>
    public TimeSpan EmbeddingSweepInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long the background embedding leaves a provider alone after one of its calls failed, unless the provider is saved (#24).</summary>
    public TimeSpan EmbeddingRetryDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often an idle adventure stream sends a keep-alive; each one also re-checks that the user may still follow the adventure.
    /// </summary>
    public TimeSpan FeedKeepAlive { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Adventure streams one user may hold open at once (all adventures and tabs together).</summary>
    public int MaxStreamsPerUser { get; set; } = 8;

    /// <summary>OOC chat messages per minute and user (all adventures together).</summary>
    public int OocMessagesPerMinute { get; set; } = 30;

    /// <summary>Actions submitted or edited per minute and user (all adventures together).</summary>
    public int ActionsPerMinute { get; set; } = 30;

    /// <summary>Optional folder to serve the web UI from instead of the embedded copy (for live UI editing during development).</summary>
    public string? WwwrootDirectory { get; set; }

    public string ResolveDataDirectory() =>
        Path.GetFullPath(Path.IsPathRooted(DataDirectory)
            ? DataDirectory
            : Path.Join(AppContext.BaseDirectory, DataDirectory));
}
