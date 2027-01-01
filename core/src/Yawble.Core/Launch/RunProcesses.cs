using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Launch;

/// <summary>
/// One live process as the core reads it: <c>StartedAt</c> is its creation time, which tells a reused pid from the
/// process a run had; <c>MemoryBytes</c> its committed (private) memory. <c>StartKey</c> says the same as <c>StartedAt</c>
/// where the OS gives no fixed creation time (Linux counts it from the boot, so its time of day moves when the clock is
/// set and the app starts again); null where <c>StartedAt</c> is a stamp the OS made once and keeps.
/// </summary>
public readonly record struct RunOsProcess(int Pid, DateTimeOffset StartedAt, string Name, long MemoryBytes, string? StartKey = null);

/// <summary>
/// One process in the OS's list. <c>StartOrder</c>: when it started, in microseconds, comparable only with the others in
/// the same list (and only while the clock was not set between the two starts, except on Linux).
/// </summary>
public readonly record struct RunOsEntry(int Pid, int ParentPid, long StartOrder);

/// <summary>The OS's processes as the run marker needs them, behind a seam so the tests never touch a real process.</summary>
public interface IRunProcessOs
{
    /// <summary>This (the core's) process id: never marked, never ended.</summary>
    int Self { get; }

    /// <summary>The process with this pid now, or null when there is none (or it cannot be read).</summary>
    RunOsProcess? Find(int pid);

    /// <summary>Every live process that can be read, with its parent pid and when it started relative to the others.</summary>
    IReadOnlyList<RunOsEntry> List();

    /// <summary>
    /// Ends the process only while it is still the one that started at <paramref name="startedAt"/>; true when it is
    /// ended or already gone, false when it could not be ended.
    /// </summary>
    bool End(int pid, DateTimeOffset startedAt);
}

/// <summary>A sandbox process that can list every process of its run (Windows: the run's job).</summary>
public interface IRunProcessSource
{
    /// <summary>The pids in the run now; null when they cannot be listed (the caller then walks the process tree).</summary>
    IReadOnlyList<int>? RunProcessIds();
}

/// <summary>
/// A process a member run left behind: its run is no longer going, the process still is (same pid, same creation time).
/// <see cref="Target"/> is what a confirmed "end them" is bound to.
/// </summary>
public sealed record LeftoverRunProcess(string Name, int Pid, double MemoryMb, long RunningForSec, string Team, string Member,
    DateTimeOffset StartedAt, string RunKey, long? RunId)
{
    public string Target => $"{Name} pid {Pid.ToString(CultureInfo.InvariantCulture)} started {StartedAt.UtcDateTime.ToString("o", CultureInfo.InvariantCulture)}";
}

/// <summary>One going run's processes now: how many, and their committed memory together.</summary>
public sealed record RunProcessUsage(string RunKey, long? RunId, string Team, string Member, int Processes, double MemoryMb);

/// <summary>
/// Nothing a member run starts outlives it. Every live run's processes (pid and creation time, never a name) are kept in a
/// marker file in the data folder while the run goes (<see cref="Refresh"/>, every <see cref="RefreshEvery"/>):
/// <list type="bullet">
/// <item>when a run ends (finished, stopped, timed out, a limit), its marked processes still alive are ended at once;</item>
/// <item>at core start, the processes an earlier session's marker names that still run (same pid and same creation time)
/// are ended (<see cref="CleanUpEarlierSession"/>): a crash or a killed app leaves nothing behind;</item>
/// <item>every <see cref="SweepEvery"/> on the core's clock (<see cref="Tick"/>), a marked process whose run is no longer
/// going is ended;</item>
/// <item>when the app quits (<see cref="Dispose"/>), every marked process still alive is ended.</item>
/// </list>
/// Each end is logged with the process's name, pid, memory and how long it ran. Only marked processes are ever ended: never
/// the core itself, the person's programs, or a host run (those are never in a member run's tree or job). A pid whose
/// creation time differs from the marked one is another process and is left alone.
/// </summary>
public sealed class RunProcessKeeper : IDisposable, Ops.ILeftoverRunProcesses
{
    public const string FileName = "run-processes.json";

    public static readonly TimeSpan SweepEvery = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(10);

    /// <summary>Two creation times this close are the same process (the OS reports them at different precisions).</summary>
    public static readonly TimeSpan SameStart = TimeSpan.FromMilliseconds(20);

    private readonly RunRegistry _registry;
    private readonly string _path;
    private readonly IRunProcessOs _os;
    private readonly TimeProvider _clock;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, MarkedRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _measuredMb = new(StringComparer.Ordinal); // by run key, at its last refresh
    private readonly CancellationTokenSource _stop = new();
    private long _sweptAt; // the clock's timestamp at the last sweep (at first, at the start)
    private int _disposed;

    public RunProcessKeeper(RunRegistry registry, string markerPath, IRunProcessOs os, TimeProvider? clock = null, Action<string>? log = null)
    {
        _registry = registry;
        _path = markerPath;
        _os = os;
        _clock = clock ?? TimeProvider.System;
        _log = log;
        _sweptAt = _clock.GetTimestamp();
        _registry.Added += OnAdded;
        _registry.Removed += OnRemoved;
    }

    /// <summary>The marker file.</summary>
    public string MarkerPath => _path;

    /// <summary>
    /// At core start, before any run: every process an earlier session's marker names that still runs as the same process
    /// is ended and logged; a pid now held by another process is left alone. What could not be ended stays marked (the
    /// health check lists it). Returns how many were ended.
    /// </summary>
    public int CleanUpEarlierSession()
    {
        lock (_lock)
        {
            var ended = 0;
            foreach (var run in ReadFile())
            {
                run.Ended = true;
                ended += EndAlive(run, "left by an earlier session of the app");
                if (run.Processes.Count > 0) _runs[run.RunKey] = run;
            }
            Save();
            return ended;
        }
    }

    /// <summary>Starts the keeper's own clock: <see cref="Tick"/> every <see cref="RefreshEvery"/> until disposed.</summary>
    public void Start() => _ = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            try { await Task.Delay(RefreshEvery, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try { Tick(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _log?.Invoke($"the run processes could not be checked: {e.Message}");
            }
        }
    });

    /// <summary>Raised after each <see cref="Tick"/>: the going runs' memory was measured again (the memory budget re-checks).</summary>
    public event Action? Measured;

    /// <summary>Keeps every going run's marker current and, once <see cref="SweepEvery"/> has passed on the core's clock, sweeps.</summary>
    public void Tick()
    {
        RefreshAll();
        Measured?.Invoke();
        var now = _clock.GetTimestamp();
        bool sweep;
        lock (_lock)
        {
            sweep = _clock.GetElapsedTime(_sweptAt, now) >= SweepEvery;
            if (sweep) _sweptAt = now;
        }
        if (sweep) Sweep();
    }

    /// <summary>Every going run's processes, marked now.</summary>
    public void RefreshAll()
    {
        foreach (var run in _registry.All()) Refresh(run);
    }

    /// <summary>
    /// Marks the run's processes now: the job's list where the sandbox gives one, else its process and every descendant
    /// (and what the macOS tree follows). A marked process that left the tree but still runs stays marked; one that is
    /// gone is dropped. Nothing that started before the run is ever marked (a reused pid), and that is never decided by
    /// comparing its creation time with the run's: a clock set back makes the run's own new processes look older than it.
    /// Returns the marked processes alive now.
    /// </summary>
    public IReadOnlyList<RunOsProcess> Refresh(LiveRun run)
    {
        lock (_lock)
        {
            // A run that has just ended is not marked again: its end already took its processes.
            if (Volatile.Read(ref _disposed) != 0 || !ReferenceEquals(_registry.Get(run.RunKey), run)) return [];
            var changed = false;
            if (!_runs.TryGetValue(run.RunKey, out var entry))
            {
                entry = new MarkedRun(run.RunKey, run.BusRunId, run.Team, run.Member);
                _runs[run.RunKey] = entry;
                changed = true;
            }
            if (entry.RunStart is null && _os.Find(run.SandboxPid) is { } root)
            {
                entry.RunStart = root.StartedAt;
                changed = true;
            }
            var alive = new List<RunOsProcess>();
            if (entry.RunStart is { } runStart)
            {
                foreach (var pid in PidsOf(run, entry, runStart))
                {
                    if (_os.Find(pid) is not { } p) continue;
                    if (!entry.Processes.TryGetValue(pid, out var known) || !IsMarked(p, known))
                    {
                        entry.Processes[pid] = new MarkedProcess(pid, p.StartedAt, p.Name, p.StartKey);
                        changed = true;
                    }
                    alive.Add(p);
                }
            }
            foreach (var known in entry.Processes.Values.ToList())
            {
                if (alive.Any(a => a.Pid == known.Pid)) continue;
                if (_os.Find(known.Pid) is { } p && IsMarked(p, known)) alive.Add(p);
                else
                {
                    entry.Processes.Remove(known.Pid);
                    changed = true;
                }
            }
            if (changed) Save();
            _measuredMb[run.RunKey] = Mb(alive.Sum(p => p.MemoryBytes));
            return alive;
        }
    }

    /// <summary>
    /// Ends every marked process whose run is no longer going (and keeps the going runs' markers current). Never a
    /// going run's process, never one that is not marked. Returns how many were ended.
    /// </summary>
    public int Sweep()
    {
        RefreshAll();
        var live = _registry.All().Select(r => r.RunKey).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            var ended = 0;
            foreach (var run in _runs.Values.Where(r => !live.Contains(r.RunKey)).ToList())
            {
                ended += EndAlive(run, "its run is over (the 10-minute sweep)");
                if (run.Processes.Count == 0) _runs.Remove(run.RunKey);
            }
            Save();
            return ended;
        }
    }

    /// <summary>The marked processes whose run is no longer going and that still run as the same process.</summary>
    public IReadOnlyList<LeftoverRunProcess> Leftovers()
    {
        var live = _registry.All().Select(r => r.RunKey).ToHashSet(StringComparer.Ordinal);
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            var list = new List<LeftoverRunProcess>();
            foreach (var run in _runs.Values.Where(r => !live.Contains(r.RunKey)))
            {
                foreach (var m in run.Processes.Values)
                {
                    if (_os.Find(m.Pid) is not { } p || !IsMarked(p, m) || p.Pid == _os.Self) continue;
                    list.Add(new LeftoverRunProcess(p.Name, p.Pid, Mb(p.MemoryBytes), RunningFor(now, p.StartedAt), run.Team, run.Member,
                        m.StartedAt, run.RunKey, run.RunId));
                }
            }
            return [.. list.OrderBy(l => l.Team, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Member, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Pid)];
        }
    }

    /// <summary>
    /// Ends these leftovers (the health check's fix): each only while it is still marked, its run still not going, and the
    /// same process (pid and creation time). Returns how many were ended.
    /// </summary>
    public int EndLeftovers(IReadOnlyCollection<LeftoverRunProcess> which)
    {
        var live = _registry.All().Select(r => r.RunKey).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
        {
            var ended = 0;
            foreach (var l in which)
            {
                if (live.Contains(l.RunKey) || !_runs.TryGetValue(l.RunKey, out var run)) continue;
                if (!run.Processes.TryGetValue(l.Pid, out var m) || !Same(m.StartedAt, l.StartedAt)) continue;
                if (EndOne(run, m, "ended from the health check")) ended++;
                if (run.Processes.Count == 0) _runs.Remove(run.RunKey);
            }
            Save();
            return ended;
        }
    }

    /// <summary>Every going run's processes now (marked on the way) and their committed memory together.</summary>
    public IReadOnlyList<RunProcessUsage> Usage() =>
        [.. _registry.All().Select(run =>
        {
            var alive = Refresh(run);
            return new RunProcessUsage(run.RunKey, run.BusRunId, run.Team, run.Member, alive.Count, Mb(alive.Sum(p => p.MemoryBytes)));
        })];

    /// <summary>
    /// Every going sandboxed run (headless, Manager, interactive, script) and their committed memory together, as each
    /// run's processes were last measured (when it started and every <see cref="RefreshEvery"/>): no process is read here.
    /// A run that ended is not counted. Host runs are never in the registry, so never counted.
    /// </summary>
    public Scheduling.RunMemoryUse MeasuredMemory()
    {
        var live = _registry.All();
        lock (_lock) return Scheduling.RunMemoryUse.Sum(live.Select(r => _measuredMb.GetValueOrDefault(r.RunKey)));
    }

    /// <summary>What the marker holds now, by run key: the pid and creation time of each marked process.</summary>
    internal IReadOnlyDictionary<string, IReadOnlyList<(int Pid, DateTimeOffset StartedAt)>> Marked()
    {
        lock (_lock)
            return _runs.ToDictionary(r => r.Key, r => (IReadOnlyList<(int, DateTimeOffset)>)[.. r.Value.Processes.Values.Select(p => (p.Pid, p.StartedAt)).OrderBy(p => p.Item1)],
                StringComparer.Ordinal);
    }

    /// <summary>The app is closing: every marked process still alive is ended, and the marker is left empty.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _registry.Added -= OnAdded;
        _registry.Removed -= OnRemoved;
        _stop.Cancel();
        lock (_lock)
        {
            foreach (var run in _runs.Values.ToList())
            {
                EndAlive(run, "the app is closing");
                if (run.Processes.Count == 0) _runs.Remove(run.RunKey);
            }
            Save();
        }
        _stop.Dispose();
    }

    // ---- the registry's events

    private void OnAdded(LiveRun run)
    {
        try { Refresh(run); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _log?.Invoke($"{run.RunKey}: its processes could not be marked: {e.Message}");
        }
    }

    /// <summary>The run ended, however it ended: what it marked and still runs is ended now.</summary>
    private void OnRemoved(LiveRun run)
    {
        lock (_lock)
        {
            _measuredMb.Remove(run.RunKey);
            if (Volatile.Read(ref _disposed) != 0 || !_runs.TryGetValue(run.RunKey, out var entry)) return;
            entry.Ended = true;
            try { EndAlive(entry, "its run ended"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _log?.Invoke($"{run.RunKey}: its processes could not be ended: {e.Message}");
            }
            if (entry.Processes.Count == 0) _runs.Remove(run.RunKey);
            Save();
        }
    }

    // ---- ending

    // Caller holds _lock. Ends each marked process that still runs as the same process; drops the gone and the reused.
    private int EndAlive(MarkedRun run, string why)
    {
        var ended = 0;
        foreach (var m in run.Processes.Values.ToList())
            if (EndOne(run, m, why)) ended++;
        return ended;
    }

    // Caller holds _lock. True when this call ended the process. The mark goes once the process is gone or is another one.
    private bool EndOne(MarkedRun run, MarkedProcess m, string why)
    {
        if (m.Pid == _os.Self || m.Pid <= 4)
        {
            run.Processes.Remove(m.Pid);
            return false;
        }
        if (_os.Find(m.Pid) is not { } p)
        {
            run.Processes.Remove(m.Pid);
            return false;
        }
        if (!IsMarked(p, m))
        {
            _log?.Invoke($"{run.Team}/{run.Member}: pid {Num(m.Pid)} is another process now ({p.Name}, started {Iso(p.StartedAt)}, not {Iso(m.StartedAt)}); left alone");
            run.Processes.Remove(m.Pid);
            return false;
        }
        var ranFor = _clock.GetUtcNow() - p.StartedAt;
        // Its creation time as it reads now: the marked one can be from before the clock was set (the start key matched).
        if (!_os.End(m.Pid, p.StartedAt))
        {
            _log?.Invoke($"{run.Team}/{run.Member}: {p.Name} (pid {Num(p.Pid)}, {Mb(p.MemoryBytes).ToString("0.#", CultureInfo.InvariantCulture)} MB, ran {Duration(ranFor)}) could not be ended ({why}); it stays marked");
            return false;
        }
        run.Processes.Remove(m.Pid);
        _log?.Invoke($"{run.Team}/{run.Member}: ended {p.Name} (pid {Num(p.Pid)}, {Mb(p.MemoryBytes).ToString("0.#", CultureInfo.InvariantCulture)} MB, ran {Duration(ranFor)}) of run {run.RunKey}: {why}");
        return true;
    }

    // Caller holds _lock. Each source tells by itself that a process is the run's, not by comparing creation times with the
    // run's: the job or cgroup holds only what the run started, the macOS tree knows what was there before the run, and the
    // walk by parent pid goes by the order the processes were first seen in (its limits: RunProcessWalk).
    private IReadOnlyList<int> PidsOf(LiveRun run, MarkedRun entry, DateTimeOffset runStart)
    {
        var pids = new HashSet<int>();
        IReadOnlyList<int>? fromJob = null;
        try { fromJob = (run.Process as IRunProcessSource)?.RunProcessIds(); }
        catch (Exception e) when (e is ObjectDisposedException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
        if (fromJob is not null) pids.UnionWith(fromJob);
        else if (_os.Find(run.SandboxPid) is { } root && Same(root.StartedAt, runStart)) // not a program that got its pid
        {
            pids.Add(run.SandboxPid);
            try { pids.UnionWith(entry.Walk.Descendants(_os.List(), run.SandboxPid, _os.Self)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or DllNotFoundException) { }
        }
        if (run.Tree is { } tree) pids.UnionWith(tree.Live);
        pids.Remove(_os.Self);
        pids.RemoveWhere(p => p <= 4);
        return [.. pids.Order()];
    }

    // ---- the marker file

    // Caller holds _lock. Written whole to a temp file beside it, then moved over it: the file is only ever this core's.
    private void Save()
    {
        var doc = new JsonObject
        {
            ["corePid"] = _os.Self,
            ["savedAt"] = Iso(_clock.GetUtcNow()),
            ["runs"] = new JsonArray([.. _runs.Values.OrderBy(r => r.RunKey, StringComparer.Ordinal).Select(r => (JsonNode?)new JsonObject
            {
                ["runKey"] = r.RunKey,
                ["runId"] = r.RunId,
                ["team"] = r.Team,
                ["member"] = r.Member,
                ["runStart"] = r.RunStart is { } s ? Iso(s) : null,
                ["ended"] = r.Ended,
                ["processes"] = new JsonArray([.. r.Processes.Values.OrderBy(p => p.Pid).Select(p => (JsonNode?)new JsonObject
                {
                    ["pid"] = p.Pid,
                    ["startedAt"] = Iso(p.StartedAt),
                    ["name"] = p.Name,
                    ["startKey"] = p.StartKey,
                })]),
            })]),
        };
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"the run process marker {_path} could not be written: {e.Message}");
        }
    }

    private List<MarkedRun> ReadFile()
    {
        if (!File.Exists(_path)) return [];
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(_path)) as JsonObject;
            var list = new List<MarkedRun>();
            foreach (var r in (doc?["runs"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (r["runKey"]?.GetValue<string>() is not { Length: > 0 } key) continue;
                var run = new MarkedRun(key, r["runId"]?.GetValue<long?>(), r["team"]?.GetValue<string>() ?? "?", r["member"]?.GetValue<string>() ?? "?")
                {
                    RunStart = ParseTime(r["runStart"]),
                    Ended = r["ended"]?.GetValue<bool>() ?? false,
                };
                foreach (var p in (r["processes"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (p["pid"]?.GetValue<int>() is not { } pid || ParseTime(p["startedAt"]) is not { } started) continue;
                    run.Processes[pid] = new MarkedProcess(pid, started, p["name"]?.GetValue<string>() ?? "?", p["startKey"]?.GetValue<string>());
                }
                list.Add(run);
            }
            return list;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException)
        {
            _log?.Invoke($"the run process marker {_path} could not be read ({e.Message}); an earlier session's leftovers are not known");
            return [];
        }
    }

    private static DateTimeOffset? ParseTime(JsonNode? node) =>
        node?.GetValue<string>() is { } s && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : null;

    // ---- helpers

    internal static bool Same(DateTimeOffset a, DateTimeOffset b) => (a - b).Duration() <= SameStart;

    /// <summary>Whether the process with the marked pid is the marked one: by its start key where both have one, else by its creation time.</summary>
    private static bool IsMarked(RunOsProcess p, MarkedProcess m) =>
        p.StartKey is { } now && m.StartKey is { } marked ? now == marked : Same(p.StartedAt, m.StartedAt);

    private static double Mb(long bytes) => Math.Round(bytes / (1024.0 * 1024.0), 1);

    private static long RunningFor(DateTimeOffset now, DateTimeOffset started) => Math.Max(0, (long)(now - started).TotalSeconds);

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("o", CultureInfo.InvariantCulture);

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);

    internal static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min"
            : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s"
            : $"{(int)t.TotalSeconds} s";
    }

    private sealed record MarkedProcess(int Pid, DateTimeOffset StartedAt, string Name, string? StartKey);

    private sealed class MarkedRun(string runKey, long? runId, string team, string member)
    {
        public string RunKey => runKey;
        public long? RunId => runId;
        public string Team => team;
        public string Member => member;
        public DateTimeOffset? RunStart { get; set; }
        public bool Ended { get; set; }
        public Dictionary<int, MarkedProcess> Processes { get; } = [];
        public RunProcessWalk Walk { get; } = new();
    }
}
