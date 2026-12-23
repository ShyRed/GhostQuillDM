using System.Text.Json.Serialization;

namespace GhostQuillDM.Adventures;

/// <summary>
/// One changed setting: the value the host saw (<see cref="From"/>) and the new one. Both must be sent, a null as null: a client that drops
/// one is told (400) instead of clearing a setting by accident.
/// </summary>
public sealed record SettingChange<T>([property: JsonRequired] T? From, [property: JsonRequired] T? To);

/// <summary>
/// The settings the host changes in Setup (<c>PATCH /api/adventures/{id}</c>, ADR-0033); one left out stays as it is. A name that is not a
/// setting is malformed (400), so a misspelt one is never dropped silently.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AdventureSettingsChanges(
    SettingChange<string>? Title = null,
    SettingChange<string>? Premise = null,
    SettingChange<string>? Genre = null,
    SettingChange<string>? Tone = null,
    SettingChange<string>? Lines = null,
    SettingChange<string>? Veils = null,
    SettingChange<long?>? ProviderId = null,
    SettingChange<string>? DeathMode = null,
    SettingChange<List<string>>? Attributes = null,
    SettingChange<int?>? AttributeMin = null,
    SettingChange<int?>? AttributeMax = null,
    SettingChange<int?>? MaxPlayers = null,
    SettingChange<int?>? MaxHp = null)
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

        T? Take<T>(string name, SettingChange<T>? change, T? now, Func<T?, T?, bool> same)
        {
            if (change is null)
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
