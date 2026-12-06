using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Yawble.Core.Tasks;

namespace Yawble.Core.Integrations;

/// <summary>
/// Starts the person's programs the core runs for an integration (a CLI call, a local MCP server) as children the core
/// owns, so they end with the core whatever way it ends. They are the person's programs, never matched by name.
/// Windows: one Job Object of the core's own with KILL_ON_JOB_CLOSE and no other limit; each child is put in it right after
/// it starts (what it starts later is in it too). Its handle is never closed while the core runs, so when the core ends,
/// even by a crash, the system closes it and ends everything in the job.
/// Linux and macOS: each child leads its own process group (posix_spawn, <see cref="PosixSpawn"/>). When the core stops
/// (dispose, ProcessExit, an unhandled exception) each live group gets SIGTERM, then SIGKILL. For a hard kill of the core
/// (SIGKILL, where no code of ours runs) on Linux, each group's leader pid and start time are kept in a file in the data
/// folder, and the next core start ends the groups whose leader is still that same process (pgid and start time and boot
/// both match). PR_SET_PDEATHSIG is not used: posix_spawn cannot run prctl in the child, and the signal follows the thread
/// that started the child, which in .NET is a pool thread that may end at any time.
/// </summary>
public sealed class IntegrationProcesses : IDisposable
{
    private static readonly Lazy<IntegrationProcesses> SharedInstance = new(() => new IntegrationProcesses(shared: true));

    /// <summary>The core's own instance, for the life of the process.</summary>
    public static IntegrationProcesses Shared => SharedInstance.Value;

    /// <summary>The file in the data folder holding the live groups (Linux).</summary>
    public const string RecordFileName = "integration-groups";

    /// <summary>How long a group has between SIGTERM and SIGKILL when the core stops.</summary>
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly SafeFileHandle? _job;
    private readonly Dictionary<int, GroupChild> _groups = [];
    private readonly Dictionary<int, long> _startTimes = [];
    private string? _recordFile;
    private string? _bootId;
    private Action<string>? _log;
    private bool _ended;
    private bool _assignFailureLogged;

    /// <summary>An instance of its own (tests): its job or groups are ended by <see cref="Dispose"/>.</summary>
    public IntegrationProcesses(Action<string>? log = null) : this(shared: false) => _log = log;

    private IntegrationProcesses(bool shared)
    {
        if (OperatingSystem.IsWindows())
        {
            try { _job = KillOnCloseJob(); }
            catch (Win32Exception e) { _log?.Invoke($"integration processes: no job of their own ({e.Message}); they end only with their own exit"); }
            return;
        }
        if (!shared) return;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EndAll();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => EndAll();
    }

    /// <summary>The job handle (Windows), for tests to ask whether a process is in it.</summary>
    internal SafeFileHandle? Job => _job;

    /// <summary>
    /// The core's start: where the shared instance logs, and on Linux the record of live groups in the data folder; the
    /// groups a core before this one left there (it was killed) are ended first.
    /// </summary>
    public static void Configure(string dataDir, Action<string>? log)
    {
        var shared = Shared;
        shared._log = log;
        if (!OperatingSystem.IsLinux()) return;
        var file = Path.Combine(dataDir, RecordFileName);
        var bootId = ReadText("/proc/sys/kernel/random/boot_id")?.Trim();
        foreach (var pgid in EndLeftovers(file, bootId, pid => ReadText($"/proc/{pid}/stat"), PosixSpawn.SignalGroup, Thread.Sleep))
            log?.Invoke($"integration processes: ended process group {pgid}, left running by a core that did not stop");
        lock (shared._gate)
        {
            shared._recordFile = file;
            shared._bootId = bootId;
            shared.WriteRecord();
        }
    }

    /// <summary>
    /// Ends the groups a record file names whose leader is still the process recorded (same boot, a process with that pid
    /// leads group pgid, started at the recorded time): SIGTERM, then after a moment SIGKILL to those still there. The file
    /// is removed. Returns the groups ended.
    /// </summary>
    internal static List<int> EndLeftovers(string file, string? bootId, Func<int, string?> readStat, Action<int, int> signalGroup, Action<int> sleepMs)
    {
        var ended = new List<int>();
        string[] lines;
        try { lines = File.ReadAllLines(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ended; }
        if (bootId is null) { TryDelete(file); return ended; }
        var entries = new List<(int Pgid, long Start)>();
        foreach (var line in lines)
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3 || parts[0] != bootId) continue;
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pgid) || pgid <= 1) continue;
            if (!long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var start)) continue;
            entries.Add((pgid, start));
        }
        bool Same((int Pgid, long Start) e) => ParseStat(readStat(e.Pgid)) is { } s && s.Group == e.Pgid && s.StartTime == e.Start;
        foreach (var e in entries.Where(Same))
        {
            signalGroup(e.Pgid, PosixSpawn.SIGTERM);
            ended.Add(e.Pgid);
        }
        if (ended.Count > 0)
        {
            sleepMs((int)StopGrace.TotalMilliseconds);
            foreach (var e in entries.Where(e => ended.Contains(e.Pgid) && Same(e))) signalGroup(e.Pgid, PosixSpawn.SIGKILL);
        }
        TryDelete(file);
        return ended;
    }

    /// <summary>The process group and start time (clock ticks since boot) in a /proc/&lt;pid&gt;/stat line, or null.</summary>
    internal static (int Group, long StartTime)? ParseStat(string? stat)
    {
        if (stat is null) return null;
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        // After the name: state (field 3), ppid, pgrp (5), ... starttime (22).
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20) return null;
        return int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var group)
            && long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            ? (group, start) : null;
    }

    /// <summary>
    /// Starts a program as a child the core owns. Uses the start info's file name, ArgumentList, working directory, environment,
    /// and output encodings; its streams are always piped and no window is shown. A program that cannot start throws
    /// <see cref="Win32Exception"/>.
    /// </summary>
    public IntegrationChild Start(ProcessStartInfo psi)
    {
        lock (_gate) if (_ended) throw new InvalidOperationException("the core is stopping: no new program is started");
        psi.RedirectStandardInput = psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        if (!OperatingSystem.IsWindows())
        {
            var group = StartGroup(psi);
            if (group is not null) return group;
        }
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var child = new ProcessChild(process);
        process.Start();
        if (_job is not null && !AssignProcessToJobObject(_job, process.SafeHandle))
        {
            var error = Marshal.GetLastPInvokeError();
            lock (_gate)
            {
                if (!_assignFailureLogged) _log?.Invoke($"integration processes: could not put {Path.GetFileName(psi.FileName)} in the core's job (error {error}); it ends only with its own exit");
                _assignFailureLogged = true;
            }
        }
        child.Started();
        return child;
    }

    private GroupChild? StartGroup(ProcessStartInfo psi)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in psi.Environment) if (v is not null) env[k] = v;
        var cwd = string.IsNullOrEmpty(psi.WorkingDirectory) ? Environment.CurrentDirectory : psi.WorkingDirectory;
        PosixSpawn spawned;
        try
        {
            spawned = PosixSpawn.StartPiped(psi.FileName, psi.ArgumentList, cwd, env);
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return null; // an old libc: a plain child, ended with the core's own stop only through the caller
        }
        catch (IOException e)
        {
            throw new Win32Exception(e.Message);
        }
        var start = OperatingSystem.IsLinux() ? ParseStat(ReadText($"/proc/{spawned.Pid}/stat"))?.StartTime : null;
        var child = new GroupChild(spawned, psi.StandardOutputEncoding ?? Encoding.UTF8, psi.StandardErrorEncoding ?? Encoding.UTF8);
        lock (_gate)
        {
            _groups[child.Id] = child;
            if (start is { } s) _startTimes[child.Id] = s;
            WriteRecord();
        }
        _ = child.Ended.ContinueWith(_ => Forget(child.Id), TaskScheduler.Default);
        return child;
    }

    private void Forget(int pgid)
    {
        lock (_gate)
        {
            _startTimes.Remove(pgid);
            if (_groups.Remove(pgid)) WriteRecord();
        }
    }

    /// <summary>Writes the live groups to the record file (Linux, once configured). Under the lock.</summary>
    private void WriteRecord()
    {
        if (_recordFile is null || _bootId is null) return;
        try
        {
            if (_startTimes.Count == 0) { TryDelete(_recordFile); return; }
            var tmp = _recordFile + ".tmp";
            File.WriteAllLines(tmp, _startTimes.Select(kv => $"{_bootId} {kv.Key.ToString(CultureInfo.InvariantCulture)} {kv.Value.ToString(CultureInfo.InvariantCulture)}"));
            File.Move(tmp, _recordFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Ends every live child: Windows closes the job; elsewhere each group gets SIGTERM, then SIGKILL.</summary>
    private void EndAll()
    {
        List<GroupChild> live;
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
            live = [.. _groups.Values];
        }
        if (_job is not null) _job.Dispose(); // KILL_ON_JOB_CLOSE: everything in the job ends with the handle
        if (live.Count == 0) return;
        foreach (var c in live) PosixSpawn.SignalGroup(c.Id, PosixSpawn.SIGTERM);
        try { Task.WaitAll([.. live.Select(c => (Task)c.Ended)], StopGrace); } catch (AggregateException) { }
        // Every group, its leader gone or not: what it started may have ignored SIGTERM. While any process is in the
        // group its id is not given to a new process, so a group that is still there is still the child's own.
        foreach (var c in live) PosixSpawn.SignalGroup(c.Id, PosixSpawn.SIGKILL);
        lock (_gate)
        {
            _groups.Clear();
            _startTimes.Clear();
            WriteRecord();
        }
    }

    public void Dispose() => EndAll();

    private static string? ReadText(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static SafeFileHandle KillOnCloseJob()
    {
        var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) throw new Win32Exception();
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(job, 9, buffer, (uint)size))
            {
                var e = new Win32Exception();
                job.Dispose();
                throw e;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return job;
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
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, nint info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}

/// <summary>A program started by <see cref="IntegrationProcesses"/>: its pipes, its end, and a kill of everything it started.</summary>
public abstract class IntegrationChild : IDisposable
{
    public abstract int Id { get; }
    public abstract StreamWriter StandardInput { get; }
    /// <summary>Completes with the exit code when the program ends (its output may still be arriving).</summary>
    public abstract Task<int> Ended { get; }
    public virtual bool HasExited => Ended.IsCompleted;
    /// <summary>The exit code; <see cref="InvalidOperationException"/> before the program ended.</summary>
    public int ExitCode => Ended.IsCompleted ? Ended.Result : throw new InvalidOperationException("the program has not ended");
    /// <summary>Reads stdout and stderr a line at a time into the two callbacks; each gets null at the end of its stream.</summary>
    public abstract void BeginReading(Action<string?> stdout, Action<string?> stderr);
    /// <summary>Waits for the program to end and its output to be read.</summary>
    public abstract Task WaitForExitAsync(CancellationToken ct);
    /// <summary>As <see cref="WaitForExitAsync"/>, at most this long: whether it ended.</summary>
    public abstract bool WaitForExit(TimeSpan timeout);
    /// <summary>Kills the program and what it started (its tree on Windows, its process group elsewhere). Quiet when it has ended.</summary>
    public abstract void Kill();
    public abstract void Dispose();
}

/// <summary>A child started as a <see cref="Process"/> (Windows, or an old libc).</summary>
internal sealed class ProcessChild(Process process) : IntegrationChild
{
    private readonly TaskCompletionSource<int> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Called right after the start: the end is watched from here.</summary>
    public void Started()
    {
        process.Exited += (_, _) => SetEnded();
        if (process.HasExited) SetEnded();
    }

    private void SetEnded()
    {
        try { _ended.TrySetResult(process.ExitCode); }
        catch (InvalidOperationException) { _ended.TrySetResult(-1); }
    }

    public override int Id => process.Id;
    public override StreamWriter StandardInput => process.StandardInput;
    public override Task<int> Ended => _ended.Task;
    public override bool HasExited => process.HasExited;

    public override void BeginReading(Action<string?> stdout, Action<string?> stderr)
    {
        process.OutputDataReceived += (_, e) => stdout(e.Data);
        process.ErrorDataReceived += (_, e) => stderr(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public override Task WaitForExitAsync(CancellationToken ct) => process.WaitForExitAsync(ct);
    public override bool WaitForExit(TimeSpan timeout) => process.WaitForExit(timeout);

    public override void Kill()
    {
        try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
    }

    public override void Dispose() => process.Dispose();
}

/// <summary>A child leading its own process group (Linux, macOS).</summary>
internal sealed class GroupChild : IntegrationChild
{
    private readonly PosixSpawn _spawn;
    private readonly Encoding _out, _err;
    private readonly Task<int> _ended;
    private Task _drained = Task.CompletedTask;

    public GroupChild(PosixSpawn spawn, Encoding stdout, Encoding stderr)
    {
        _spawn = spawn;
        (_out, _err) = (stdout, stderr);
        StandardInput = new StreamWriter(spawn.Input!, new UTF8Encoding(false)) { AutoFlush = true };
        _ended = Task.Factory.StartNew(spawn.WaitForExit, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    public override int Id => _spawn.Pid;
    public override StreamWriter StandardInput { get; }
    public override Task<int> Ended => _ended;

    public override void BeginReading(Action<string?> stdout, Action<string?> stderr) =>
        _drained = Task.WhenAll(Read(_spawn.Output, _out, stdout), Read(_spawn.Error!, _err, stderr));

    private static Task Read(Stream stream, Encoding encoding, Action<string?> take) => Task.Factory.StartNew(() =>
    {
        try
        {
            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line) take(line);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        take(null);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public override async Task WaitForExitAsync(CancellationToken ct)
    {
        await _ended.WaitAsync(ct);
        await _drained.WaitAsync(ct);
    }

    public override bool WaitForExit(TimeSpan timeout) => Task.WhenAll(_ended, _drained).Wait(timeout);

    /// <summary>Signals the group while its leader has not been reaped (after that the pid may be another's).</summary>
    public void Signal(int signal)
    {
        if (!_ended.IsCompleted) PosixSpawn.SignalGroup(_spawn.Pid, signal);
    }

    public override void Kill() => Signal(PosixSpawn.SIGKILL);

    public override void Dispose()
    {
        try { StandardInput.Dispose(); } catch (IOException) { }
        _spawn.Dispose();
    }
}
