using System.Globalization;
using Yawble.Core.Policy;

namespace Yawble.Core.Ops;

/// <summary>The watchdog's states, as ops.kernelMemory writes them.</summary>
public static class KernelMemoryState
{
    public const string Ok = "ok", Warn = "warn", Hold = "hold", NotApplicable = "not-applicable";
}

/// <summary>
/// What the kernel memory watchdog knows now: the state, the paged pool (MB), the FMfn tag's paged size (MB, null when
/// unknown), the paged pool as a whole percent of physical memory (rounded down), the computer's uptime, the thresholds in
/// force, and whether the person's Run anyway is on. Not applicable: the sizes, percent and uptime are 0.
/// </summary>
public sealed record KernelMemoryStatus(string State, long PagedPoolMb, long? FmfnMb, int PercentOfRam, long UptimeSeconds,
    int WarnPercent, int HoldPercent, bool OverrideActive);

/// <summary>Why a run is held for the kernel's paged pool; wire name kernelMemoryHold { pagedPoolMb, percentOfRam, holdPercent }.</summary>
public sealed record KernelMemoryHold(long PagedPoolMb, int PercentOfRam, int HoldPercent)
{
    public string Text =>
        $"held: the kernel paged pool is {RunMemoryBudget.Gb(PagedPoolMb)} GB ({PercentOfRam}% of RAM, hold at {HoldPercent}%); a reboot clears it, or Run anyway in Needs You";
}

/// <summary>One thing the watchdog raises in Needs You. <paramref name="RunAnyway"/>: the item offers Run anyway (ops.kernelMemoryOverride).</summary>
public sealed record KernelMemoryNeedsYou(DateTimeOffset At, string Kind, string Title, bool RunAnyway);

/// <summary>
/// Watches the kernel's paged pool against physical memory: every 60 s once started, against app.kernelPoolWarnPercent
/// and app.kernelPoolHoldPercent of the global policy, read at each sample. ok below warn, warn from warn, hold from hold;
/// not-applicable when the source reads nothing. One log line when the state changes, never per sample. Run anyway
/// (<see cref="Override"/>) lets runs start through a hold until the pool falls below hold, or the core restarts.
/// Needs You: entering warn raises one item per core process; entering hold raises an item with Run anyway.
/// </summary>
public sealed class KernelMemoryWatchdog : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);
    public const string WarnKind = "kernelMemoryWarn";
    public const string HoldKind = "kernelMemoryHold";

    private readonly IKernelPoolSource _source;
    private readonly Func<AppPolicy> _policy;
    private readonly Action<string>? _log;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private ITimer? _timer;
    private KernelMemoryStatus _current;
    private bool _override;
    private bool _warnRaised;
    private bool _policyWarned;
    private KernelMemoryNeedsYou? _warnItem;
    private KernelMemoryNeedsYou? _holdItem;

    public KernelMemoryWatchdog(IKernelPoolSource source, Func<AppPolicy> policy, Action<string>? log = null, TimeProvider? clock = null)
    {
        _source = source;
        _policy = policy;
        _log = log;
        _clock = clock ?? TimeProvider.System;
        var (warn, hold) = Thresholds();
        _current = new KernelMemoryStatus(KernelMemoryState.NotApplicable, 0, null, 0, 0, warn, hold, false);
    }

    /// <summary>The watchdog over the saved global policy (an unreadable policy counts as the defaults).</summary>
    public static KernelMemoryWatchdog From(string connectionString, IKernelPoolSource source, Action<string>? log = null)
    {
        var store = new PolicyStore(connectionString);
        return new KernelMemoryWatchdog(source, () => store.GetGlobal().App, log);
    }

    /// <summary>Called when the state changes or Run anyway turns on or off, with the status after the change. It answers at once.</summary>
    public event Action<KernelMemoryStatus>? StateChanged;

    public KernelMemoryStatus Current { get { lock (_gate) return _current; } }

    /// <summary>Whether new runs are held: the state is hold and Run anyway is not on.</summary>
    public bool Holds { get { lock (_gate) return _current.State == KernelMemoryState.Hold && !_override; } }

    /// <summary>Why runs are held now, or null when they are not.</summary>
    public KernelMemoryHold? HoldReason
    {
        get
        {
            lock (_gate)
                return _current.State == KernelMemoryState.Hold && !_override
                    ? new KernelMemoryHold(_current.PagedPoolMb, _current.PercentOfRam, _current.HoldPercent)
                    : null;
        }
    }

    /// <summary>Samples now, then every <see cref="Interval"/>.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_timer is not null) return;
            _timer = _clock.CreateTimer(_ => SampleSafely(), null, TimeSpan.Zero, Interval);
        }
    }

    private void SampleSafely()
    {
        try { Sample(); }
        catch (Exception e) { _log?.Invoke($"kernel memory: the sample failed: {e.GetType().Name}: {e.Message}"); }
    }

    /// <summary>One reading of the source against the thresholds; returns the status after it.</summary>
    public KernelMemoryStatus Sample()
    {
        var sample = _source.Read();
        var (warn, hold) = Thresholds();
        KernelMemoryStatus next;
        string? line = null;
        lock (_gate)
        {
            var before = _current;
            if (sample is null || sample.PhysicalBytes <= 0)
                next = new KernelMemoryStatus(KernelMemoryState.NotApplicable, 0, null, 0, 0, warn, hold, false);
            else
            {
                var percent = (int)Math.Clamp(Math.Max(0, sample.PagedPoolBytes) * 100 / sample.PhysicalBytes, 0, 100);
                var state = percent >= hold ? KernelMemoryState.Hold : percent >= warn ? KernelMemoryState.Warn : KernelMemoryState.Ok;
                next = new KernelMemoryStatus(state, Mb(sample.PagedPoolBytes), sample.FmfnBytes is { } f ? Mb(f) : null, percent,
                    (long)Math.Max(0, sample.Uptime.TotalSeconds), warn, hold, false);
            }
            // Run anyway lasts while the state stays hold.
            var overrideCleared = _override && next.State != KernelMemoryState.Hold;
            if (overrideCleared) _override = false;
            next = next with { OverrideActive = _override };
            _current = next;
            var changed = before.State != next.State;
            if (changed)
            {
                line = $"kernel memory: {before.State} -> {next.State}" + (next.State == KernelMemoryState.NotApplicable ? "" : ": " + Describe(next));
                Raise(next);
            }
            else if (overrideCleared) line = "kernel memory: Run anyway ended";
            if (!changed && !overrideCleared) return next;
        }
        if (line is not null) _log?.Invoke(line);
        StateChanged?.Invoke(next);
        return next;
    }

    /// <summary>Run anyway: runs start through the hold until the pool falls below hold (or the core restarts). Nothing while not in hold.</summary>
    public KernelMemoryStatus Override()
    {
        KernelMemoryStatus now;
        lock (_gate)
        {
            if (_current.State != KernelMemoryState.Hold || _override) return _current;
            _override = true;
            _holdItem = null;
            now = _current = _current with { OverrideActive = true };
        }
        _log?.Invoke($"kernel memory: Run anyway, runs start through the hold until the pool falls below {now.HoldPercent}%");
        StateChanged?.Invoke(now);
        return now;
    }

    /// <summary>What the watchdog raises in Needs You now.</summary>
    public IReadOnlyList<KernelMemoryNeedsYou> NeedsYou()
    {
        lock (_gate) return new[] { _warnItem, _holdItem }.OfType<KernelMemoryNeedsYou>().ToList();
    }

    /// <summary>The Needs You items on entering a state: under the lock.</summary>
    private void Raise(KernelMemoryStatus s)
    {
        var at = _clock.GetUtcNow();
        if (s.State != KernelMemoryState.Warn) _warnItem = null;
        if (s.State != KernelMemoryState.Hold) _holdItem = null;
        if (s.State == KernelMemoryState.Warn && !_warnRaised)
        {
            _warnRaised = true;
            _warnItem = new KernelMemoryNeedsYou(at, WarnKind,
                $"The kernel paged pool is {RunMemoryBudget.Gb(s.PagedPoolMb)} GB ({s.PercentOfRam}% of RAM) after {Uptime(s.UptimeSeconds)} up; a reboot clears it", false);
        }
        if (s.State == KernelMemoryState.Hold)
            _holdItem = new KernelMemoryNeedsYou(at, HoldKind, new KernelMemoryHold(s.PagedPoolMb, s.PercentOfRam, s.HoldPercent).Text, true);
    }

    private (int Warn, int Hold) Thresholds()
    {
        try
        {
            var app = _policy();
            return (app.KernelPoolWarn, app.KernelPoolHold);
        }
        catch (Exception e)
        {
            if (!_policyWarned)
            {
                _policyWarned = true;
                _log?.Invoke($"kernel memory: the global policy could not be read ({e.Message}); the thresholds are the defaults");
            }
            return (AppPolicy.DefaultKernelPoolWarnPercent, AppPolicy.DefaultKernelPoolHoldPercent);
        }
    }

    private static long Mb(long bytes) => Math.Max(0, bytes) / (1024 * 1024);

    /// <summary>"paged pool X GB (N% of RAM; warn at W%, hold at H%)", with FMfn when known.</summary>
    public static string Describe(KernelMemoryStatus s) =>
        $"paged pool {RunMemoryBudget.Gb(s.PagedPoolMb)} GB ({s.PercentOfRam}% of RAM; warn at {s.WarnPercent}%, hold at {s.HoldPercent}%)"
        + (s.FmfnMb is { } f ? $", FMfn {RunMemoryBudget.Gb(f)} GB" : "");

    /// <summary>An uptime as "3 d 4 h", "5 h 12 min" or "7 min".</summary>
    public static string Uptime(long seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalDays >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalDays} d {t.Hours} h")
            : t.TotalHours >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{t.Hours} h {t.Minutes} min")
            : string.Create(CultureInfo.InvariantCulture, $"{t.Minutes} min");
    }

    public void Dispose()
    {
        ITimer? timer;
        lock (_gate) { timer = _timer; _timer = null; }
        timer?.Dispose();
    }
}
