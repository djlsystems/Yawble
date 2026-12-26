using Yawble.Core.Bus;

namespace Yawble.Core.Launch;

/// <summary>
/// One agent run's time (<see cref="IRunTime"/>), made by the launcher. Its own lock guards a few numbers; it never
/// touches the bus gate, so the supervisor's thread reads it at every poll.
/// </summary>
public sealed class RunTime : IRunTime
{
    private readonly object _lock = new();
    private DateTimeOffset? _started;
    private TimeSpan _queued;
    private DateTimeOffset? _queuedSince;

    public RunTime(TimeSpan limit)
    {
        Limit = limit < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : limit;
        Bound = RunTimeRules.Bound(Limit);
    }

    public TimeSpan Limit { get; }

    public TimeSpan Bound { get; }

    public DateTimeOffset? Started
    {
        get { lock (_lock) return _started; }
    }

    public TimeSpan Queued(DateTimeOffset now)
    {
        lock (_lock) return QueuedLocked(now);
    }

    public TimeSpan WorkLeft(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_started is not { } start) return Limit;
            return Limit - ((now - start) - QueuedLocked(now));
        }
    }

    public TimeSpan BoundLeft(DateTimeOffset now)
    {
        lock (_lock) return _started is { } start ? Bound - (now - start) : Bound;
    }

    public void Begin(DateTimeOffset now)
    {
        lock (_lock) _started ??= now;
    }

    public void QueueJoined(DateTimeOffset now)
    {
        lock (_lock) _queuedSince ??= now;
    }

    public void QueueLeft(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_queuedSince is not { } since) return;
            _queued += now > since ? now - since : TimeSpan.Zero;
            _queuedSince = null;
        }
    }

    private TimeSpan QueuedLocked(DateTimeOffset now)
    {
        var total = _queued;
        if (_queuedSince is { } since && now > since) total += now - since;
        return total;
    }
}
