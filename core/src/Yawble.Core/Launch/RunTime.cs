using Yawble.Core.Bus;

namespace Yawble.Core.Launch;

/// <summary>
/// One agent run's time (<see cref="IRunTime"/>), made by the launcher on its clock. Its own lock guards a few numbers; it
/// never touches the bus gate, so the supervisor's thread reads it at every poll.
/// </summary>
public sealed class RunTime : IRunTime
{
    private readonly object _lock = new();
    private readonly TimeProvider _clock;
    private DateTimeOffset? _started;
    private long _begun; // the clock's timestamp at the start; read only once _started is set
    private TimeSpan _queued;
    private long? _queuedSince; // the clock's timestamp when the wait still going began

    public RunTime(TimeSpan limit, TimeProvider clock)
    {
        _clock = clock;
        Limit = limit < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : limit;
        Bound = RunTimeRules.Bound(Limit);
    }

    public TimeSpan Limit { get; }

    public TimeSpan Bound { get; }

    public DateTimeOffset? Started
    {
        get { lock (_lock) return _started; }
    }

    public TimeSpan? Elapsed
    {
        get { lock (_lock) return _started is null ? null : _clock.GetElapsedTime(_begun); }
    }

    public RunTimeReading Read()
    {
        lock (_lock)
        {
            var now = _clock.GetTimestamp();
            var queued = _queued + (_queuedSince is { } since ? _clock.GetElapsedTime(since, now) : TimeSpan.Zero);
            if (_started is null) return new RunTimeReading(queued, Limit, Bound);
            var elapsed = _clock.GetElapsedTime(_begun, now);
            return new RunTimeReading(queued, Limit - (elapsed - queued), Bound - elapsed);
        }
    }

    public void Begin()
    {
        lock (_lock)
        {
            if (_started is not null) return;
            _begun = _clock.GetTimestamp();
            _started = _clock.GetUtcNow();
        }
    }

    public void QueueJoined()
    {
        lock (_lock) _queuedSince ??= _clock.GetTimestamp();
    }

    public void QueueLeft()
    {
        lock (_lock)
        {
            if (_queuedSince is not { } since) return;
            _queued += _clock.GetElapsedTime(since);
            _queuedSince = null;
        }
    }
}

/// <summary>
/// Which of a run's time limits ended it, and the time it was queued for the heavy-work lease, both read at the moment the
/// supervisor decided to end the run (the clock keeps running while the tree is reaped, and the queue is left when the run
/// ends). <see cref="UpperBound"/>: the run was stopped at its bound (the time since its start, waits included), not at its
/// own limit of work time. <see cref="Bound"/> is that bound's length.
/// </summary>
public sealed record TimeLimitHit(bool UpperBound, TimeSpan Queued, TimeSpan Bound)
{
    /// <summary>
    /// What ends the run now, or null when neither limit is reached. Both reached at once: the
    /// work-time limit, so a run with nothing queued always reads as its limit. <paramref name="sandboxEnded"/>: the sandbox's
    /// own timeout (the bound) ended it, so the bound counts as reached.
    /// </summary>
    public static TimeLimitHit? Decide(Bus.IRunTime time, bool sandboxEnded = false)
    {
        var now = time.Read();
        var work = now.WorkLeft <= TimeSpan.Zero;
        var bound = sandboxEnded || now.BoundLeft <= TimeSpan.Zero;
        if (!work && !bound) return null;
        return new TimeLimitHit(!work && now.Queued > TimeSpan.Zero, now.Queued, time.Bound);
    }
}

/// <summary>The words for a run that ended at its time limit.</summary>
public static class RunTimeTexts
{
    /// <summary>"4 h", "1 h 45 min", "45 min", "30 s": whole minutes from a minute up (seconds only below it).</summary>
    public static string Length(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return $"{(int)Math.Max(0, Math.Round(span.TotalSeconds))} s";
        var minutes = (long)Math.Round(span.TotalMinutes);
        var h = minutes / 60;
        var m = minutes % 60;
        return h == 0 ? $"{m} min" : m == 0 ? $"{h} h" : $"{h} h {m} min";
    }

    /// <summary>The run's end reason for a timeout; it always starts with "timeout".</summary>
    public static string Timeout(int limitSec, TimeLimitHit? hit)
    {
        var text = $"timeout: ended at the {limitSec} s wall-clock limit";
        if (hit is null || hit.Queued <= TimeSpan.Zero) return text;
        return hit.UpperBound
            ? $"timeout: ended at the upper bound of {Length(hit.Bound)} from its start, before its {limitSec} s limit of work time was used; it waited {Length(hit.Queued)} for the heavy-work lease"
            : text + $"; it also waited {Length(hit.Queued)} for the heavy-work lease";
    }
}
