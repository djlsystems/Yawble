using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

public enum RunScopeOs { Other, Linux, MacOS }

/// <summary>A command's end: its exit code and output.</summary>
public sealed record RunScopeCommandResult(int ExitCode, string Stdout, string Stderr);

/// <summary>The long-lived process that holds a run's scope open (the scope's first process).</summary>
public interface IRunScopeHolder : IDisposable
{
    /// <summary>The holder's next line of standard output; null when it ended or wrote nothing within the timeout.</summary>
    string? ReadLine(TimeSpan timeout);

    /// <summary>What the holder wrote to standard error (read once it has ended).</summary>
    string Error();
}

/// <summary>What the run scopes need of the host. <see cref="SystemRunScopeHost"/> is the real one; the tests fake it.</summary>
public interface IRunScopeHost
{
    bool OnPath(string name);

    RunScopeCommandResult Run(IReadOnlyList<string> argv);

    IRunScopeHolder StartHolder(IReadOnlyList<string> argv);

    string? ReadFile(string path);

    /// <summary>Every live descendant of <paramref name="pid"/> (children, their children, ...), not the pid itself.</summary>
    IReadOnlyList<int> Descendants(int pid);

    bool Exists(int pid);
}

/// <summary>
/// How a run's processes are found and ended on Linux: containment, never a limit. The sandbox library forks the sandbox
/// (bwrap) in the core's own process, so with a systemd user manager each run gets a transient scope with no resource
/// properties: before the spawn, <c>systemd-run --user --scope</c> makes it (Delegate=yes, so processes may be moved
/// into it), held open by a small holder process; right after the spawn the bwrap process and every descendant are moved
/// into it (org.freedesktop.systemd1.Manager.AttachProcessesToUnit) until a pass finds none left. The run's marker then
/// lists the scope's cgroup.procs, and stopping the scope at the end takes anything left. Without a systemd user manager,
/// and on macOS, a run has no scope: its processes are found by walking the sandbox's process tree.
/// </summary>
public sealed class RunScopes
{
    public const string ScopeUnitPrefix = "yawble-run-";

    public const string NotContainedReason = "not started: the run's processes could not be put in their scope: ";

    /// <summary>Moves of a growing tree before the scope gives up (each pass moves what the last one left).</summary>
    public const int AttachPasses = 50;

    public static readonly TimeSpan HolderTimeout = TimeSpan.FromSeconds(15);

    private static readonly Lazy<RunScopes> s_host = new(() => new RunScopes(
        OperatingSystem.IsLinux() ? RunScopeOs.Linux : OperatingSystem.IsMacOS() ? RunScopeOs.MacOS : RunScopeOs.Other,
        new SystemRunScopeHost()));

    /// <summary>This host's run scopes, detected once (every launch shares it).</summary>
    public static RunScopes ForThisHost => s_host.Value;

    private readonly IRunScopeHost _host;
    private readonly Lazy<bool> _systemd;
    private readonly int _corePid;
    private long _runs;

    public RunScopes(RunScopeOs os, IRunScopeHost host, int? corePid = null)
    {
        Os = os;
        _host = host;
        _corePid = corePid ?? Environment.ProcessId;
        _systemd = new(() => Os == RunScopeOs.Linux && _host.OnPath("systemd-run") && _host.OnPath("busctl") && _host.OnPath("systemctl")
            && _host.Run(ProbeArgs).ExitCode == 0);
    }

    public RunScopeOs Os { get; }

    public IRunScopeHost Host => _host;

    /// <summary>Linux with a systemd user manager: each run gets a scope. Detected once.</summary>
    public bool HasScopes => _systemd.Value;

    /// <summary>The test of the user manager: a transient scope that runs `true`.</summary>
    public static IReadOnlyList<string> ProbeArgs { get; } = ["systemd-run", "--user", "--scope", "--quiet", "-p", "Delegate=yes", "--", "true"];

    /// <summary>
    /// The scope's systemd-run: <c>systemd-run --user --scope -p Delegate=yes --unit=&lt;unit&gt;</c> and the holder, which
    /// prints its cgroup, then waits while the core lives. No resource property is set.
    /// </summary>
    public static IReadOnlyList<string> SystemdRunArgs(string unit, int corePid) =>
        ["systemd-run", "--user", "--scope", "-p", "Delegate=yes", "--unit=" + unit, "--quiet", "--", "/bin/sh", "-c", HolderScript(corePid)];

    /// <summary>The holder: its cgroup lines, an empty line, then it stays while the core (pid) lives.</summary>
    public static string HolderScript(int corePid) =>
        $"cat /proc/self/cgroup; echo; while kill -0 {Num(corePid)} 2>/dev/null; do sleep 5; done";

    public static IReadOnlyList<string> AttachArgs(string unit, IReadOnlyCollection<int> pids) =>
        ["busctl", "--user", "call", "org.freedesktop.systemd1", "/org/freedesktop/systemd1", "org.freedesktop.systemd1.Manager",
            "AttachProcessesToUnit", "ssau", unit, "", Num(pids.Count), .. pids.Select(p => Num(p))];

    /// <summary>
    /// One run's scope, made before its spawn (Linux with a systemd user manager; <see cref="RunScopeSession.None"/>
    /// elsewhere). Throws <see cref="SandboxStartException"/> when the scope cannot be made. The session is then given the
    /// spawned process (<see cref="RunScopeSession.Attach"/>).
    /// </summary>
    public RunScopeSession Begin()
    {
        if (!HasScopes) return RunScopeSession.None;
        var unit = $"{ScopeUnitPrefix}{Num(_corePid)}-{Num(Interlocked.Increment(ref _runs))}.scope";
        var holder = _host.StartHolder(SystemdRunArgs(unit, _corePid));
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
                NotContainedReason + "systemd-run did not make the run's scope" + (error.Length > 0 ? ": " + error : ""));
        }
        return new ScopeSession(_host, unit, cgroup, holder);
    }

    internal static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>Moves the tree under <paramref name="root"/> pass by pass until a pass finds nothing new.</summary>
    internal static void ForTree(IRunScopeHost host, int root, Func<IReadOnlyCollection<int>, bool> all, Func<int, bool> one, string what)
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
                        throw new SandboxStartException(NativeSandboxBackend.PreflightStatus, $"{NotContainedReason}{what} failed for process {Num(pid)}");
            }
            done.UnionWith(fresh);
        }
        throw new SandboxStartException(NativeSandboxBackend.PreflightStatus,
            $"{NotContainedReason}the run's processes kept growing after {Num(AttachPasses)} passes of {what}");
    }
}

/// <summary>One run's scope, from before its spawn until its handle is freed.</summary>
public abstract class RunScopeSession : IDisposable
{
    public static RunScopeSession None { get; } = new NoSession();

    /// <summary>Right after the spawn: the sandbox's process (and what it already started) goes into the scope.</summary>
    public virtual void Attach(int pid) { }

    public virtual void Dispose() { }

    private sealed class NoSession : RunScopeSession;
}

internal sealed class ScopeSession(IRunScopeHost host, string unit, string? cgroup, IRunScopeHolder holder) : RunScopeSession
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

    public override void Attach(int pid) => RunScopes.ForTree(host, pid,
        pids => host.Run(RunScopes.AttachArgs(unit, pids)).ExitCode == 0,
        p => host.Run(RunScopes.AttachArgs(unit, [p])).ExitCode == 0,
        $"moving into {unit}");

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

/// <summary>The real host: PATH, child processes, /proc and /sys/fs/cgroup.</summary>
public sealed class SystemRunScopeHost : IRunScopeHost
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(15);

    public bool OnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, name)));

    public RunScopeCommandResult Run(IReadOnlyList<string> argv)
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

    public IRunScopeHolder StartHolder(IReadOnlyList<string> argv)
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

    public bool Exists(int pid) => Directory.Exists("/proc/" + RunScopes.Num(pid));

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

    private sealed class Holder(Process process) : IRunScopeHolder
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

    private sealed class FailedHolder(string error) : IRunScopeHolder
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
