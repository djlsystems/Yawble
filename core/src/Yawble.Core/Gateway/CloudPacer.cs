using System.Globalization;
using System.Net.Http.Headers;

namespace Yawble.Core.Gateway;

/// <summary>What the pacer is doing now: how many calls wait and until when (null when none waits).</summary>
public sealed record CloudPaceState(int WaitingCalls, int WaitingRuns, DateTimeOffset? ResumesAt, int ActiveRuns);

/// <summary>
/// ONE token bucket for every Yawble Agent call to Yawble Cloud on this computer, shared by all members' runs. A call
/// waits for its token instead of failing; the cloud's own headers (limit, remaining, reset, Retry-After) feed it, so
/// the bucket follows the cloud's plan-scaled limit. Tokens go to the run served least in the current window, so
/// several members share the limit fairly and one busy run cannot starve the rest.
/// </summary>
public sealed class CloudPacer(TimeProvider time, int startingLimit = 60, TimeSpan? window = null) : IDisposable
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(1);
    public const string ScopeHeader = "X-RateLimit-Scope";
    public const string LimitHeader = "X-RateLimit-Limit";
    public const string RemainingHeader = "X-RateLimit-Remaining";
    public const string ResetHeader = "X-RateLimit-Reset";
    public const string RunsHeader = "X-Yawble-Runs";

    private readonly object _gate = new();
    private readonly TimeSpan _window = window ?? DefaultWindow;
    private readonly DateTimeOffset _start = time.GetUtcNow();
    private readonly long _startStamp = time.GetTimestamp();

    /// <summary>
    /// The time the windows and waits go by: the time at the start plus what has passed since, so setting the computer's
    /// clock neither holds the calls nor lets them go early.
    /// </summary>
    private DateTimeOffset Now => _start + time.GetElapsedTime(_startStamp);
    private readonly List<(string Run, TaskCompletionSource Go)> _waiters = [];
    private readonly Dictionary<string, int> _grants = new();
    private readonly HashSet<string> _runs = new();
    private int _limit = Math.Max(1, startingLimit);
    private int _remaining = Math.Max(1, startingLimit);
    private DateTimeOffset _windowEnd = DateTimeOffset.MinValue;
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;
    private bool _synced;
    private ITimer? _timer;

    /// <summary>The runs that have called and not been forgotten: what the cloud is told a computer is running.</summary>
    public int ActiveRuns { get { lock (_gate) return Math.Max(1, _runs.Count); } }

    public CloudPaceState State
    {
        get
        {
            lock (_gate)
            {
                var waiting = _waiters.Count;
                var resumes = waiting == 0 ? (DateTimeOffset?)null : time.GetUtcNow() + (Later(_blockedUntil, _windowEnd) - Now); // people read it: the clock's time
                return new(waiting, _waiters.Select(w => w.Run).Distinct().Count(), resumes, Math.Max(1, _runs.Count));
            }
        }
    }

    /// <summary>Waits for this run's token; returns when the call may go. Cancelled with <paramref name="ct"/>.</summary>
    public Task WaitAsync(string run, CancellationToken ct)
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _runs.Add(run);
            _waiters.Add((run, go));
            Pump();
        }
        if (go.Task.IsCompleted) return go.Task;
        if (ct.CanBeCanceled)
            ct.Register(() =>
            {
                lock (_gate) _waiters.RemoveAll(w => ReferenceEquals(w.Go, go));
                go.TrySetCanceled(ct);
            });
        return go.Task;
    }

    /// <summary>The run ended: its share goes to the others.</summary>
    public void Forget(string run)
    {
        lock (_gate)
        {
            _runs.Remove(run);
            _grants.Remove(run);
            foreach (var w in _waiters.Where(w => w.Run == run).ToList())
            {
                _waiters.Remove(w);
                w.Go.TrySetCanceled();
            }
        }
    }

    /// <summary>Feeds the bucket from an answer of the cloud.</summary>
    public void Observe(int status, HttpResponseHeaders headers)
    {
        var retryAfter = headers.RetryAfter is { } ra ? ra.Delta?.TotalSeconds ?? (ra.Date is { } at ? (at - time.GetUtcNow()).TotalSeconds : null) : null;
        Observe(status, Int(headers, LimitHeader), Int(headers, RemainingHeader), Int(headers, ResetHeader), retryAfter is { } r && r > 0 && r <= 3600 ? (int)Math.Ceiling(r) : null);
    }

    public void Observe(int status, int? limit, int? remaining, int? resetSeconds, int? retryAfterSeconds)
    {
        lock (_gate)
        {
            var now = Now;
            if (now >= _windowEnd) StartWindow(now);
            if (limit is > 0) _limit = limit.Value;
            if (remaining is >= 0)
            {
                // The first answer of a window is the cloud's own count; later ones can only lower ours.
                _remaining = _synced ? Math.Min(_remaining, remaining.Value) : remaining.Value;
                _synced = true;
            }
            if (resetSeconds is > 0 && resetSeconds.Value <= _window.TotalSeconds * 60) _windowEnd = now.AddSeconds(resetSeconds.Value);
            if (status == 429)
            {
                _remaining = 0;
                var wait = retryAfterSeconds ?? resetSeconds ?? (int)Math.Ceiling(_window.TotalSeconds);
                _blockedUntil = Later(_blockedUntil, now.AddSeconds(wait));
                _windowEnd = resetSeconds is > 0 ? Later(_windowEnd, _blockedUntil) : _blockedUntil;
            }
            Pump();
        }
    }

    private static int? Int(HttpResponseHeaders h, string name) =>
        h.TryGetValues(name, out var v) && int.TryParse(v.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private void StartWindow(DateTimeOffset now)
    {
        _remaining = _limit;
        _grants.Clear();
        _synced = false;
        _windowEnd = now + _window;
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    // Under _gate: hand out tokens to the least-served runs, then set a timer for the next refill.
    private void Pump()
    {
        var now = Now;
        if (now >= _windowEnd && now >= _blockedUntil) StartWindow(now);
        else if (now >= _windowEnd) { _windowEnd = _blockedUntil; }
        if (now >= _blockedUntil)
        {
            while (_remaining > 0 && _waiters.Count > 0)
            {
                var pick = 0;
                for (var i = 1; i < _waiters.Count; i++)
                    if (Served(_waiters[i].Run) < Served(_waiters[pick].Run)) pick = i;
                var (run, go) = _waiters[pick];
                _waiters.RemoveAt(pick);
                _remaining--;
                _grants[run] = Served(run) + 1;
                go.TrySetResult();
            }
        }
        _timer?.Dispose();
        _timer = null;
        if (_waiters.Count == 0) return;
        var due = Later(_blockedUntil, _windowEnd) - now;
        _timer = time.CreateTimer(_ => { lock (_gate) Pump(); }, null, due > TimeSpan.Zero ? due : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
    }

    private int Served(string run) => _grants.GetValueOrDefault(run);

    public void Dispose()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            foreach (var w in _waiters) w.Go.TrySetCanceled();
            _waiters.Clear();
        }
    }
}
