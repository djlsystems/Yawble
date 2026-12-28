using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Yawble.Core.Integrations;

namespace Yawble.Core.Tasks;

/// <summary>How a task process ended. <c>KilledBy</c>: timeout, person, or null.</summary>
public sealed record TaskProcessResult(int? ExitCode, bool TimedOut, string? KilledBy, long OutputBytes, bool Truncated, string Tail, string LogSha256, TimeSpan Duration);

public sealed class TaskProcessOptions
{
    public required string Program { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    public required string WorkingDirectory { get; init; }
    public required IReadOnlyDictionary<string, string> Environment { get; init; }
    public required TimeSpan Timeout { get; init; }
    public required string LogPath { get; init; }
    /// <summary>Values (of 8+ characters) redacted exactly from the log and the tail, besides the token shapes.</summary>
    public IReadOnlyList<string> SecretValues { get; init; } = [];
    /// <summary>The program names PATH among its variables: the child's PATH is kept as set, no folders are appended.</summary>
    public bool KeepPath { get; init; }
    public long LogCapBytes { get; init; } = 50L * 1024 * 1024;
    public int TailLines { get; init; } = 200;
    public int TailBytes { get; init; } = 32 * 1024;
    public TimeSpan KillGrace { get; init; } = TimeSpan.FromSeconds(2);
    /// <summary>Each line of output as it is logged (masked, without control sequences), in the order it was logged; it must not block.</summary>
    public Action<string>? OnLine { get; init; }
}

/// <summary>
/// Runs a task's program: never through a shell (<see cref="CliRunner.Prepare"/>), stdin closed,
/// no window, an environment that is exactly what the caller built, output streamed to a log file as it arrives (capped,
/// the cap never kills the process), a ring of the last lines for the wake-up, and the whole process tree killed on the
/// time limit or a cancel. On Windows the process lives in a Job Object with KILL_ON_JOB_CLOSE, so grandchildren that
/// detached from their parent die too, and so does everything if the app itself exits or crashes. On Linux and macOS
/// it is started with posix_spawn as the leader of its own process group (no setsid binary needed: macOS has none), and
/// the group is signalled with kill(2), TERM then KILL, so nothing is printed when it is already gone.
/// </summary>
public static class TaskProcess
{
    /// <summary>Values shorter than this are not masked in a task's log (they would mask ordinary words).</summary>
    public const int MinMaskedLength = 8;

    /// <summary>
    /// What to mask for one secret value: the value, and, since the log is masked a line at a time, each of its lines
    /// long enough to mask (a key file over several lines would otherwise never match as a whole).
    /// </summary>
    public static IEnumerable<string> MaskedParts(string value)
    {
        yield return value;
        foreach (var line in value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (line.Length >= MinMaskedLength && line != value) yield return line;
    }

    public static string Redact(string line, IReadOnlyList<string> secrets)
    {
        var text = CliRunner.Redact(line);
        // Longest first: a shorter secret inside a longer one must not leave the rest of the longer one showing.
        foreach (var s in secrets.Where(s => s.Length >= MinMaskedLength).OrderByDescending(s => s.Length))
            text = text.Replace(s, "[redacted]", StringComparison.Ordinal);
        return text;
    }

    /// <summary>The variables a task child gets besides the ones it names.</summary>
    public static readonly string[] BasicEnvironment =
    [
        "PATH", "PATHEXT", "SystemRoot", "SYSTEMROOT", "windir", "ComSpec", "TEMP", "TMP", "TMPDIR", "USERPROFILE", "HOME", "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA",
        "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "ProgramData", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432", "USERNAME", "USER",
        "COMPUTERNAME", "OS", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS", "LANG", "LC_ALL", "SHELL",
    ];

    /// <summary>Builds the child's whole environment: the basics and the named variables from <paramref name="read"/>; names that are not set are returned in <c>Missing</c>.</summary>
    public static (Dictionary<string, string> Env, List<string> Missing, List<string> SecretValues) BuildEnvironment(IEnumerable<string> names, Func<string, string?> read)
    {
        var env = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var b in BasicEnvironment) if (read(b) is { } v) env[b] = v;
        env["TERM"] = "dumb";
        env["CI"] = "1";
        env["NO_COLOR"] = "1";
        var missing = new List<string>();
        var secrets = new List<string>();
        foreach (var n in names)
        {
            if (read(n) is { } v) { env[n] = v; secrets.Add(v); }
            else missing.Add(n);
        }
        return (env, missing, secrets);
    }

    /// <summary>
    /// Windows: puts a folder first on the child's PATH whose az.cmd starts the Azure CLI's Python in UTF-8 mode, so an
    /// az that a script starts writes any character to its piped output (<see cref="CliRunner.AzureCliDirect"/> says
    /// why the installed az.cmd cannot). Nothing changes when the PATH has no Azure CLI or the folder cannot be written.
    /// </summary>
    public static void PutUtf8AzureCliFirst(Dictionary<string, string> env, string shimDir)
    {
        if (!OperatingSystem.IsWindows() || !env.TryGetValue("PATH", out var path)) return;
        string? python = null;
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string az;
            try { az = Path.Combine(dir.Trim('"'), "az.cmd"); }
            catch (ArgumentException) { continue; }
            if (!File.Exists(az)) continue;
            if (CliRunner.AzureCliDirect(az, []) is var (found, _)) python = found;
            break; // the first az on the PATH is the one a script would start
        }
        // cmd.exe expands % in a batch file's own lines: such a path is left to the installed az.cmd.
        if (python is null || python.Contains('%') || python.Contains('"')) return;
        try
        {
            Directory.CreateDirectory(shimDir);
            var file = Path.Combine(shimDir, "az.cmd");
            var text = $"@SET AZ_INSTALLER=MSI\r\n@\"{python}\" -X utf8 -IBm azure.cli %*\r\n";
            if (!File.Exists(file) || File.ReadAllText(file) != text) File.WriteAllText(file, text);
            env["PATH"] = shimDir + ";" + path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// A line of output as it is logged: without the terminal's control sequences (colours, erase-line) a program
    /// writes even to a pipe, which are noise to a reader of the log and to an agent.
    /// </summary>
    public static string Plain(string line) => line.Contains('\u001b') ? ControlSequence.Replace(line, "") : line;

    private static readonly System.Text.RegularExpressions.Regex ControlSequence =
        new(@"\u001b(?:\[[0-?]*[ -/]*[@-~]|\][^\u0007\u001b]*(?:\u0007|\u001b\\)?|[@-Z\\-_])", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The variables <see cref="BuildEnvironment"/> sets to fixed values for every child.</summary>
    public static readonly string[] RuntimeSet = ["TERM", "CI", "NO_COLOR"];

    /// <summary>
    /// Reads each binding's secret from its Connection, as a run starts. <c>Values</c> holds every value read (variable to value);
    /// <c>Problems</c> one value-free line per binding that cannot be read: the Connection is gone, needs reconnecting, or the field is
    /// empty. A run with any problem does not start.
    /// </summary>
    public static (Dictionary<string, string> Values, List<string> Problems) ReadBindings(IEnumerable<EnvBinding> bindings, Connections.ConnectionService? connections)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var b in bindings)
        {
            string? why = null;
            if (b.IsOpen) why = b.OpenText;
            else if (connections is null || !long.TryParse(b.ConnectionId, out var id)) why = "the Connection is not there";
            else if (connections.Brief(id) is not { } brief) why = "the Connection was removed";
            else if (brief.Status == "needs_reconnect") why = "the Connection needs reconnecting";
            else
            {
                try
                {
                    if (!connections.Secrets(id).TryGetValue(b.Field, out var v) || v.Length == 0) why = $"its field '{b.Field}' is empty";
                    else if (v.Trim().Length < MinMaskedLength) why = $"its field '{b.Field}' is shorter than {MinMaskedLength} characters, too short to be masked in the task's log";
                    else values[b.Name] = v;
                }
                catch (Credentials.CredentialStoreException) { why = "the Connection could not be read on this computer"; }
            }
            if (why is not null) problems.Add($"{b.Shown}: {why}");
        }
        return (values, problems);
    }

    /// <summary>The child's PATH: the lookup's folders are appended, unless the program names PATH itself (<see cref="TaskProcessOptions.KeepPath"/>).</summary>
    internal static void PrepareChildPath(IDictionary<string, string?> environment, TaskProcessOptions o, CliLookupHost host)
    {
        if (!o.KeepPath) CliLookup.ExtendChildPath(environment, o.Program, host);
    }

    public static async Task<TaskProcessResult> RunAsync(TaskProcessOptions o, CancellationToken cancel)
    {
        var psi = CliRunner.Prepare(o.Program, o.Args);
        psi.WorkingDirectory = o.WorkingDirectory;
        psi.Environment.Clear();
        foreach (var (k, v) in o.Environment) psi.Environment[k] = v;
        PrepareChildPath(psi.Environment, o, CliLookupHost.ForThisComputer);

        Directory.CreateDirectory(Path.GetDirectoryName(o.LogPath)!);
        var watch = Stopwatch.StartNew();
        // Unbuffered: each line is in the file as it arrives, so the live tail (host_task_status) shows it while the run goes on.
        using var log = new FileStream(o.LogPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0);
        var gate = new object();
        long written = 0, bytes = 0;
        var truncated = false;
        var tail = new LinkedList<string>();
        var tailBytes = 0;
        void Take(string? line)
        {
            if (line is null) return;
            var text = Redact(Plain(line), o.SecretValues);
            var data = Encoding.UTF8.GetBytes(text + "\n");
            lock (gate)
            {
                bytes += data.Length;
                if (written + data.Length <= o.LogCapBytes) { log.Write(data); written += data.Length; }
                else if (!truncated)
                {
                    truncated = true;
                    var note = Encoding.UTF8.GetBytes($"log cut at {o.LogCapBytes / (1024 * 1024)} MB (the process keeps running until it ends or hits its time limit)\n");
                    log.Write(note);
                }
                o.OnLine?.Invoke(text);
                tail.AddLast(text);
                tailBytes += data.Length;
                while (tail.Count > o.TailLines || (tailBytes > o.TailBytes && tail.Count > 1))
                {
                    tailBytes -= Encoding.UTF8.GetByteCount(tail.First!.Value) + 1;
                    tail.RemoveFirst();
                }
            }
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(o.Timeout);
        string? killedBy = null;
        int? exit = null;
        if (!OperatingSystem.IsWindows() && SpawnInOwnGroup(psi, o, Take) is { } spawned)
        {
            using (spawned.Child)
            {
                try
                {
                    exit = await spawned.Exit.WaitAsync(limit.Token);
                }
                catch (OperationCanceledException)
                {
                    killedBy = cancel.IsCancellationRequested ? "person" : "timeout";
                    PosixSpawn.SignalGroup(spawned.Child.Pid, PosixSpawn.SIGTERM);
                    try { await spawned.Exit.WaitAsync(o.KillGrace); } catch (TimeoutException) { }
                    PosixSpawn.SignalGroup(spawned.Child.Pid, PosixSpawn.SIGKILL);
                    try { await spawned.Exit.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
                }
                // Anything that outlived the process but is still in its group goes with it: nothing is left behind.
                PosixSpawn.SignalGroup(spawned.Child.Pid, PosixSpawn.SIGKILL);
                // The rest of the output; bounded, since a descendant that left the group could hold the pipe open.
                try { await spawned.Drained.WaitAsync(TimeSpan.FromSeconds(5)); } catch (TimeoutException) { }
            }
        }
        else
        {
            using var tree = ProcessTree.Create();
            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) => Take(e.Data);
            process.ErrorDataReceived += (_, e) => Take(e.Data);
            process.Start();
            tree.Adopt(process);
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                killedBy = cancel.IsCancellationRequested ? "person" : "timeout";
                await tree.KillAsync(process, o.KillGrace);
                try { process.WaitForExit(5000); } catch (InvalidOperationException) { }
            }
            // Anything that outlived the process but is still in its tree goes with it: nothing is left behind.
            if (killedBy is null) tree.KillRemaining();

            try { if (process.HasExited) exit = process.ExitCode; } catch (InvalidOperationException) { }
        }
        string tailText;
        lock (gate)
        {
            log.Flush();
            tailText = string.Join('\n', tail);
        }
        log.Dispose();
        var sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(o.LogPath))).ToLowerInvariant();
        return new TaskProcessResult(killedBy is null ? exit : null, killedBy == "timeout", killedBy, bytes, truncated, tailText, sha, watch.Elapsed);
    }

    /// <summary>
    /// Linux and macOS: the program started with posix_spawn as the leader of its own process group, its output read a
    /// line at a time into <paramref name="take"/>. Null when this libc cannot (an old glibc without
    /// posix_spawn_file_actions_addchdir_np): the caller falls back to a Process and <see cref="PosixGroup"/>.
    /// </summary>
    private static (PosixSpawn Child, Task<int> Exit, Task Drained)? SpawnInOwnGroup(ProcessStartInfo psi, TaskProcessOptions o, Action<string?> take)
    {
        PosixSpawn child;
        try
        {
            child = PosixSpawn.Start(psi.FileName, psi.ArgumentList, o.WorkingDirectory, o.Environment);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
        var exit = Task.Factory.StartNew(child.WaitForExit, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var drained = Task.Factory.StartNew(() =>
        {
            try
            {
                using var reader = new StreamReader(child.Output, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
                while (reader.ReadLine() is { } line) take(line);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return (child, exit, drained);
    }
}

/// <summary>A Job Object (Windows) or a process group (elsewhere) holding one task process and everything it starts.</summary>
internal abstract class ProcessTree : IDisposable
{
    public static ProcessTree Create() => OperatingSystem.IsWindows() ? new WindowsJob() : new PosixGroup();

    /// <summary>Puts a just-started process in the tree. (A grandchild started in the instants before this is not covered.)</summary>
    public abstract void Adopt(Process process);
    public abstract Task KillAsync(Process process, TimeSpan grace);
    /// <summary>Kills what is still running in the tree after the main process exited.</summary>
    public abstract void KillRemaining();
    public abstract void Dispose();
}

internal sealed class WindowsJob : ProcessTree
{
    private nint _job;

    public WindowsJob()
    {
        _job = CreateJobObjectW(0, null);
        if (_job == 0) throw new Win32Exception();
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(_job, 9, buffer, (uint)size)) throw new Win32Exception();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public override void Adopt(Process process)
    {
        if (!AssignProcessToJobObject(_job, process.Handle)) throw new Win32Exception();
    }

    public override Task KillAsync(Process process, TimeSpan grace)
    {
        if (_job != 0) TerminateJobObject(_job, 1);
        return Task.CompletedTask;
    }

    public override void KillRemaining()
    {
        if (_job != 0) TerminateJobObject(_job, 1);
    }

    public override void Dispose()
    {
        if (_job == 0) return;
        CloseHandle(_job); // KILL_ON_JOB_CLOSE: whatever is left dies with the handle
        _job = 0;
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(nint job, int infoClass, nint info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(nint job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(nint job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

/// <summary>
/// The fallback on a libc that cannot posix_spawn into a new process group (see <see cref="TaskProcess"/>): the process
/// shares the app's group, so its tree is the descendants .NET finds at kill time (a grandchild that already detached
/// to init is out of reach). The normal path signals the task's own group instead.
/// </summary>
internal sealed class PosixGroup : ProcessTree
{
    private Process? _process;

    public override void Adopt(Process process) => _process = process;

    public override async Task KillAsync(Process process, TimeSpan grace)
    {
        Kill();
        try
        {
            using var wait = new CancellationTokenSource(grace);
            await process.WaitForExitAsync(wait.Token);
        }
        catch (OperationCanceledException) { }
    }

    public override void KillRemaining() { }

    public override void Dispose() { }

    private void Kill()
    {
        try { _process?.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or NotSupportedException) { }
    }
}
