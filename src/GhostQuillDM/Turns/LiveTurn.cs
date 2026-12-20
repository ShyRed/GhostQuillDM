using System.Text;
using System.Text.Json;
using GhostQuillDM.Feed;

namespace GhostQuillDM.Turns;

/// <summary>
/// The streamed text of one attempt at a DM turn, as a live text of the adventure feed (ADR-0013). The live text starts with the
/// first piece of text, not when the turn is queued (an LLM job may wait in its provider's queue for long); pieces are sent about
/// every <see cref="Coalesce"/> rather than per token. Disposing it ends the live text unless the attempt's final (or failure)
/// event already did, so a producer that fails or is cancelled leaves nothing behind: use it with <c>using</c>.
/// </summary>
public sealed class LiveTurn(FeedHub hub, TurnJob job, TimeProvider clock) : IDisposable
{
    internal static readonly TimeSpan Coalesce = TimeSpan.FromMilliseconds(100);

    private readonly StringBuilder _pending = new();
    private IDisposable? _live;
    private long _lastSent;

    /// <summary>Adds a piece of text: starts the live text with the first one, then sends pieces about every <see cref="Coalesce"/>.</summary>
    public void Append(string text)
    {
        _pending.Append(text);
        if (_live is null)
        {
            _live = hub.StartLive(job.AdventureId, job.LiveKey, so => Event(TurnEventTypes.DmTurnSnapshot, so));
            Flush();
        }
        else if (clock.GetElapsedTime(_lastSent) >= Coalesce)
        {
            Flush();
        }
    }

    /// <summary>Sends whatever text is waiting.</summary>
    public void Flush()
    {
        if (_live is null || _pending.Length == 0)
        {
            return;
        }
        var piece = _pending.ToString();
        _pending.Clear();
        hub.AppendLive(job.AdventureId, job.LiveKey, piece, Event(TurnEventTypes.DmTurnDelta, piece));
        _lastSent = clock.GetTimestamp();
    }

    public void Dispose() => _live?.Dispose();

    private FeedEvent Event(string type, string text) => new(0, type,
        JsonSerializer.Serialize(new DmTurnLive(job.RoundId, job.Round, job.Attempt, text), AppJsonContext.Default.DmTurnLive), job.LiveKey);
}
