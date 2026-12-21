using GhostQuillDM.Characters;

namespace GhostQuillDM.Turns;

/// <summary>
/// One change to the cast that a DM turn is told about (#14, ADR-0022): <see cref="Kind"/> is one of <see cref="CastChanges"/>' kinds, each with
/// its prompt template (<c>cast-…</c>); <see cref="Name"/> is the character's name (player-written, neutralised when rendered).
/// </summary>
public sealed record CastChange(string Kind, string Name);

/// <summary>The changes to the cast a round's DM turn is told about, worked out from the characters' cast state (#14).</summary>
public static class CastChanges
{
    /// <summary>A new character joins: the DM introduces it.</summary>
    public const string Joined = "cast-joined";

    /// <summary>A character's player left or was kicked and it is written out: the DM writes it out of the story.</summary>
    public const string WrittenOut = "cast-written-out";

    /// <summary>A character's player left or was kicked and the host kept it as an NPC: the DM voices it from now on.</summary>
    public const string Npc = "cast-npc";

    /// <summary>A dead character is written out because its player built a new one.</summary>
    public const string DeadOut = "cast-dead-out";

    /// <summary>A dead character is written out because its player left or was kicked (or their user was deleted).</summary>
    public const string DeadLeft = "cast-dead-left";

    /// <summary>A character joined and became an NPC before the DM ever met it: the DM introduces it as an NPC.</summary>
    public const string JoinedAsNpc = "cast-joined-npc";

    /// <summary>A Down character's player let it die: the DM narrates its death.</summary>
    public const string Died = "cast-died";

    /// <summary>
    /// The changes round <paramref name="round"/>'s DM turn is told about, in the order the characters were created: those dated to that round
    /// (<see cref="CastState.JoinedRound"/>, <see cref="CastState.LeftRound"/>, <see cref="CastState.DiedRound"/>). The opening (round 0) is told
    /// nothing: it shows the cast as it is. A character that joined and lost its player in the same round was never introduced, so it is not
    /// written out either, and one that became an NPC is introduced as one; its death, if its player let it die in the round it leaves, is told
    /// once.
    /// </summary>
    public static IReadOnlyList<CastChange> For(IEnumerable<Character> characters, int round)
    {
        if (round <= 0)
        {
            return [];
        }
        var changes = new List<CastChange>();
        foreach (var character in characters)
        {
            var cast = character.CastOrPlaying;
            var name = character.Details.Name;
            var joinedNow = cast.JoinedRound == round;
            if (joinedNow && cast.Status == CharacterStatuses.Playing)
            {
                changes.Add(new CastChange(Joined, name));
            }
            if (cast.DiedRound == round)
            {
                changes.Add(new CastChange(Died, name));
            }
            if (cast.LeftRound != round)
            {
                continue;
            }
            if (cast.Status == CharacterStatuses.Npc)
            {
                changes.Add(new CastChange(joinedNow ? JoinedAsNpc : Npc, name));
            }
            else if (cast.Status == CharacterStatuses.WrittenOut && !joinedNow && cast.DiedRound != round)
            {
                changes.Add(new CastChange(!character.Dead ? WrittenOut : cast.Departure == Departures.Dead ? DeadOut : DeadLeft, name));
            }
        }
        return changes;
    }
}
