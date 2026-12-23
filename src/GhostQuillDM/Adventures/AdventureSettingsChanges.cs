using System.Text.Json.Serialization;

namespace GhostQuillDM.Adventures;

/// <summary>
/// One changed setting: the value the host saw (<see cref="From"/>) and the new one. Both must be sent, a null as null: a client that drops
/// one is told (400) instead of clearing a setting by accident. A struct, so that a plain null in place of a change is malformed as well (400)
/// and cannot be taken for a setting left out, which is <c>default</c>. The constructor is named because the serializer would otherwise take
/// a struct's empty one, which marks nothing as sent.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
[method: JsonConstructor]
public readonly record struct SettingChange<T>([property: JsonRequired] T? From, [property: JsonRequired] T? To)
{
    /// <summary>False for a setting the request leaves out.</summary>
    internal bool IsSent { get; } = true;
}

/// <summary>
/// The settings the host changes in Setup (<c>PATCH /api/adventures/{id}</c>, ADR-0033); one left out stays as it is. A name that is not a
/// setting is malformed (400), so a misspelt one is never dropped silently.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AdventureSettingsChanges(
    SettingChange<string> Title = default,
    SettingChange<string> Premise = default,
    SettingChange<string> Genre = default,
    SettingChange<string> Tone = default,
    SettingChange<string> Lines = default,
    SettingChange<string> Veils = default,
    SettingChange<long?> ProviderId = default,
    SettingChange<string> DeathMode = default,
    SettingChange<List<string>> Attributes = default,
    SettingChange<int?> AttributeMin = default,
    SettingChange<int?> AttributeMax = default,
    SettingChange<int?> MaxPlayers = default,
    SettingChange<int?> MaxHp = default)
{
    /// <summary>
    /// The settings with these changes made, still to be checked (<see cref="AdventureRules.Check"/>), and the names of those somebody else
    /// changed since the host saw them. A setting that already has the new value is no conflict: both want the same, or a request is repeated.
    /// </summary>
    public (List<string> Conflicts, AdventureSettingsInput Settings) ApplyTo(AdventureSettings current)
    {
        var conflicts = new List<string>();
        var settings = new AdventureSettingsInput(
            Title: Take("title", Title, current.Title, SameText),
            Premise: Take("premise", Premise, current.Premise, SameText),
            Genre: Take("genre", Genre, current.Genre, SameText),
            Tone: Take("tone", Tone, current.Tone, SameText),
            Lines: Take("lines", Lines, current.Lines, SameText),
            Veils: Take("veils", Veils, current.Veils, SameText),
            ProviderId: Take("providerId", ProviderId, current.ProviderId, SameValue),
            DeathMode: Take("deathMode", DeathMode, current.DeathMode.ToDb(), SameText),
            Attributes: Take("attributes", Attributes, [.. current.Attributes], SameList),
            AttributeMin: Take("attributeMin", AttributeMin, current.AttributeMin, SameValue),
            AttributeMax: Take("attributeMax", AttributeMax, current.AttributeMax, SameValue),
            MaxPlayers: Take("maxPlayers", MaxPlayers, current.MaxPlayers, SameValue),
            MaxHp: Take("maxHp", MaxHp, current.MaxHp, SameValue));
        return (conflicts, settings);

        T? Take<T>(string name, SettingChange<T> change, T? now, Func<T?, T?, bool> same)
        {
            if (!change.IsSent)
            {
                return now;
            }
            if (!same(change.From, now) && !same(change.To, now))
            {
                conflicts.Add(name);
            }
            return change.To;
        }
    }

    private static bool SameValue<T>(T? a, T? b) => EqualityComparer<T?>.Default.Equals(a, b);

    /// <summary>Compares texts as they are stored (trimmed); a browser may write a line break differently than the server.</summary>
    private static bool SameText(string? a, string? b) => Comparable(a) == Comparable(b);

    private static bool SameList(List<string>? a, List<string>? b) => (a ?? []).Select(Comparable).SequenceEqual((b ?? []).Select(Comparable));

    private static string Comparable(string? text) => (text ?? string.Empty).Trim().ReplaceLineEndings("\n");
}
