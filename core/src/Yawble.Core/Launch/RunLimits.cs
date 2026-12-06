using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>How a run's compute limits (memoryMb, cpuPercent, maxProcesses) are enforced on this host.</summary>
public enum RunLimitMechanism
{
    /// <summary>Nothing enforces them (Windows here: its own card; Linux with neither systemd-run nor prlimit).</summary>
    None,

    /// <summary>Linux: a transient systemd user scope (MemoryMax, TasksMax, CPUQuota) the run's processes are moved into.</summary>
    SystemdScope,

    /// <summary>Linux without a systemd user manager: RLIMIT_DATA and RLIMIT_NPROC on each of the run's processes, by prlimit.</summary>
    Prlimit,

    /// <summary>macOS: RLIMIT_NPROC, set by the run's own shell (ulimit -u) before its command.</summary>
    Setrlimit,
}

public enum RunLimitOs { Other, Linux, MacOS }

/// <summary>A command's end: its exit code and output.</summary>
public sealed record RunLimitCommandResult(int ExitCode, string Stdout, string Stderr);

/// <summary>The long-lived process that holds a run's scope open (the scope's first process).</summary>
public interface IRunLimitHolder : IDisposable
{
    /// <summary>The holder's next line of standard output; null when it ended or wrote nothing within the timeout.</summary>
    string? ReadLine(TimeSpan timeout);

    /// <summary>What the holder wrote to standard error (read once it has ended).</summary>
    string Error();
}

/// <summary>What the run limits need of the host. <see cref="SystemRunLimitHost"/> is the real one; the tests fake it.</summary>
public interface IRunLimitHost
{
    bool OnPath(string name);

    RunLimitCommandResult Run(IReadOnlyList<string> argv);

    IRunLimitHolder StartHolder(IReadOnlyList<string> argv);

    string? ReadFile(string path);

    /// <summary>Every live descendant of <paramref name="pid"/> (children, their children, ...), not the pid itself.</summary>
    IReadOnlyList<int> Descendants(int pid);

    bool Exists(int pid);

    /// <summary>macOS: how many processes the person's user has now.</summary>
    int UserProcessCount();

    /// <summary>macOS: the hard RLIMIT_NPROC the core runs under; null when unlimited.</summary>
    long? ProcessLimitHard();
}

/// <summary>
/// A run's memory, process and CPU limits on Linux and macOS (the compiled request's compute block; a null field is no
/// limit). The sandbox library forks the sandbox itself (bwrap on Linux, the Seatbelt child on macOS) in the core's own
/// process, so the limits are put around what it started:
/// <list type="bullet">
/// <item>Linux, with a systemd user manager: before the spawn, <c>systemd-run --user --scope</c> makes a transient scope
/// with MemoryMax, TasksMax and CPUQuota (and Delegate=yes, so processes may be moved into it), held open by a small
/// holder process; right after the spawn the bwrap process and every descendant are moved into it
/// (org.freedesktop.systemd1.Manager.AttachProcessesToUnit), until a pass finds none left. At the end the scope's
/// memory.events oom_kill (or the scope's result, oom-kill) and pids.events max say which limit stopped the run.</item>
/// <item>Linux without one: <c>prlimit --pid</c> sets RLIMIT_DATA (the data segment and heap, not address space) and
/// RLIMIT_NPROC on the same processes. CPU is not
/// limited, and a limit hit is not reported. The startup probe says so.</item>
/// <item>macOS: the run's shell sets RLIMIT_NPROC (<c>ulimit -u</c>, i.e. setrlimit) before its command. macOS counts
/// it over every process of the person's user, so the limit is the user's count at the start plus maxProcesses. macOS
/// does not enforce RLIMIT_AS, RLIMIT_RSS or RLIMIT_DATA on what a process maps, and has no CPU quota: memory and CPU
/// are not limited there, which the startup probe says.</item>
/// </list>
/// </summary>
public sealed class RunLimits
{
    public const string ScopeUnitPrefix = "yawble-run-";

    public const string CheckId = "run-limits";

    /// <summary>The exit code of a macOS run whose shell could not set its process limit (the command never ran).</summary>
    public const int ProcessLimitRefusedExit = 125;

    public const string NotAppliedReason = "not started: the run's limits could not be applied: ";

    public const string ScopeMessage = "limits: systemd user scope (memory, processes and CPU)";

    public const string PrlimitMessage =
        "limits: prlimit fallback, CPU not limited. systemd-run --user is not available here, so each of a run's processes gets RLIMIT_DATA (memory: its data segment and heap, not address space) and RLIMIT_NPROC (processes), and a run stopped by one is not named as stopped by a limit.";

    public const string NoneMessage =
        "limits: not enforced. Neither systemd-run with a user manager nor prlimit is available, so a run's memory, process and CPU limits do not apply.";

    public const string NoneFix = "Install util-linux (prlimit), e.g. sudo apt install util-linux, or run Yawble in a systemd user session.";

    public const string MacMessage =
        "limits: setrlimit process limit only (RLIMIT_NPROC, counted over all of the person's processes); macOS cannot limit a run's memory or CPU.";

    /// <summary>macOS accepts RLIMIT_AS and RLIMIT_RSS but does not enforce them; RLIMIT_DATA does not cover mmap'd memory.</summary>
    public const bool MacHonoursMemoryRlimit = false;

    /// <summary>Moves of a growing tree before the scope gives up (each pass moves what the last one left).</summary>
    public const int AttachPasses = 50;

    public static readonly TimeSpan HolderTimeout = TimeSpan.FromSeconds(15);

    private static readonly Lazy<RunLimits> s_host = new(() => new RunLimits(
        OperatingSystem.IsLinux() ? RunLimitOs.Linux : OperatingSystem.IsMacOS() ? RunLimitOs.MacOS : RunLimitOs.Other,
        new SystemRunLimitHost()));

    /// <summary>This host's limits, detected once (the startup probe and every launch share it).</summary>
    public static RunLimits ForThisHost => s_host.Value;

    private readonly IRunLimitHost _host;
    private readonly Lazy<RunLimitMechanism> _mechanism;
    private readonly int _corePid;
    private long _runs;

    public RunLimits(RunLimitOs os, IRunLimitHost host, int? corePid = null)
    {
        Os = os;
        _host = host;
        _corePid = corePid ?? Environment.ProcessId;
        _mechanism = new(Detect);
    }

    public RunLimitOs Os { get; }

    public RunLimitMechanism Mechanism => _mechanism.Value;

    private RunLimitMechanism Detect()
    {
        switch (Os)
        {
            case RunLimitOs.MacOS:
                return RunLimitMechanism.Setrlimit;
            case RunLimitOs.Linux:
                if (_host.OnPath("systemd-run") && _host.OnPath("busctl") && _host.OnPath("systemctl")
                    && _host.Run(ProbeArgs).ExitCode == 0)
                    return RunLimitMechanism.SystemdScope;
                return _host.OnPath("prlimit") ? RunLimitMechanism.Prlimit : RunLimitMechanism.None;
            default:
                return RunLimitMechanism.None;
        }
    }

    /// <summary>The startup probe's test of the user manager: a transient scope that runs `true`.</summary>
    public static IReadOnlyList<string> ProbeArgs { get; } = ["systemd-run", "--user", "--scope", "--quiet", "-p", "Delegate=yes", "--", "true"];

    /// <summary>The startup probe's line on limits; null where this card's OSes are not the host.</summary>
    public HostCheck? Check() => (Os, Mechanism) switch
    {
        (RunLimitOs.Linux, RunLimitMechanism.SystemdScope) => new(CheckId, true, ScopeMessage, null),
        (RunLimitOs.Linux, RunLimitMechanism.Prlimit) => new(CheckId, true, PrlimitMessage, null),
        (RunLimitOs.Linux, _) => new(CheckId, false, NoneMessage, NoneFix),
        (RunLimitOs.MacOS, _) => new(CheckId, true, MacMessage, null),
        _ => null,
    };

    /// <summary>
    /// The scope's systemd-run: <c>systemd-run --user --scope -p MemoryMax=&lt;memoryMb&gt;M -p TasksMax=&lt;maxProcesses&gt;
    /// -p CPUQuota=&lt;cpuPercent&gt;%</c> (each only when set; CPU is a throttle, never a stop), then Delegate=yes, the
    /// unit's name, and the holder: it prints its cgroup, then waits while the core lives.
    /// </summary>
    public static IReadOnlyList<string> SystemdRunArgs(ComputeLimits compute, string unit, int corePid)
    {
        List<string> argv = ["systemd-run", "--user", "--scope"];
        if (compute.MemoryMb is { } m) argv.AddRange(["-p", $"MemoryMax={Num(m)}M"]);
        if (compute.MaxProcesses is { } p) argv.AddRange(["-p", $"TasksMax={Num(p)}"]);
        if (compute.CpuPercent is { } c) argv.AddRange(["-p", $"CPUQuota={Num(c)}%"]);
        argv.AddRange(["-p", "Delegate=yes", "--unit=" + unit, "--quiet", "--", "/bin/sh", "-c", HolderScript(corePid)]);
        return argv;
    }

    /// <summary>The holder: its cgroup lines, an empty line, then it stays while the core (pid) lives.</summary>
    public static string HolderScript(int corePid) =>
        $"cat /proc/self/cgroup; echo; while kill -0 {Num(corePid)} 2>/dev/null; do sleep 5; done";

    public static IReadOnlyList<string> AttachArgs(string unit, IReadOnlyCollection<int> pids) =>
        ["busctl", "--user", "call", "org.freedesktop.systemd1", "/org/freedesktop/systemd1", "org.freedesktop.systemd1.Manager",
            "AttachProcessesToUnit", "ssau", unit, "", Num(pids.Count), .. pids.Select(p => Num(p))];

    public static IReadOnlyList<string>? PrlimitArgs(ComputeLimits compute, int pid)
    {
        if (compute.MemoryMb is null && compute.MaxProcesses is null) return null;
        List<string> argv = ["prlimit", "--pid", Num(pid)];
        if (compute.MaxProcesses is { } p) argv.Add($"--nproc={Num(p)}:{Num(p)}");
        // RLIMIT_DATA (heap and private writable mappings), never RLIMIT_AS: address space a runtime only reserves
        // (V8, the JVM) counts against RLIMIT_AS, so a low memoryMb would stop such programs from starting at all.
        if (compute.MemoryMb is { } m) argv.Add($"--data={Num(m * 1024L * 1024L)}:{Num(m * 1024L * 1024L)}");
        return argv;
    }

    /// <summary>macOS: the run's command line behind the shell's process limit.</summary>
    public static string WithProcessLimit(string commandLine, long limit) =>
        $"ulimit -u {Num(limit)} || exit {Num(ProcessLimitRefusedExit)}; {commandLine}";

    /// <summary>macOS: the user's processes now plus maxProcesses, never above the hard limit the core runs under.</summary>
    public static long MacProcessLimit(int userProcesses, int maxProcesses, long? hard)
    {
        var limit = (long)userProcesses + maxProcesses;
        return hard is { } h && h < limit ? h : limit;
    }

    /// <summary>
    /// Sets one run's limits up before its spawn: the systemd scope on Linux. Throws <see cref="SandboxStartException"/>
    /// when the scope cannot be made. The session is then given the spawned process (<see cref="RunLimitSession.Attach"/>).
    /// </summary>
    public RunLimitSession Begin(ComputeLimits compute)
    {
        var any = compute.MemoryMb is not null || compute.CpuPercent is not null || compute.MaxProcesses is not null;
        switch (Mechanism)
        {
            case RunLimitMechanism.SystemdScope when any:
            {
                var unit = $"{ScopeUnitPrefix}{Num(_corePid)}-{Num(Interlocked.Increment(ref _runs))}.scope";
                var holder = _host.StartHolder(SystemdRunArgs(compute, unit, _corePid));
                string? cgroup = null;
                var ended = true;
                while (holder.ReadLine(HolderTimeout) is { } line)
                {
                    if (line.Length == 0) { ended = false; break; }
                    if (line.StartsWith("0::", StringComparison.Ordinal)) cgroup = line[3..];
                }
                if (ended)
                {
                    var error = holder.Error().Trim();
                    holder.Dispose();
                    throw new SandboxStartException(NativeSandboxBackend.PreflightStatus,
                        NotAppliedReason + "systemd-run did not make the run's scope" + (error.Length > 0 ? ": " + error : ""));
                }
                return new ScopeSession(_host, compute, unit, cgroup, holder);
            }
            case RunLimitMechanism.Prlimit when compute.MemoryMb is not null || compute.MaxProcesses is not null:
                return new PrlimitSession(_host, compute);
            case RunLimitMechanism.Setrlimit when compute.MaxProcesses is { } max:
                return new MacSession(MacProcessLimit(_host.UserProcessCount(), max, _host.ProcessLimitHard()));
            default:
                return RunLimitSession.None;
        }
    }

    /// <summary>A run's memory when the policy sets none and the machine's memory is not known.</summary>
    public const int FallbackMemoryMb = 4096;

    /// <summary>The smallest default memory limit: below it an agent CLI and a build do not fit.</summary>
    public const int MinDefaultMemoryMb = 2048;

    /// <summary>A run's CPU share when the policy sets none: one run never takes the whole machine.</summary>
    public const int DefaultCpuPercent = 90;

    /// <summary>
    /// The default memory limit of one run: half the machine's memory, at least <see cref="MinDefaultMemoryMb"/>, never above
    /// the policy's own ceiling (75% of the machine); <see cref="FallbackMemoryMb"/> when the machine's memory is not known.
    /// </summary>
    public static int DefaultMemoryMb(long? machineMemoryMb)
    {
        if (machineMemoryMb is not { } machine || machine <= 0) return FallbackMemoryMb;
        var ceiling = Policy.PolicyMerger.MemoryCeilingMb(machine);
        var half = Math.Max(MinDefaultMemoryMb, machine / 2);
        return (int)Math.Clamp(Math.Min(half, ceiling), 1, int.MaxValue);
    }

    /// <summary>
    /// The limits a run is spawned with: the policy's, and where it sets no memory or CPU limit, the defaults
    /// (<see cref="DefaultMemoryMb"/>, <see cref="DefaultCpuPercent"/>). A limit the policy sets is kept as it is; the
    /// person changes the defaults by setting one (Settings, the global policy's compute block, or a member's).
    /// </summary>
    public static ComputeLimits WithDefaults(ComputeLimits compute, long? machineMemoryMb) => compute with
    {
        MemoryMb = compute.MemoryMb ?? DefaultMemoryMb(machineMemoryMb),
        CpuPercent = compute.CpuPercent ?? DefaultCpuPercent,
    };

    /// <summary>This machine's memory in MB, as the runtime reads it; null when it cannot.</summary>
    public static long? MachineMemoryMb()
    {
        var bytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return bytes > 0 ? bytes / (1024 * 1024) : null;
    }

    internal static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>A count in a cgroup events file ("oom_kill 1"); 0 when the file or the key is missing.</summary>
    public static long EventCount(string? events, string key)
    {
        if (events is null) return 0;
        foreach (var line in events.Split('\n'))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0] == key && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return n;
        }
        return 0;
    }

    /// <summary>Moves (or limits) the tree under <paramref name="root"/> pass by pass until a pass finds nothing new.</summary>
    internal static void ForTree(IRunLimitHost host, int root, Func<IReadOnlyCollection<int>, bool> all, Func<int, bool> one, string what)
    {
        var done = new HashSet<int>();
        for (var pass = 0; pass < AttachPasses; pass++)
        {
            var fresh = new List<int> { root };
            fresh.AddRange(host.Descendants(root));
            fresh = [.. fresh.Distinct().Where(p => !done.Contains(p))];
            if (fresh.Count == 0) return;
            if (!all(fresh))
            {
                // One that ended between the scan and the call is not a failure; one still running is.
                foreach (var pid in fresh)
                    if (!one(pid) && host.Exists(pid))
                        throw new SandboxStartException(NativeSandboxBackend.PreflightStatus, $"{NotAppliedReason}{what} failed for process {Num(pid)}");
            }
            done.UnionWith(fresh);
        }
        throw new SandboxStartException(NativeSandboxBackend.PreflightStatus,
            $"{NotAppliedReason}the run's processes kept growing after {Num(AttachPasses)} passes of {what}");
    }
}

/// <summary>A backend that enforces a run's compute limits: the launcher spawns each run through <see cref="WithLimits"/>.</summary>
public interface IRunLimitedBackend
{
    ISandboxBackend WithLimits(ComputeLimits compute);
}

/// <summary>One run's limits, from before its spawn until its handle is freed.</summary>
public abstract class RunLimitSession : IDisposable
{
    public static RunLimitSession None { get; } = new NoSession();

    private SandboxExit? _finished;

    /// <summary>The request to submit: unchanged unless the limit rides on the command line (macOS).</summary>
    public virtual string ApplyToRequest(string requestJson) => requestJson;

    /// <summary>Right after the spawn: the sandbox's process (and what it already started) goes under the limits.</summary>
    public virtual void Attach(int pid) { }

    /// <summary>The run's end with the limit that stopped it, if one did. Read once; later calls return the same.</summary>
    public SandboxExit Finish(SandboxExit exit) => _finished ??= exit.TimedOut || exit.Limit is not null ? exit : exit with { Limit = Hit(exit) };

    protected virtual SandboxLimitHit? Hit(SandboxExit exit) => null;

    public virtual void Dispose() { }

    private sealed class NoSession : RunLimitSession;
}

internal sealed class ScopeSession(IRunLimitHost host, ComputeLimits compute, string unit, string? cgroup, IRunLimitHolder holder) : RunLimitSession
{
    private int _disposed;

    public string Unit => unit;

    /// <summary>
    /// Every process in the run's scope now (its cgroup.procs: the sandbox's tree and the scope's holder); null when the
    /// scope's cgroup is not known or cannot be read. What the run marker lists for the run, once the sandbox's handle
    /// hands it on (<see cref="IRunProcessSource"/>).
    /// </summary>
    public IReadOnlyList<int>? ProcessIds()
    {
        if (cgroup is null || host.ReadFile("/sys/fs/cgroup" + cgroup + "/cgroup.procs") is not { } procs) return null;
        return [.. procs.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => int.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0)
            .Where(pid => pid > 0)];
    }

    public override void Attach(int pid) => RunLimits.ForTree(host, pid,
        pids => host.Run(RunLimits.AttachArgs(unit, pids)).ExitCode == 0,
        p => host.Run(RunLimits.AttachArgs(unit, [p])).ExitCode == 0,
        $"moving into {unit}");

    protected override SandboxLimitHit? Hit(SandboxExit exit)
    {
        var folder = cgroup is null ? null : "/sys/fs/cgroup" + cgroup;
        if (compute.MemoryMb is { } mem)
        {
            var events = folder is null ? null : host.ReadFile(folder + "/memory.events");
            if (RunLimits.EventCount(events, "oom_kill") > 0) return new(SandboxLimitKind.Memory, mem);
            // The scope's OOM policy stops it on a kill, and a stopped scope's cgroup is gone: its result says why.
            if (events is null && host.Run(["systemctl", "--user", "show", "--property=Result", "--value", unit]).Stdout.Trim() == "oom-kill")
                return new(SandboxLimitKind.Memory, mem);
        }
        // A fork the limit refused, in a run that then failed. A run that got past it and exited 0 was not stopped by it.
        if (compute.MaxProcesses is { } max && exit.ExitCode != 0 && folder is not null
            && RunLimits.EventCount(host.ReadFile(folder + "/pids.events"), "max") > 0)
            return new(SandboxLimitKind.Processes, max);
        return null;
    }

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            host.Run(["systemctl", "--user", "stop", unit]);
        }
        finally
        {
            holder.Dispose();
            host.Run(["systemctl", "--user", "reset-failed", unit]);
        }
    }
}

internal sealed class PrlimitSession(IRunLimitHost host, ComputeLimits compute) : RunLimitSession
{
    public override void Attach(int pid) => RunLimits.ForTree(host, pid,
        pids => pids.All(p => host.Run(RunLimits.PrlimitArgs(compute, p)!).ExitCode == 0),
        p => host.Run(RunLimits.PrlimitArgs(compute, p)!).ExitCode == 0,
        "prlimit");
}

internal sealed class MacSession(long processLimit) : RunLimitSession
{
    public long ProcessLimit => processLimit;

    public override string ApplyToRequest(string requestJson)
    {
        var request = JsonNode.Parse(requestJson)!.AsObject();
        var process = request["process"]!.AsObject();
        process["commandLine"] = RunLimits.WithProcessLimit(process["commandLine"]!.GetValue<string>(), processLimit);
        return request.ToJsonString(SandboxJson.Compact);
    }
}

/// <summary>The real host: PATH, child processes, /proc and /sys/fs/cgroup.</summary>
public sealed class SystemRunLimitHost : IRunLimitHost
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    public bool OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, name)));

    public RunLimitCommandResult Run(IReadOnlyList<string> argv)
    {
        try
        {
            using var process = Process.Start(Info(argv))!;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(CommandTimeout))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                return new(-1, "", $"{argv[0]} did not finish within {CommandTimeout.TotalSeconds} s");
            }
            process.WaitForExit();
            return new(process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (Win32Exception e)
        {
            return new(127, "", $"{argv[0]}: {e.Message}");
        }
    }

    public IRunLimitHolder StartHolder(IReadOnlyList<string> argv)
    {
        try
        {
            var process = Process.Start(Info(argv))!;
            process.StandardInput.Close();
            return new Holder(process);
        }
        catch (Win32Exception e)
        {
            return new FailedHolder($"{argv[0]}: {e.Message}");
        }
    }

    public string? ReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyList<int> Descendants(int pid)
    {
        var children = new Dictionary<int, List<int>>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var p)) continue;
            if (ProcStat.Parent(ReadFile(dir + "/stat")) is not { } parent) continue;
            if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
            list.Add(p);
        }
        var found = new List<int>();
        var queue = new Queue<int>([pid]);
        while (queue.TryDequeue(out var next))
            foreach (var child in children.GetValueOrDefault(next) ?? [])
                if (!found.Contains(child)) { found.Add(child); queue.Enqueue(child); }
        return found;
    }

    public bool Exists(int pid) => Directory.Exists("/proc/" + RunLimits.Num(pid));

    public int UserProcessCount() =>
        Run(["ps", "-U", Environment.UserName, "-o", "pid="]).Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;

    public long? ProcessLimitHard()
    {
        var text = Run(["/bin/sh", "-c", "ulimit -H -u"]).Stdout.Trim();
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static ProcessStartInfo Info(IReadOnlyList<string> argv)
    {
        var info = new ProcessStartInfo(argv[0])
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in argv.Skip(1)) info.ArgumentList.Add(a);
        return info;
    }

    private sealed class Holder(Process process) : IRunLimitHolder
    {
        private readonly Task<string> _stderr = process.StandardError.ReadToEndAsync();

        public string? ReadLine(TimeSpan timeout)
        {
            try { return process.StandardOutput.ReadLineAsync().WaitAsync(timeout).GetAwaiter().GetResult(); }
            catch (TimeoutException) { return null; }
        }

        public string Error()
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            return _stderr.Wait(TimeSpan.FromSeconds(2)) ? _stderr.Result : "";
        }

        public void Dispose()
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
            process.Dispose();
        }
    }

    private sealed class FailedHolder(string error) : IRunLimitHolder
    {
        public string? ReadLine(TimeSpan timeout) => null;
        public string Error() => error;
        public void Dispose() { }
    }
}

/// <summary>/proc/&lt;pid&gt;/stat: the parent pid, the field after the command name (which may hold spaces and parentheses).</summary>
public static class ProcStat
{
    public static int? Parent(string? stat)
    {
        if (stat is null) return null;
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length >= 2 && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid) ? ppid : null;
    }
}
