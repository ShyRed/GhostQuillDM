using System.Security.Cryptography;

namespace GhostQuillDM.Turns;

/// <summary>
/// The server's dice (#13, ADR-0004): the DM never rolls for players. A seam, so tests can script the results; the server's own dice are
/// <see cref="CryptoDice"/>.
/// </summary>
public interface IDice
{
    /// <summary>One twenty-sided die: 1 to 20, each equally likely.</summary>
    int D20();
}

/// <summary>A d20 from the operating system's cryptographically sound random number generator, so no one can predict or steer a roll.</summary>
public sealed class CryptoDice : IDice
{
    public int D20() => RandomNumberGenerator.GetInt32(1, 21);
}

/// <summary>A roll as players see it: the die, the attribute's modifier, the total and whether it reached the difficulty.</summary>
public sealed record RollView(int Die, int Modifier, int Total, bool Success);

/// <summary>Why a check request was not rolled although it asked a character with a player: the character died, or is Down (#13).</summary>
public static class CheckUnable
{
    public const string Dead = "dead";

    public const string Down = "down";
}

/// <summary>
/// A check request that asks the viewer's character to roll in this round (<see cref="RoundResponse.MyChecks"/>): its stable
/// <see cref="Id"/> (what <c>POST …/roll</c> names: the attempt that asked and the check's place among its check tags, so a request the host
/// has since edited away is never rolled for), the attribute as the sheet spells it, the difficulty, and the server's roll once the player
/// pressed Roll.
/// </summary>
public sealed record CheckView(string Id, int Index, string Attribute, int Difficulty, RollView? Roll = null);

/// <summary>
/// A check request of the round as revealed to everyone when its DM turn starts (<see cref="DmTurnStartedEvent.Checks"/>), rolled or not;
/// <see cref="Unable"/> (<see cref="CheckUnable"/>) when its character could not roll.
/// </summary>
public sealed record RevealedCheck(long? CharacterId, string CharacterName, string Attribute, int Difficulty, RollView? Roll, string? Unable = null);

/// <summary>The player rolls for check request <see cref="Check"/> (<see cref="CheckView.Id"/>) of the turn before round <see cref="Round"/> (<c>POST /api/adventures/{id}/roll</c>).</summary>
public sealed record RollRequest(long? Round, string? Check);

/// <summary>
/// A check request of a round as the server reads it (#13): check tag number <see cref="Index"/> of attempt <see cref="DmTurnId"/>, the
/// current turn of the round before, naming a character with a player whose sheet has the attribute; with the attribute's modifier, and the
/// roll if the player made it.
/// </summary>
internal sealed record RoundCheck(int Index, long DmTurnId, long CharacterId, string CharacterName, string Attribute, int Modifier, int Difficulty,
    RollView? Roll, string? Unable = null)
{
    public string Id => FormattableString.Invariant($"{DmTurnId}-{Index}");

    public CheckView View => new(Id, Index, Attribute, Difficulty, Roll);

    public RevealedCheck Revealed => new(CharacterId, CharacterName, Attribute, Difficulty, Roll, Roll is null ? Unable : null);

    public CheckOutcome Outcome => new(CharacterName, Attribute, Difficulty, Roll?.Die, Roll?.Modifier ?? Modifier, Roll is null ? Unable : null);
}
