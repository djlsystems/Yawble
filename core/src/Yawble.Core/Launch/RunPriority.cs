using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Yawble.Core.Launch;

/// <summary>
/// Runs start below normal priority, so the person's own apps go first. The backends call <see cref="Lower"/> once per
/// spawn, on the run's first process before (Windows) or right after (Linux, macOS) it starts its work; everything that
/// process starts inherits the priority. This is the only OS-specific part of it.
/// </summary>
public interface IRunPriority
{
    /// <summary>Lowers <paramref name="pid"/>'s priority; false when the OS refused (the run goes on at its priority).</summary>
    bool Lower(int pid);
}

public static class RunPriority
{
    /// <summary>Linux and macOS: the nice value a run starts at.</summary>
    public const int Nice = 10;

    /// <summary>Windows: BELOW_NORMAL_PRIORITY_CLASS.</summary>
    public const uint BelowNormalPriorityClass = 0x00004000;

    /// <summary>This host's way of lowering a run.</summary>
    public static IRunPriority ForThisHost { get; } = OperatingSystem.IsWindows() ? new WindowsRunPriority() : new PosixRunPriority();
}

/// <summary>
/// Windows: BELOW_NORMAL_PRIORITY_CLASS on the run's wxc-exec while it is still suspended. A process of a below-normal
/// class starts its children below normal too (CreateProcess without a priority flag inherits it).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsRunPriority : IRunPriority
{
    public bool Lower(int pid)
    {
        using var process = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, (uint)pid);
        return !process.IsInvalid && SetPriorityClass(process, RunPriority.BelowNormalPriorityClass);
    }

    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(SafeProcessHandle process, uint priorityClass);
}

/// <summary>
/// Linux and macOS: nice +<see cref="RunPriority.Nice"/> on the run's first process (setpriority), right after the
/// spawn; what it starts from then on inherits it. On Linux, what that process already started by then is lowered too
/// (its descendants in /proc), so no early child keeps the normal priority.
/// </summary>
public sealed class PosixRunPriority(Func<int, IReadOnlyList<int>>? descendants = null) : IRunPriority
{
    private readonly Func<int, IReadOnlyList<int>> _descendants = descendants
        ?? (OperatingSystem.IsLinux() ? new SystemRunScopeHost().Descendants : _ => []);

    public bool Lower(int pid)
    {
        var lowered = SetPriority(PrioProcess, (uint)pid, RunPriority.Nice) == 0;
        foreach (var child in _descendants(pid)) SetPriority(PrioProcess, (uint)child, RunPriority.Nice);
        return lowered;
    }

    private const int PrioProcess = 0;

    [DllImport("libc", EntryPoint = "setpriority", SetLastError = true)]
    private static extern int SetPriority(int which, uint who, int prio);
}
