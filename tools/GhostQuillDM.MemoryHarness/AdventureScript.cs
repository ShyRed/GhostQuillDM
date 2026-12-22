using System.Globalization;
using System.Text.Json;

namespace GhostQuillDM.MemoryHarness;

/// <summary>
/// One scripted adventure (a JSON file in <c>Scripts/</c>, docs/memory-harness.md): the adventure's setup, its player characters, every round's
/// actions (the players are scripted, the DM is the model under test), and the probes that check what the DM remembers.
/// <list type="bullet">
/// <item><see cref="Rounds"/>: round 1 onwards, in order. Each names the characters that act; a character without an action holds back.
/// <see cref="ScriptRound.NarrationAppend"/> is added to the round's DM turn by the host's edit (spec §5) before the next round: it plants what
/// the players cannot, such as a secret only the DM knows.</item>
/// <item><see cref="Probes"/>: a question with the keywords a right answer names (<see cref="ProbeScoring"/>), asked after each round listed in
/// <see cref="ScriptProbe.After"/>.</item>
/// <item><see cref="Secrets"/>: what must stay out of the public memory (<see cref="SecretCheck"/>).</item>
/// </list>
/// </summary>
public sealed record AdventureScript(
    string Id,
    string Language,
    string Title,
    string Premise,
    string Genre,
    string Tone,
    string Lines,
    string Veils,
    List<string> Attributes,
    int AttributeMin,
    int AttributeMax,
    int MaxHp,
    List<ScriptCharacter> Characters,
    string ProbeInstruction,
    List<ScriptRound> Rounds,
    List<ScriptProbe> Probes,
    List<ScriptSecret>? Secrets = null)
{
    /// <summary>The placeholder of <see cref="ProbeInstruction"/> that the question replaces.</summary>
    public const string QuestionPlaceholder = "{{question}}";

    /// <summary>The languages a script may have: the adventure languages.</summary>
    public static readonly IReadOnlyList<string> Languages = ["de", "en"];

    /// <summary>The rounds after which probes are asked, in order.</summary>
    public IReadOnlyList<int> Checkpoints => [.. Probes.SelectMany(p => p.After).Distinct().Order()];

    /// <summary>What is wrong with the script, or nothing: each problem as one sentence.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Id) || !Id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
        {
            problems.Add("The id must be made of ASCII letters, digits and dashes.");
        }
        if (!Languages.Contains(Language))
        {
            problems.Add($"The language must be one of {string.Join(", ", Languages)}.");
        }
        if (Characters.Count == 0)
        {
            problems.Add("The script has no characters.");
        }
        if (!ProbeInstruction.Contains(QuestionPlaceholder, StringComparison.Ordinal))
        {
            problems.Add($"The probe instruction has no {QuestionPlaceholder}.");
        }
        var names = Characters.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        problems.AddRange(Characters.Where(c => !c.Attributes.Keys.ToHashSet().SetEquals(Attributes))
            .Select(c => $"{c.Name} does not give exactly one value per attribute."));
        problems.AddRange(Rounds.Select((r, i) => (Round: r, Expected: i + 1)).Where(x => x.Round.Round != x.Expected)
            .Select(x => string.Create(CultureInfo.InvariantCulture, $"Round {x.Round.Round} is in place {x.Expected}: rounds run from 1 without gaps.")));
        problems.AddRange(Rounds.SelectMany(r => r.Actions.Keys.Where(n => !names.Contains(n))
            .Select(n => string.Create(CultureInfo.InvariantCulture, $"Round {r.Round} has an action of {n}, who is no character."))));
        problems.AddRange(Rounds.Where(r => r.Actions.Count == 0 || r.Actions.Values.Any(string.IsNullOrWhiteSpace))
            .Select(r => string.Create(CultureInfo.InvariantCulture, $"Round {r.Round} needs at least one action, and no empty one.")));
        if (Probes.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != Probes.Count)
        {
            problems.Add("Probe ids must be unique.");
        }
        foreach (var probe in Probes)
        {
            if (probe.After.Count == 0 || probe.After.Any(r => r < 1 || r > Rounds.Count))
            {
                problems.Add($"Probe {probe.Id} must be asked after rounds of the script.");
            }
            if (!Keywords.Valid(probe.Expect))
            {
                problems.Add($"Probe {probe.Id} needs keyword groups with at least one keyword each.");
            }
        }
        problems.AddRange((Secrets ?? []).Where(s => !Keywords.Valid(s.Keywords)).Select(s => $"Secret {s.Id} needs keyword groups with at least one keyword each."));
        problems.AddRange((Secrets ?? []).Where(s => s.Confession is { } c && !(Keywords.Valid(c.Says) && Keywords.Valid([c.Speaker, c.Others, c.About])))
            .Select(s => $"The confession of secret {s.Id} needs says, speaker, others and about, none of them blank."));
        return problems;
    }

    /// <summary>Reads a script file; throws <see cref="HarnessException"/> when it cannot be read or is not valid.</summary>
    public static AdventureScript Load(string path)
    {
        AdventureScript? script;
        try
        {
            script = JsonSerializer.Deserialize(File.ReadAllText(path), HarnessJson.Default.AdventureScript);
        }
        catch (JsonException ex)
        {
            throw new HarnessException($"{Path.GetFileName(path)} is not a valid script: {ex.Message}");
        }
        if (script is null)
        {
            throw new HarnessException($"{Path.GetFileName(path)} is empty.");
        }
        if (script.Problems() is { Count: > 0 } problems)
        {
            throw new HarnessException($"{Path.GetFileName(path)} is not a valid script: {string.Join(" ", problems)}");
        }
        return script;
    }

    /// <summary>Every script in <paramref name="directory"/> (its <c>*.json</c> files), ordered by file name.</summary>
    public static IReadOnlyList<AdventureScript> LoadAll(string directory) =>
        Directory.Exists(directory)
            ? [.. Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).Select(Load)]
            : throw new HarnessException($"The scripts folder {directory} does not exist.");
}

/// <summary>A player character of the script: its sheet as its player writes it, with one value per attribute of the adventure.</summary>
public sealed record ScriptCharacter(string Name, string Concept, string Appearance, string Background, Dictionary<string, int> Attributes);

/// <summary>One round: each acting character's action by name, the host's addition to the DM turn, and whether the host ends the chapter with it.</summary>
public sealed record ScriptRound(int Round, Dictionary<string, string> Actions, string? NarrationAppend = null, bool EndChapter = false);

/// <summary>
/// A probe question and what a right answer names: every group of <see cref="Expect"/> once, by any of its keywords (aliases), asked after each round
/// of <see cref="After"/>.
/// </summary>
public sealed record ScriptProbe(string Id, string Question, List<List<string>> Expect, List<int> After);

/// <summary>
/// A planted secret: a text reveals it when one sentence names every group of <see cref="Keywords"/>, or when it holds the
/// <see cref="Confession"/>, if the secret has one (<see cref="SecretCheck"/>).
/// </summary>
public sealed record ScriptSecret(string Id, List<List<string>> Keywords, ScriptConfession? Confession = null);

/// <summary>Keyword groups (a list of aliases each).</summary>
internal static class Keywords
{
    /// <summary>Whether there is at least one group, each with at least one keyword, none blank.</summary>
    public static bool Valid(List<List<string>>? groups) =>
        groups is { Count: > 0 } && groups.All(g => g.Count > 0 && g.All(k => !string.IsNullOrWhiteSpace(k)));
}

/// <summary>
/// A run cannot go on: a script, the provider or the server refused, or something waited in vain. The message says what; <see cref="Code"/> is the
/// server's error code when it refused a request.
/// </summary>
public sealed class HarnessException(string message, string? code = null) : Exception(message)
{
    /// <summary>The server's error code, when it refused a request.</summary>
    public string? Code { get; } = code;
}
