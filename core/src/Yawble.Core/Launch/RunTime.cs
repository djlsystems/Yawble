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

/// <summary>
/// Which of a run's time limits ended it, and the time it was queued for the heavy-work lease, both read at the moment the
/// supervisor decided to end the run (the clock keeps running while the tree is reaped, and the queue is left when the run
/// ends). <see cref="UpperBound"/>: the run was stopped at its bound (the time since its start, waits included), not at its
/// own limit of work time. <see cref="Bound"/> is that bound's length.
/// </summary>
public sealed record TimeLimitHit(bool UpperBound, TimeSpan Queued, TimeSpan Bound)
{
    /// <summary>
    /// What ended the run at <paramref name="now"/>, or null when neither limit is reached. Both reached at once: the
    /// work-time limit, so a run with nothing queued always reads as its limit. <paramref name="sandboxEnded"/>: the sandbox's
    /// own timeout (the bound) ended it, so the bound counts as reached.
    /// </summary>
    public static TimeLimitHit? Decide(Bus.IRunTime time, DateTimeOffset now, bool sandboxEnded = false)
    {
        var work = time.WorkLeft(now) <= TimeSpan.Zero;
        var bound = sandboxEnded || time.BoundLeft(now) <= TimeSpan.Zero;
        if (!work && !bound) return null;
        var queued = time.Queued(now);
        return new TimeLimitHit(!work && queued > TimeSpan.Zero, queued, time.Bound);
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
