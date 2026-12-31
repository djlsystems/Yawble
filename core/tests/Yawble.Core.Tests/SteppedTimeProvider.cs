using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests;

/// <summary>
/// A clock the test moves by hand, timers included: <see cref="Advance"/> fires every timer that falls due, in order,
/// with the clock at that timer's time. A test that proves "nothing happened" advances past the deadline and then
/// waits on <see cref="PolledAfterAsync"/> (the code under test read the clock again) or on
/// <see cref="RunForAsync"/> (a loop that re-arms a timer each time), instead of sleeping for real.
/// </summary>
internal sealed class SteppedTimeProvider : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<StepTimer> _timers = [];
    private DateTimeOffset _now; // the elapsed time, as the start plus every Advance; the timers run on it
    private TimeSpan _wallOffset; // how far the wall time was set away from it
    private long _reads;

    public SteppedTimeProvider(DateTimeOffset? start = null) => _now = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            _reads++;
            return _now + _wallOffset;
        }
    }

    /// <summary>The wall time, without counting as a read by the code under test.</summary>
    public DateTimeOffset Now
    {
        get { lock (_lock) return _now + _wallOffset; }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            _reads++;
            return _now.UtcTicks;
        }
    }

    /// <summary>
    /// The computer's clock is set forward (or back, when negative): only the wall time moves. No time passes, so
    /// <see cref="GetTimestamp"/> stays where it is and no timer fires.
    /// </summary>
    public void JumpWall(TimeSpan by)
    {
        lock (_lock) _wallOffset += by;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new StepTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>How many timers are armed right now.</summary>
    public int Armed
    {
        get { lock (_lock) return _timers.Count; }
    }

    /// <summary>Moves the clock forward, firing each timer that falls due on the way at its own time.</summary>
    public void Advance(TimeSpan by)
    {
        DateTimeOffset end;
        lock (_lock) end = _now + by;
        while (true)
        {
            StepTimer? due;
            lock (_lock)
            {
                due = _timers.Where(t => t.Due <= end).OrderBy(t => t.Due).FirstOrDefault();
                if (due is null)
                {
                    _now = end;
                    return;
                }
                if (due.Due > _now) _now = due.Due;
                if (due.Period > TimeSpan.Zero) due.Due += due.Period;
                else _timers.Remove(due);
            }
            due.Fire();
        }
    }

    /// <summary>
    /// Moves the clock forward by <paramref name="total"/> one armed timer at a time, waiting for the code under test
    /// to arm its next one (a loop that sleeps on the clock and checks again), so every check runs at its own time.
    /// </summary>
    public async Task RunForAsync(TimeSpan total)
    {
        DateTimeOffset Elapsed() { lock (_lock) return _now; }
        var end = Elapsed() + total;
        while (Elapsed() < end)
        {
            DateTimeOffset next = default;
            await Wait.UntilAsync(() =>
            {
                lock (_lock)
                {
                    if (_timers.Count == 0) return false;
                    next = _timers.Min(t => t.Due);
                    return true;
                }
            }, "the code under test to arm its next timer");
            var step = (next > end ? end : next) - Elapsed();
            Advance(step < TimeSpan.Zero ? TimeSpan.Zero : step);
        }
    }

    /// <summary>
    /// Waits until the code under test has read the clock (either time) <paramref name="reads"/> more times than it has
    /// now. One poll of the run supervisor reads it up to five times, so the default covers two whole polls.
    /// </summary>
    public async Task PolledAfterAsync(int reads = 12)
    {
        long target;
        lock (_lock) target = _reads + reads;
        await Wait.UntilAsync(() => { lock (_lock) return _reads >= target; }, "the code under test to read the clock again");
    }

    private sealed class StepTimer(SteppedTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset Due;
        public TimeSpan Period;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._lock)
            {
                owner._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = owner._now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
                owner._timers.Add(this);
            }
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner._lock) owner._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
