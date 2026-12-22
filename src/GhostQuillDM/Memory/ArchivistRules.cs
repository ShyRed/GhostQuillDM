using System.Globalization;
using System.Text;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Memory;

/// <summary>An open thread as the Archivist sees it: its number (id), title and newest note.</summary>
public sealed record OpenThread(long Id, string Title, string Note);

/// <summary>A validated fact: cleaned text, importance, visibility and entity names (distinct, in order).</summary>
public sealed record ValidFact(string Text, int Importance, string Visibility, IReadOnlyList<string> Entities);

/// <summary>
/// A validated thread change: <see cref="Change"/> (open, update, resolve) of the open thread <see cref="ThreadId"/>, or of the thread opened by
/// the <see cref="OpenedBy"/>th operation of the same result; <see cref="Title"/> is the new thread's title (open only).
/// </summary>
public sealed record ValidThreadChange(string Change, long? ThreadId, int? OpenedBy, string Title, string Note);

/// <summary>
/// What of an Archivist reply may be stored: the summary (null if it was invalid), the valid facts, thread changes and card operations, the
/// scene flag, and the codes of the operations that were dropped (logged, never with their text). <see cref="CardRequest"/> keeps the card
/// operations as the reply gave them: they are checked again against the cards when the result is stored (<see cref="MemoryStore.ApplyAsync"/>).
/// <see cref="Withheld"/>: the texts the secret guard made DM-only (<see cref="GuardedReply.Texts"/>).
/// </summary>
public sealed record ArchivistResult(string? Summary, int SummaryImportance, IReadOnlyList<ValidFact> Facts, IReadOnlyList<ValidThreadChange> ThreadChanges,
    bool SceneEnded, IReadOnlyList<string> Dropped, CardChanges Cards, CardRequest CardRequest)
{
    public IReadOnlyList<string> Withheld { get; init; } = [];

    /// <summary>
    /// Nothing valid to store: the job fails and the outbox tries it again. A reply the secret guard withheld something from is not empty, but a round
    /// with nothing public to say.
    /// </summary>
    public bool IsEmpty => Summary is null && Facts.Count == 0 && ThreadChanges.Count == 0 && Cards.Valid.Count == 0
        && !Dropped.Any(d => d is ArchivistDrops.SummarySecret or ArchivistDrops.FactSecret or ArchivistDrops.CardSecret);
}

/// <summary>The codes of operations the server refuses in an Archivist reply (logged, and counted with the round).</summary>
public static class ArchivistDrops
{
    public const string SummaryEmpty = "summary_empty";
    public const string SummaryTooLong = "summary_too_long";
    public const string SummaryImportance = "summary_importance";
    public const string FactEmpty = "fact_empty";
    public const string FactTooLong = "fact_too_long";
    public const string FactImportance = "fact_importance";
    public const string FactVisibility = "fact_visibility";
    public const string FactDuplicate = "fact_duplicate";
    public const string FactEntity = "fact_entity";
    public const string ThreadOp = "thread_op";
    public const string ThreadTitle = "thread_title";
    public const string ThreadNote = "thread_note";
    public const string ThreadUnknown = "thread_unknown";
    public const string ThreadExists = "thread_exists";
    public const string TooMany = "too_many";
    public const string CardName = "card_name";
    public const string CardKind = "card_kind";
    public const string CardVisibility = "card_visibility";
    public const string CardDescription = "card_description";
    public const string CardAlias = "card_alias";
    public const string CardField = "card_field";
    public const string CardExists = "card_exists";
    public const string CardCharacter = "card_character";
    public const string CardUnknown = "card_unknown";
    public const string CardPinned = "card_pinned";
    public const string CardNote = "card_note";
    public const string CardRetired = "card_retired";
    public const string CardUnchanged = "card_unchanged";

    /// <summary>Public text that repeated a secret (<see cref="SecretGuard"/>): sentences left out of the round summary, facts and card texts, kept as DM-only memory.</summary>
    public const string SummarySecret = "summary_secret";
    public const string FactSecret = "fact_secret";
    public const string CardSecret = "card_secret";

    /// <summary>
    /// Whether a dropped operation counts as invalid with its round: all do but <see cref="CardUnchanged"/>, an update that would change nothing
    /// (models often restate a value), which is only logged.
    /// </summary>
    public static bool Counts(string code) => code != CardUnchanged;
}

/// <summary>
/// The server's validation of an Archivist reply (spec §6, ADR-0021): every operation is checked before anything is applied, invalid ones are
/// dropped and the rest is kept. The JSON chat checks only the reply's shape (<see cref="ArchivistSchema.Shape"/>: types, properties), so the
/// bounds are checked here, per operation: importance 1–10, visibility, at most 12 facts, 8 entities per fact and 8 thread changes, and the
/// thread operations; and what no schema can say: lengths, no duplicate facts, a note for every update or resolve, and that an update or resolve
/// names a thread that is open (by its number, "#2", or its title). Texts are cleaned: control and bidirectional override characters go, and double square brackets
/// become look-alikes (⟦ ⟧), so a memory can never carry a mechanical tag back into a prompt (ADR-0019).
/// </summary>
public static class ArchivistRules
{
    /// <summary>The longest round summary, in code points: a few sentences.</summary>
    public const int SummaryMax = 1500;

    /// <summary>The longest fact, in code points.</summary>
    public const int FactMax = 400;

    /// <summary>The longest thread title, in code points.</summary>
    public const int TitleMax = 120;

    /// <summary>The longest thread note, in code points.</summary>
    public const int NoteMax = 400;

    /// <summary>The longest entity name, in code points (as long as a character name may be).</summary>
    public const int EntityMax = 60;

    /// <summary>
    /// Validates <paramref name="reply"/> against the open threads and, for its card operations (<see cref="CardRules"/>), the cards and player
    /// characters of its round (<paramref name="cards"/>).
    /// </summary>
    public static ArchivistResult Validate(ArchivistReply reply, IReadOnlyList<OpenThread> open, CardContext cards) =>
        Validate(new GuardedReply(reply, [], null, []), open, cards);

    /// <summary>Validates a guarded reply (<see cref="SecretGuard"/>): what the guard kept comes on top of the reply's own operations.</summary>
    public static ArchivistResult Validate(GuardedReply guarded, IReadOnlyList<OpenThread> open, CardContext cards)
    {
        var reply = guarded.Reply;
        var dropped = new List<string>();
        var summary = Clean(reply.RoundSummary, multiline: true);
        var summaryImportance = (int)Math.Clamp(reply.SummaryImportance, 0, 11);
        if (summary.Length == 0)
        {
            dropped.Add(ArchivistDrops.SummaryEmpty);
        }
        else if (DmPrompts.Length(summary) > SummaryMax)
        {
            dropped.Add(ArchivistDrops.SummaryTooLong);
        }
        else if (summaryImportance is < 1 or > 10)
        {
            dropped.Add(ArchivistDrops.SummaryImportance);
        }
        var keepSummary = dropped.Count == 0;
        var facts = ValidateFacts(reply.Facts, dropped);
        if (guarded.Kept is { } kept)
        {
            facts.Add(kept);
        }
        var changes = ValidateThreads(reply.ThreadChanges, open, dropped);
        var request = new CardRequest(reply.NewCards, reply.CardUpdates, reply.CardNotes, reply.RetiredCards) { Kept = guarded.KeptOnCards };
        var cardChanges = CardRules.Validate(request, cards);
        dropped.AddRange(cardChanges.Dropped);
        return new ArchivistResult(keepSummary ? summary : null, summaryImportance, facts, changes, reply.SceneEnded, [.. guarded.Withheld, .. dropped],
            cardChanges, request)
        {
            Withheld = guarded.Texts,
        };
    }

    private static List<ValidFact> ValidateFacts(List<ArchivistFact> facts, List<string> dropped)
    {
        var valid = new List<ValidFact>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (fact, index) in facts.Select((f, i) => (f, i)))
        {
            if (index >= ArchivistSchema.MaxFacts)
            {
                dropped.Add(ArchivistDrops.TooMany);
                continue;
            }
            if (Fact(fact, seen) is { } error)
            {
                dropped.Add(error);
                continue;
            }
            valid.Add(new ValidFact(Clean(fact.Text, multiline: false), (int)fact.Importance, fact.Visibility, Entities(fact.Entities)));
        }
        return valid;
    }

    /// <summary>Why a fact is refused, or null (then its normalised text joins <paramref name="seen"/>).</summary>
    private static string? Fact(ArchivistFact fact, HashSet<string> seen)
    {
        if (Clean(fact.Text, multiline: false) is not { Length: > 0 } text)
        {
            return ArchivistDrops.FactEmpty;
        }
        if (DmPrompts.Length(text) > FactMax)
        {
            return ArchivistDrops.FactTooLong;
        }
        if (fact.Importance is < 1 or > 10)
        {
            return ArchivistDrops.FactImportance;
        }
        if (fact.Visibility is not (ArchivistSchema.Public or ArchivistSchema.DmOnly))
        {
            return ArchivistDrops.FactVisibility;
        }
        if (fact.Entities.Count > ArchivistSchema.MaxEntities || fact.Entities.Exists(e => DmPrompts.Length(Clean(e, multiline: false)) > EntityMax))
        {
            return ArchivistDrops.FactEntity;
        }
        return seen.Add(Normalized(text)) ? null : ArchivistDrops.FactDuplicate;
    }

    /// <summary>A fact's entity names: cleaned, empty ones left out, each once (ignoring case), in order.</summary>
    private static List<string> Entities(List<string> names)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return [.. names.Select(n => Clean(n, multiline: false)).Where(n => n.Length > 0 && seen.Add(n))];
    }

    /// <summary>A thread open while a reply's changes apply: an open thread (<see cref="Id"/>), or one the reply's <see cref="OpenedBy"/>th change opened.</summary>
    private readonly record struct ThreadState(long? Id, int? OpenedBy, string Title);

    private static List<ValidThreadChange> ValidateThreads(List<ArchivistThreadChange> changes, IReadOnlyList<OpenThread> open, List<string> dropped)
    {
        // The threads open as the changes apply one after another: the open threads, and those this result opens (by their operation's index).
        var state = open.Select(t => new ThreadState(t.Id, null, t.Title)).ToList();
        var valid = new List<ValidThreadChange>();
        foreach (var (change, index) in changes.Select((c, i) => (c, i)))
        {
            if (index >= ArchivistSchema.MaxThreadChanges)
            {
                dropped.Add(ArchivistDrops.TooMany);
                continue;
            }
            if (change.Op is not (ArchivistSchema.Open or ArchivistSchema.Update or ArchivistSchema.Resolve))
            {
                dropped.Add(ArchivistDrops.ThreadOp);
                continue;
            }
            var note = Clean(change.Note, multiline: false);
            if (DmPrompts.Length(note) > NoteMax || (note.Length == 0 && change.Op != ArchivistSchema.Open))
            {
                dropped.Add(ArchivistDrops.ThreadNote);
                continue;
            }
            var named = Clean(change.Thread, multiline: false);
            if (change.Op == ArchivistSchema.Open)
            {
                if (named.Length == 0 || DmPrompts.Length(named) > TitleMax)
                {
                    dropped.Add(ArchivistDrops.ThreadTitle);
                    continue;
                }
                if (state.Exists(t => SameTitle(t.Title, named)))
                {
                    dropped.Add(ArchivistDrops.ThreadExists);
                    continue;
                }
                state.Add(new ThreadState(null, valid.Count, named));
                valid.Add(new ValidThreadChange(ArchivistSchema.Open, null, null, named, note));
                continue;
            }
            var found = Find(state, named);
            if (found < 0)
            {
                dropped.Add(ArchivistDrops.ThreadUnknown);
                continue;
            }
            var thread = state[found];
            valid.Add(new ValidThreadChange(change.Op, thread.Id, thread.OpenedBy, thread.Title, note));
            if (change.Op == ArchivistSchema.Resolve)
            {
                state.RemoveAt(found);
            }
        }
        return valid;
    }

    /// <summary>
    /// The open thread a change names: by its number written with <c>#</c> ("#2", "#2 The heir"), else by its title ignoring case; -1 if none is
    /// open. Only the <c>#</c> form is a number, so a title that starts with digits ("7 Keys of Dawn") is never read as one.
    /// </summary>
    private static int Find(List<ThreadState> state, string named)
    {
        var digits = named.StartsWith('#') ? new string([.. named[1..].TrimStart().TakeWhile(char.IsAsciiDigit)]) : "";
        if (digits.Length > 0 && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            var byId = state.FindIndex(t => t.Id == id);
            if (byId >= 0)
            {
                return byId;
            }
        }
        return state.FindIndex(t => SameTitle(t.Title, named));
    }

    private static bool SameTitle(string a, string b) => string.Equals(Normalized(a), Normalized(b), StringComparison.Ordinal);

    /// <summary>A text for comparing: trimmed, inner whitespace collapsed, lower case (any script).</summary>
    private static string Normalized(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>
    /// Model text as it is stored: without control characters (line breaks kept where <paramref name="multiline"/>, else spaces), without
    /// bidirectional override and isolate characters, with double square brackets as look-alikes, trimmed.
    /// </summary>
    internal static string Clean(string text, bool multiline)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }
            if (c == '\n' && multiline)
            {
                builder.Append(c);
            }
            else if (char.IsControl(c))
            {
                builder.Append(' ');
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString().Replace("[[", "⟦", StringComparison.Ordinal).Replace("]]", "⟧", StringComparison.Ordinal).Trim();
    }
}
