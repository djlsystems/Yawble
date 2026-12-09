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

    /// <summary>An environment variable of the core's process; null when it is not set.</summary>
    string? Variable(string name) => null;

    /// <summary>Whether anything (a file, a socket) is at <paramref name="path"/>.</summary>
    bool PathExists(string path) => false;
}

/// <summary>
/// How a run's processes are found and ended on Linux: containment, never a limit. The sandbox library forks the sandbox
/// (bwrap) in the core's own process, so with a systemd user manager each run gets a transient scope with no resource
/// properties: before the spawn, <c>systemd-run --user --scope</c> makes it (Delegate=yes, so processes may be moved
/// into it), held open by a small holder process; right after the spawn the bwrap process and every descendant are moved
/// into it (org.freedesktop.systemd1.Manager.AttachProcessesToUnit) until a pass finds none left. The run's marker then
/// lists the scope's cgroup.procs, and stopping the scope at the end takes anything left. Without a systemd user manager,
/// and on macOS, a run has no scope: its processes are found by walking the sandbox's process tree.
/// The move talks to the same user manager systemd-run does: its private socket ($XDG_RUNTIME_DIR/systemd/private), else
/// the user bus ($XDG_RUNTIME_DIR/bus), never the bus DBUS_SESSION_BUS_ADDRESS names (under dbus-run-session or
/// dbus-launch that is another bus, where the move fails). Detection makes a probe scope and moves a process into it, so
/// a host where scopes can be made but nothing can be moved into them has no scopes instead of refusing every run.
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
    private readonly Lazy<string?> _address;
    private readonly int _corePid;
    private long _runs;
    private long _probes;

    public RunScopes(RunScopeOs os, IRunScopeHost host, int? corePid = null)
    {
        Os = os;
        _host = host;
        _corePid = corePid ?? Environment.ProcessId;
        _address = new(Detect);
    }

    public RunScopeOs Os { get; }

    public IRunScopeHost Host => _host;

    /// <summary>
    /// Linux with a systemd user manager that makes scopes and moves processes into them: each run gets a scope.
    /// Detected once.
    /// </summary>
    public bool HasScopes => _address.Value is not null;

    /// <summary>The user manager's D-Bus address the moves use; null when there are no scopes.</summary>
    public string? UserManagerAddress => _address.Value;

    /// <summary>The first test of the user manager: a transient scope that runs `true`.</summary>
    public static IReadOnlyList<string> ProbeArgs { get; } = ["systemd-run", "--user", "--scope", "--quiet", "-p", "Delegate=yes", "--", "true"];

    /// <summary>The process detection moves into its probe scope: prints its pid, then waits a little.</summary>
    public static IReadOnlyList<string> ProbeChildArgs { get; } = ["/bin/sh", "-c", "echo $$; exec sleep 30"];

    /// <summary>
    /// Where the user manager answers, in the order tried: systemd's private socket, then the user bus, each only when
    /// it is there. The runtime folder is XDG_RUNTIME_DIR, else /run/user/&lt;uid&gt;; DBUS_SESSION_BUS_ADDRESS is never read.
    /// </summary>
    public static IReadOnlyList<string> UserManagerAddresses(IRunScopeHost host)
    {
        if (RuntimeDir(host) is not { } dir) return [];
        return [.. new[] { dir + "/systemd/private", dir + "/bus" }.Where(host.PathExists).Select(p => "unix:path=" + EscapeAddressValue(p))];
    }

    internal static string? RuntimeDir(IRunScopeHost host)
    {
        var dir = host.Variable("XDG_RUNTIME_DIR")?.Trim();
        if (!string.IsNullOrEmpty(dir) && dir.StartsWith('/'))
            return dir.TrimEnd('/');
        var uid = host.ReadFile("/proc/self/status")?.Split('\n')
            .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .FirstOrDefault(f => f.Length >= 2 && f[0] == "Uid:")?[1];
        return uid is not null && uint.TryParse(uid, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? "/run/user/" + Num(n) : null;
    }

    /// <summary>A D-Bus address value: bytes outside [-0-9A-Za-z_/.\*] are written %xx.</summary>
    internal static string EscapeAddressValue(string value)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '/' or '.' or '\\' or '*') sb.Append(c);
            else sb.Append('%').Append(b.ToString("x2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private string? Detect()
    {
        if (Os != RunScopeOs.Linux || !_host.OnPath("systemd-run") || !_host.OnPath("busctl") || !_host.OnPath("systemctl")) return null;
        if (_host.Run(ProbeArgs).ExitCode != 0) return null;
        foreach (var address in UserManagerAddresses(_host))
            if (MovesWork(address)) return address;
        return null;
    }

    /// <summary>A probe scope, one process moved into it the way a run's sandbox is, then the scope is stopped.</summary>
    private bool MovesWork(string address)
    {
        var unit = $"{ScopeUnitPrefix}{Num(_corePid)}-probe-{Num(Interlocked.Increment(ref _probes))}.scope";
        if (StartScope(unit, address, out _) is not { } scope) return false;
        using (scope)
        {
            using var child = _host.StartHolder(ProbeChildArgs);
            return child.ReadLine(HolderTimeout) is { } line
                && int.TryParse(line.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0
                && _host.Run(AttachArgs(address, unit, [pid])).ExitCode == 0;
        }
    }

    /// <summary>
    /// The scope's systemd-run: <c>systemd-run --user --scope -p Delegate=yes --unit=&lt;unit&gt;</c> and the holder, which
    /// prints its cgroup, then waits while the core lives. No resource property is set.
    /// </summary>
    public static IReadOnlyList<string> SystemdRunArgs(string unit, int corePid) =>
        ["systemd-run", "--user", "--scope", "-p", "Delegate=yes", "--unit=" + unit, "--quiet", "--", "/bin/sh", "-c", HolderScript(corePid)];

    /// <summary>The holder: its cgroup lines, an empty line, then it stays while the core (pid) lives.</summary>
    public static string HolderScript(int corePid) =>
        $"cat /proc/self/cgroup; echo; while kill -0 {Num(corePid)} 2>/dev/null; do sleep 5; done";

    /// <summary>The move into a scope, on the user manager at <paramref name="address"/> (never the session bus).</summary>
    public static IReadOnlyList<string> AttachArgs(string address, string unit, IReadOnlyCollection<int> pids) =>
        ["busctl", "--address=" + address, "call", "org.freedesktop.systemd1", "/org/freedesktop/systemd1", "org.freedesktop.systemd1.Manager",
            "AttachProcessesToUnit", "ssau", unit, "", Num(pids.Count), .. pids.Select(p => Num(p))];

    /// <summary>What a refused move says after its process: why, in plain words, and what fixes it.</summary>
    public static string AttachFailedAdvice(string address, string error) =>
        (error.Length > 0 ? ": " + error : "")
        + $". systemd's user manager ({address}) made the run's scope but would not take its processes. Start Yawble from"
        + " your desktop login's session (not under dbus-run-session, dbus-launch or another user's session), or unset a"
        + " stale DBUS_SESSION_BUS_ADDRESS, then start Yawble again";

    /// <summary>
    /// One run's scope, made before its spawn (Linux with a systemd user manager; <see cref="RunScopeSession.None"/>
    /// elsewhere). Throws <see cref="SandboxStartException"/> when the scope cannot be made. The session is then given the
    /// spawned process (<see cref="RunScopeSession.Attach"/>).
    /// </summary>
    public RunScopeSession Begin()
    {
        if (UserManagerAddress is not { } address) return RunScopeSession.None;
        var unit = $"{ScopeUnitPrefix}{Num(_corePid)}-{Num(Interlocked.Increment(ref _runs))}.scope";
        return StartScope(unit, address, out var error) ?? throw new SandboxStartException(NativeSandboxBackend.PreflightStatus,
            NotContainedReason + "systemd-run did not make the run's scope" + (error.Length > 0 ? ": " + error : ""));
    }

    /// <summary>The scope's holder, read up to its empty line; null (with systemd-run's words) when it ended first.</summary>
    private ScopeSession? StartScope(string unit, string address, out string error)
    {
        var holder = _host.StartHolder(SystemdRunArgs(unit, _corePid));
        string? cgroup = null;
        while (holder.ReadLine(HolderTimeout) is { } line)
        {
            if (line.Length == 0)
            {
                error = "";
                return new ScopeSession(_host, unit, cgroup, holder, address);
            }
            if (line.StartsWith("0::", StringComparison.Ordinal)) cgroup = line[3..];
        }
        error = holder.Error().Trim();
        holder.Dispose();
        return null;
    }

    internal static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Moves the tree under <paramref name="root"/> pass by pass until a pass finds nothing new. A process that will not
    /// move refuses the run, with <paramref name="why"/> after its pid.
    /// </summary>
    internal static void ForTree(IRunScopeHost host, int root, Func<IReadOnlyCollection<int>, bool> all, Func<int, bool> one, string what,
        Func<string>? why = null)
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
                        throw new SandboxStartException(NativeSandboxBackend.PreflightStatus, $"{NotContainedReason}{what} failed for process {Num(pid)}{why?.Invoke()}");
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

/// <summary>A run's scope; <paramref name="address"/> is the user manager the moves go to (null: none known, so no move).</summary>
internal sealed class ScopeSession(IRunScopeHost host, string unit, string? cgroup, IRunScopeHolder holder, string? address = null) : RunScopeSession
{
    private int _disposed;
    private string _lastError = "";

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

    public override void Attach(int pid)
    {
        if (address is null)
            throw new SandboxStartException(NativeSandboxBackend.PreflightStatus,
                $"{RunScopes.NotContainedReason}no systemd user manager address is known for moving into {unit}");
        RunScopes.ForTree(host, pid, Move, p => Move([p]), $"moving into {unit}",
            () => RunScopes.AttachFailedAdvice(address, _lastError));

        bool Move(IReadOnlyCollection<int> pids)
        {
            var result = host.Run(RunScopes.AttachArgs(address, unit, pids));
            if (result.ExitCode != 0) _lastError = result.Stderr.Trim();
            return result.ExitCode == 0;
        }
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

    public string? Variable(string name) => Environment.GetEnvironmentVariable(name);

    public bool PathExists(string path) => Path.Exists(path);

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
