using GhostQuillDM.Llm;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GhostQuillDM.Tests;

/// <summary>The call log's inbox reports dropped entries: the first at once, later ones each minute, none left unreported (#16, ADR-0020).</summary>
public sealed class CallLogInboxTests
{
    private static CallRecord Entry() => new(DateTimeOffset.UnixEpoch, 1, "fake", new LlmCallInfo("dm_turn"), null, "m", null,
        [new ChatMessage("user", "Hello")], null, "Hi", null, "stop", 1, 1, null, false, 1, 1, 0, "ok", null, null);

    [Fact]
    public void Drops_are_reported_at_once_and_then_once_a_minute_with_their_count()
    {
        var logger = new ListLogger();
        var clock = new TimerClock();
        using var inbox = new CallLog(logger, Options.Create(new GhostQuillOptions { CallLogQueueBytes = 1 }), clock);

        inbox.Add(Entry());
        inbox.Add(Entry());
        inbox.Add(Entry());

        Assert.Equal(["The call log is too far behind: 1 entries were dropped."], logger.Messages);
        clock.Tick();
        Assert.Equal("The call log is too far behind: 2 entries were dropped.", logger.Messages[^1]);
        clock.Tick();
        Assert.Equal(2, logger.Messages.Count);
    }

    private sealed class ListLogger : ILogger<CallLog>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    /// <summary>A clock whose timers fire only when the test says so.</summary>
    private sealed class TimerClock : TimeProvider
    {
        private TimerCallback? _callback;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return new IdleTimer();
        }

        public void Tick() => _callback?.Invoke(null);

        private sealed class IdleTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
                // Nothing runs on its own.
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
