using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yawble.Core.Launch;

/// <summary>
/// This computer's processes for the run marker. Windows: OpenProcess, its creation time (GetProcessTimes), image name and
/// private commit; ending one opens it once, checks its creation time on that handle and ends it through the same handle,
/// so a pid reused in between is never ended. Linux and macOS: the runtime's process view; the creation time is checked
/// just before the kill.
/// </summary>
public sealed class SystemRunProcessOs : IRunProcessOs
{
    public static SystemRunProcessOs Instance { get; } = new();

    public int Self { get; } = Environment.ProcessId;

    public RunOsProcess? Find(int pid)
    {
        if (pid <= 0) return null;
        if (OperatingSystem.IsWindows()) return WindowsProcesses.Find(pid);
        try
        {
            using var p = Process.GetProcessById(pid);
            var started = new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero);
            var memory = p.PrivateMemorySize64;
            if (memory <= 0) memory = p.WorkingSet64;
            return new RunOsProcess(pid, started, p.ProcessName, memory);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    public IReadOnlyList<int> Descendants(int pid)
    {
        IEnumerable<(int Pid, int Parent)> table;
        if (OperatingSystem.IsWindows()) table = WindowsProcesses.Snapshot();
        else if (OperatingSystem.IsMacOS()) table = MacProcessTable.Instance.List().Select(p => (p.Pid, p.ParentPid));
        else table = LinuxTable();
        var children = table.ToLookup(p => p.Parent, p => p.Pid);
        var found = new List<int>();
        var seen = new HashSet<int> { pid };
        var queue = new Queue<(int Pid, DateTimeOffset Started)>();
        if (Find(pid) is { } root) queue.Enqueue((pid, root.StartedAt));
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in children[parent.Pid])
            {
                if (!seen.Add(child) || child == Self) continue;
                // A child that started before its parent is not its child: the parent's pid was reused.
                if (Find(child) is not { } c || c.StartedAt < parent.Started - RunProcessKeeper.SameStart) continue;
                found.Add(child);
                queue.Enqueue((child, c.StartedAt));
            }
        }
        return found;
    }

    public bool End(int pid, DateTimeOffset startedAt)
    {
        if (pid <= 4 || pid == Self) return false;
        if (OperatingSystem.IsWindows()) return WindowsProcesses.End(pid, startedAt);
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!RunProcessKeeper.Same(new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero), startedAt)) return true;
            p.Kill();
            p.WaitForExit(2000);
            return true;
        }
        catch (ArgumentException)
        {
            return true; // gone
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return Find(pid) is not { } now || !RunProcessKeeper.Same(now.StartedAt, startedAt);
        }
    }

    private static IEnumerable<(int Pid, int Parent)> LinuxTable()
    {
        var list = new List<(int, int)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var p)) continue;
                string? stat;
                try { stat = File.ReadAllText(dir + "/stat"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                if (ProcStat.Parent(stat) is { } parent) list.Add((p, parent));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return list;
    }
}

[SupportedOSPlatform("windows")]
internal static class WindowsProcesses
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessTerminate = 0x0001;
    private const uint Synchronize = 0x00100000;
    private const uint StillActive = 259;
    private const uint Th32csSnapProcess = 0x00000002;

    public static RunOsProcess? Find(int pid)
    {
        using var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h.IsInvalid) return null;
        if (!GetExitCodeProcess(h, out var code) || code != StillActive) return null;
        if (CreationTime(h) is not { } started) return null;
        return new RunOsProcess(pid, started, ImageName(h) ?? "?", PrivateBytes(h));
    }

    public static bool End(int pid, DateTimeOffset startedAt)
    {
        using var h = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate | Synchronize, false, pid);
        if (h.IsInvalid)
        {
            // ERROR_INVALID_PARAMETER: no such process. Anything else (access denied): it could not be ended.
            return Marshal.GetLastPInvokeError() == 87;
        }
        if (!GetExitCodeProcess(h, out var code) || code != StillActive) return true;
        if (CreationTime(h) is not { } started || !RunProcessKeeper.Same(started, startedAt)) return true;
        if (!TerminateProcess(h, 1)) return GetExitCodeProcess(h, out code) && code != StillActive;
        WaitForSingleObject(h, 2000);
        return true;
    }

    public static IEnumerable<(int Pid, int Parent)> Snapshot()
    {
        var list = new List<(int, int)>();
        using var snap = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snap.IsInvalid) return list;
        var entry = new ProcessEntry32 { dwSize = (uint)Marshal.SizeOf<ProcessEntry32>() };
        if (!Process32FirstW(snap, ref entry)) return list;
        do list.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID));
        while (Process32NextW(snap, ref entry));
        return list;
    }

    private static DateTimeOffset? CreationTime(SafeProcessHandle h) =>
        GetProcessTimes(h, out var created, out _, out _, out _) ? DateTimeOffset.FromFileTime(created).ToUniversalTime() : null;

    private static string? ImageName(SafeProcessHandle h)
    {
        var buffer = new StringBuilder(1024);
        var size = buffer.Capacity;
        return QueryFullProcessImageNameW(h, 0, buffer, ref size) ? Path.GetFileNameWithoutExtension(buffer.ToString(0, size)) : null;
    }

    private static long PrivateBytes(SafeProcessHandle h)
    {
        var counters = new ProcessMemoryCountersEx { cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx>() };
        return K32GetProcessMemoryInfo(h, ref counters, counters.cb) ? (long)counters.PrivateUsage : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx
    {
        public uint cb, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, int flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle process, ref ProcessMemoryCountersEx counters, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry32 entry);
}
