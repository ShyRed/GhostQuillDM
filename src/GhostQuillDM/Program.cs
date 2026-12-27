using System.Text.Json;
using System.Threading.RateLimiting;
using GhostQuillDM;
using GhostQuillDM.Accounts;
using GhostQuillDM.Adventures;
using GhostQuillDM.Characters;
using GhostQuillDM.Data;
using GhostQuillDM.Diagnostics;
using GhostQuillDM.Export;
using GhostQuillDM.Feed;
using GhostQuillDM.Llm;
using GhostQuillDM.Memory;
using GhostQuillDM.Turns;
using GhostQuillDM.Web;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

// `GhostQuillDM --self-check` prints the platform checks as JSON and exits (used by CI against the AOT binary).
if (args.Contains("--self-check"))
{
    var report = SystemChecks.Run();
    Console.WriteLine(JsonSerializer.Serialize(report, AppJsonContext.Default.SystemReport));
    return report.AllPassed ? 0 : 1;
}

var builder = WebApplication.CreateSlimBuilder(args);
// The slim builder leaves out HTTPS endpoint configuration; add it back so Kestrel certificates can be configured.
builder.WebHost.UseKestrelHttpsConfiguration();

// appsettings.json next to the executable is the base layer, so the server can be started from any folder.
// Settings in the working folder, environment variables and arguments still override it.
builder.Configuration.Sources.Insert(0, new JsonConfigurationSource
{
    FileProvider = new PhysicalFileProvider(AppContext.BaseDirectory),
    Path = "appsettings.json",
    Optional = true,
});

builder.Services.Configure<GhostQuillOptions>(builder.Configuration.GetSection(GhostQuillOptions.Section));
var options = builder.Configuration.GetSection(GhostQuillOptions.Section).Get<GhostQuillOptions>() ?? new GhostQuillOptions();
var dataDirectory = options.ResolveDataDirectory();
Directory.CreateDirectory(dataDirectory);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default);
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(new Db(Path.Join(dataDirectory, "ghostquill.db")));
builder.Services.AddSingleton<UserStore>();
builder.Services.AddSingleton<AccountService>();
builder.Services.AddSingleton<ProviderStore>();
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<AdventureStore>();
builder.Services.AddSingleton<AdventureCommandQueue>();
builder.Services.AddSingleton<AdventureService>();
builder.Services.AddSingleton<FeedStore>();
builder.Services.AddSingleton<StoryStore>();
builder.Services.AddSingleton<ReadingPositionStore>();
builder.Services.AddSingleton<FeedHub>();
builder.Services.AddSingleton<FeedService>();
builder.Services.AddSingleton<CharacterStore>();
builder.Services.AddSingleton<CharacterService>();
builder.Services.AddSingleton(services => new LlmClient(LlmClient.CreateHttpClient(), options.LlmIdleTimeout, services.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(sp => new LlmJobQueue(sp.GetRequiredService<ProviderStore>().GetMaxParallelAsync));
builder.Services.AddSingleton<CallLog>();
builder.Services.AddSingleton<CallLogStore>();
builder.Services.AddSingleton<TokenCalibrationStore>();
builder.Services.AddHostedService<CallLogWriter>();
builder.Services.AddSingleton<CallLogPruner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CallLogPruner>());
builder.Services.AddSingleton<LlmGateway>();
builder.Services.AddSingleton<TurnStore>();
builder.Services.AddSingleton<TagExtractor>();
builder.Services.AddSingleton<IDice, CryptoDice>();
builder.Services.AddSingleton<DmWork>();
builder.Services.AddSingleton<OpeningRunner>();
builder.Services.AddSingleton<RoundStore>();
builder.Services.AddSingleton<TurnDeadlineStore>();
builder.Services.AddSingleton<TurnDeadlines>();
builder.Services.AddSingleton<ActionCondenser>();
builder.Services.AddSingleton<TurnRunner>();
// "Turn final" hooks (ADR-0017): #13's mechanics apply to the character sheets when a turn becomes final, and #17's Archivist turns the
// round into memories (ADR-0021).
builder.Services.AddSingleton<ITurnFinalHook, MechanicsHook>();
builder.Services.AddSingleton<MemoryStore>();
builder.Services.AddSingleton<EntityCardStore>();
builder.Services.AddSingleton<CardIndex>();
// #20's retrieval (ADR-0026); #24's optional embeddings come in through ISemanticRelevance (ADR-0029), which answers nothing for an adventure
// whose provider has no embeddings endpoint or no vectors yet. The embedder embeds memories in the background.
builder.Services.AddSingleton<MemoryVectorStore>();
builder.Services.AddSingleton<MemoryEmbedder>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MemoryEmbedder>());
builder.Services.AddSingleton<ISemanticRelevance, EmbeddingRelevance>();
builder.Services.AddSingleton<IMemoryRetrieval>(sp => new FtsMemoryRetrieval(sp.GetRequiredService<Db>(), sp.GetRequiredService<ILogger<FtsMemoryRetrieval>>(),
    sp.GetService<ISemanticRelevance>()));
builder.Services.AddSingleton<DmMemoryReader>();
builder.Services.AddSingleton<Archivist>();
builder.Services.AddSingleton<ITurnFinalHook>(sp => sp.GetRequiredService<Archivist>());
// #21's chapters: a chapter closes after the Archivist's job of its last round, and its summary and the synopsis are written then (ADR-0027).
builder.Services.AddSingleton<ChapterStore>();
builder.Services.AddSingleton<ChapterService>();
builder.Services.AddSingleton<CodexStore>();
builder.Services.AddSingleton<CodexService>();
// #26's export (ADR-0031): the Markdown story and the JSON data of one adventure, read in one snapshot.
builder.Services.AddSingleton<ExportStore>();
builder.Services.AddSingleton<ExportService>();
builder.Services.AddSingleton<ITurnFinalHook, ChapterHook>();
builder.Services.AddSingleton<TurnFinalHooks>();
builder.Services.AddSingleton<TurnFinality>();
builder.Services.AddSingleton<PlayService>();
builder.Services.AddSingleton<IRoundStarter>(sp => sp.GetRequiredService<PlayService>());
builder.Services.AddSingleton<LifecycleService>();
builder.Services.AddSingleton<BackupService>();

builder.Services.AddDataProtection()
    .SetApplicationName("GhostQuillDM")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Join(dataDirectory, "keys")));

builder.Services.AddGhostQuillAuth(options.AlwaysSecureCookies);

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // An error code like every other refusal, so the browser can say why.
    o.OnRejected = (context, ct) => new ValueTask(context.HttpContext.Response.WriteAsJsonAsync(
        new ApiError(ErrorCodes.TooManyRequests), AppJsonContext.Default.ApiError, cancellationToken: ct));
    o.AddPolicy(AccountEndpoints.AuthRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = options.AuthRequestsPerMinute,
            Window = TimeSpan.FromMinutes(1),
        }));
    o.AddJoinRateLimit(options.JoinRequestsPerMinute);
    o.AddOocRateLimit(options.OocMessagesPerMinute);
    o.AddActionRateLimit(options.ActionsPerMinute);
});

builder.Services.Configure<ForwardedHeadersOptions>(o => ProxySetup.Configure(o, options.TrustedProxies));

var app = builder.Build();

Migrator.Migrate(app.Services.GetRequiredService<Db>());
// The memory index of adventures that are gone or finished goes (#20, ADR-0028): left behind by a crash, or built again since.
await MemoryIndex.DropUnusedAsync(app.Services.GetRequiredService<Db>());
// Character names are unique per adventure since #13, compared as the server compares them (any script's case); SQL could not do that.
var renamedCharacters = await app.Services.GetRequiredService<CharacterStore>().RepairDuplicateNamesAsync();
if (renamedCharacters > 0)
{
    app.Logger.LogWarning("{Count} character(s) shared a name within their adventure and were renamed with a number.", renamedCharacters);
}
if (await app.Services.GetRequiredService<UserStore>().CountAsync() == 0)
{
    app.Logger.LogWarning("No users yet: the first person to register becomes the admin. Register before exposing this server.");
}
// Background work (a campaign bible or DM turn being generated) died with the previous process: record it, so nothing waits forever.
var interrupted = await app.Services.GetRequiredService<TurnStore>().RecoverInterruptedAsync(TimeProvider.System.GetUtcNow());
if (interrupted > 0)
{
    app.Logger.LogWarning("{Count} DM call(s) were interrupted by the last shutdown and are recorded as failed.", interrupted);
}

var (uncondensed, recondensing, unneeded) = await app.Services.GetRequiredService<PlayService>().RecoverCondensingAsync();
if (uncondensed + recondensing + unneeded > 0)
{
    app.Logger.LogWarning(
        "{Count} action(s) were still being condensed at the last shutdown: {Resumed} are condensed again, {Unneeded} no longer need it, {Failed} recorded as failed.",
        uncondensed + recondensing + unneeded, recondensing, unneeded, uncondensed);
}

// "Turn final" jobs still open at the last shutdown (ADR-0017) are resumed in the background; no hook runs before the server is up.
var resumedFinals = await app.Services.GetRequiredService<TurnFinality>().ResumeAsync();
if (resumedFinals > 0)
{
    app.Logger.LogInformation("Turn final jobs of {Count} adventure(s) are resumed.", resumedFinals);
}

// Turn deadlines (#12) live in the database; their timers are set again, and a deadline that passed while the server was down starts its turn now.
var turnDeadlines = app.Services.GetRequiredService<TurnDeadlines>();
if (options.TurnDeadlineMinimum < TimeSpan.FromMinutes(5))
{
    app.Logger.LogWarning("GhostQuill:TurnDeadlineMinimum is {Minimum}, below 5 minutes: hosts may set very short turn deadlines. Lower it only for tests.",
        TurnDeadlines.Minimum(options));
}
var deadlines = await turnDeadlines.ResumeAsync();
if (deadlines > 0)
{
    app.Logger.LogInformation("Turn deadlines of {Count} adventure(s) are scheduled.", deadlines);
}
// Once the server begins to stop, no deadline starts a turn: it could not be written, and the deadline fires again after the restart.
app.Lifetime.ApplicationStopping.Register(turnDeadlines.Stop);

// Open adventure streams would hold up a graceful shutdown; end them, and clients reconnect with Last-Event-ID after the restart.
var feedHub = app.Services.GetRequiredService<FeedHub>();
app.Lifetime.ApplicationStopping.Register(feedHub.CloseAll);

app.UseForwardedHeaders();
app.UseSecurityHeaders();
app.UseCrossOriginGuard();
app.UseWebUi(app.Services.GetRequiredService<IOptions<GhostQuillOptions>>().Value);
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapDiagnosticsEndpoints();
app.MapAccountEndpoints();
app.MapProviderEndpoints();
app.MapCallLogEndpoints();
app.MapAdventureEndpoints();
app.MapFeedEndpoints();
app.MapCharacterEndpoints();
app.MapTurnEndpoints();
app.MapBackupEndpoints();
app.MapMemoryEndpoints();
app.MapCodexEndpoints();
app.MapExportEndpoints();
app.MapTurnFinalJobEndpoints();

app.Run();
return 0;

/// <summary>Entry point marker, used by integration tests.</summary>
public partial class Program;
