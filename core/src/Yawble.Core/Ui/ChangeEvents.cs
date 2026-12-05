namespace Yawble.Core.Ui;

/// <summary>
/// Tells the screens that what they show has changed, so they read again then and not on a fast timer. Two events,
/// each with no data ("something changed, ask again"):
/// <list type="bullet">
/// <item><see cref="TeamsEvent"/>: the bus moved: a message, a delivery, the run queue, a run or an interactive session
/// starting or ending, the heavy-work lease, a question asked or answered, a deliverable, a team or a member added,
/// changed, paused, archived or removed. The team pages, the Monitor's wall and the lists of deliverables read again.</item>
/// <item><see cref="OverviewEvent"/>: something else app.overview counts changed: a request waiting for the person
/// (a tool call's or a host task's approval, a host, a tool, a folder) that starts to wait, stops waiting by any path
/// or counts a repeat, a host task run that starts or ends, a connection, a sync note, the health checks' failures, or a change the person made through
/// any call.</item>
/// </list>
/// The window reads app.overview on either event, and the lists of waiting requests on the second.
///
/// A burst is one event: the first change of a kind is published at once, and the changes of the next
/// <see cref="DefaultInterval"/> are published as one event when it ends. So a kind is published at most once per
/// interval, however many messages a burst has.
///
/// The events are hints. A screen that follows them keeps a slow poll, so a change with no hook here shows a few
/// seconds late, never not at all.
/// </summary>
public sealed class ChangeEvents : IDisposable
{
    public const string TeamsEvent = "teams.changed";
    public const string OverviewEvent = "overview.changed";

    /// <summary>The least time between two events of one kind.</summary>
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(500);

    private readonly Action<string> _publish;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _interval;
    private readonly Lock _lock = new();
    private readonly Kind _teams;
    private readonly Kind _overview;
    private bool _disposed;

    /// <summary>One event's state. Under the lock.</summary>
    private sealed class Kind(string name)
    {
        public readonly string Name = name;
        /// <summary>When the event was last published (a clock timestamp); null before the first.</summary>
        public long? PublishedAt;
        /// <summary>A change waits for the timer: the interval since the last event has not passed.</summary>
        public bool Waiting;
        public ITimer? Timer;
    }

    /// <param name="publish">Publishes an event by its name (<see cref="AppEvents.Publish"/> with no data).</param>
    public ChangeEvents(Action<string> publish, TimeProvider? clock = null, TimeSpan? interval = null)
    {
        _publish = publish;
        _clock = clock ?? TimeProvider.System;
        _interval = interval ?? DefaultInterval;
        _teams = new Kind(TeamsEvent);
        _overview = new Kind(OverviewEvent);
    }

    /// <summary>The bus moved. Safe from any thread; never blocks.</summary>
    public void Teams() => Changed(_teams);

    /// <summary>Something else app.overview counts changed. Safe from any thread; never blocks.</summary>
    public void Overview() => Changed(_overview);

    private void Changed(Kind kind)
    {
        lock (_lock)
        {
            if (_disposed || kind.Waiting) return; // the waiting event covers this change too
            var since = kind.PublishedAt is { } at ? _clock.GetElapsedTime(at) : _interval;
            if (since < _interval)
            {
                kind.Waiting = true;
                kind.Timer ??= _clock.CreateTimer(_ => Flush(kind), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                kind.Timer.Change(_interval - since, Timeout.InfiniteTimeSpan);
                return;
            }
            kind.PublishedAt = _clock.GetTimestamp();
        }
        _publish(kind.Name);
    }

    private void Flush(Kind kind)
    {
        lock (_lock)
        {
            if (_disposed || !kind.Waiting) return;
            kind.Waiting = false;
            kind.PublishedAt = _clock.GetTimestamp();
        }
        _publish(kind.Name);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _teams.Timer?.Dispose();
            _overview.Timer?.Dispose();
        }
    }
}
