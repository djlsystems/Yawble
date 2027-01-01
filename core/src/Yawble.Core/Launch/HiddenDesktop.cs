using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Yawble.Core.Launch;

/// <summary>
/// Whom a process is started for. A member's run (an agent CLI in the sandbox, and everything it starts) never opens a
/// window where the person sees it; a host run (a program the person approved, Tasks/TaskProcess.cs) is the person's own
/// and stays on their desktop. The choice is made by this, never by the program's name.
/// </summary>
public enum RunOwner
{
    Member,
    Host,
}

/// <summary>A visible top-level window on a run's hidden desktop: who showed it and what it says, when that can be read.</summary>
public sealed record DesktopWindow(int ProcessId, string? Program, string? Title, string? Text);

/// <summary>Which kind of user object an access grant is for.</summary>
public enum DesktopObjectKind
{
    Station,
    Desktop,
}

/// <summary>
/// The Win32 calls behind <see cref="HiddenDesktops"/> (window station, desktop, their access lists, the windows on a
/// desktop). The tests use a fake: no test makes a real desktop or window.
/// </summary>
public interface IDesktopApi
{
    /// <summary>
    /// A new unnamed window station (not the interactive one), and the name Windows gave it. Windows refuses a named station
    /// to a user who is not an administrator (Access is denied), so it is never given one. Throws <see cref="Win32Exception"/>.
    /// </summary>
    nint CreateStation(out string name);

    /// <summary>A new desktop of this name in <paramref name="station"/>. Throws <see cref="Win32Exception"/>.</summary>
    nint CreateDesktop(nint station, string name);

    /// <summary>Adds an allow entry for each SID (string form) to the object's access list. Throws <see cref="Win32Exception"/>.</summary>
    void Grant(nint handle, DesktopObjectKind kind, IReadOnlyList<string> sids);

    /// <summary>
    /// Labels the object low integrity (no write up from low), so an app container's process, which runs at low integrity,
    /// may use it; a new object is medium. Throws <see cref="Win32Exception"/>.
    /// </summary>
    void LabelLowIntegrity(nint handle);

    /// <summary>The visible top-level windows on <paramref name="desktop"/>.</summary>
    IReadOnlyList<DesktopWindow> ShownWindows(nint desktop);

    void CloseDesktop(nint desktop);

    void CloseStation(nint station);
}

/// <summary>
/// Windows: the hidden desktops member runs start on. One window station for this core's member runs (made with the first
/// run, closed with the last; unnamed, so Windows names it for the sign-in session and two cores may share it), and one
/// desktop in it per run, named with this core's prefix so two cores' desktops never meet, so a window, message box or error dialog a run opens lands
/// there and never on the person's Default desktop, and the windows found on a run's desktop are that run's own. The
/// processes a run starts inherit its desktop. A sandboxed run is in an app container, whose processes may use a window
/// station or desktop only when its access list allows app packages: both get an allow entry for ALL APPLICATION PACKAGES
/// and ALL RESTRICTED APPLICATION PACKAGES (every container SID is in one of them) and a low integrity label (the
/// container's token is low integrity), or the run's process cannot start.
/// When the station or desktop cannot be made, the member run is refused with the reason (never started on the
/// person's desktop instead).
/// </summary>
public sealed class HiddenDesktops
{
    public const string AllApplicationPackages = "S-1-15-2-1";
    public const string AllRestrictedApplicationPackages = "S-1-15-2-2";

    /// <summary>The SIDs the station and every desktop grant access to.</summary>
    public static IReadOnlyList<string> AppContainerSids { get; } = [AllApplicationPackages, AllRestrictedApplicationPackages];

    /// <summary>The start failure's status when the hidden desktop cannot be made (the core's own; the sandbox was not called).</summary>
    public const int NotStartedStatus = 12;

    public const string NotStartedReason =
        "not started: a member run opens its windows on a hidden desktop, and that desktop could not be made: ";

    private readonly IDesktopApi _api;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private nint _station;
    private int _users;
    private long _next;

    public HiddenDesktops(IDesktopApi api, string desktopPrefix, Action<string>? log = null)
    {
        _api = api;
        DesktopPrefix = desktopPrefix;
        _log = log;
    }

    /// <summary>This core's member runs, on Windows: desktops named for this process, so two cores never share one.</summary>
    [SupportedOSPlatform("windows")]
    public static HiddenDesktops ForThisComputer(Action<string>? log = null) =>
        new(new Win32DesktopApi(), $"yawble-runs-{Environment.ProcessId}", log);

    /// <summary>The start of every run desktop's name ("prefix-run-N").</summary>
    public string DesktopPrefix { get; }

    /// <summary>The name Windows gave the open station; null while none is open.</summary>
    public string? StationName { get; private set; }

    /// <summary>How many runs hold a desktop now.</summary>
    public int InUse
    {
        get { lock (_lock) return _users; }
    }

    /// <summary>
    /// The desktop a run of <paramref name="owner"/> starts on: a new hidden one for a member's run, null (the person's
    /// own desktop, unchanged) for a host run. Throws <see cref="SandboxStartException"/> when a member's cannot be made.
    /// </summary>
    public RunDesktop? For(RunOwner owner)
    {
        if (owner != RunOwner.Member) return null;
        lock (_lock)
        {
            var desktop = (nint)0;
            var madeStation = false;
            try
            {
                if (_station == 0)
                {
                    _station = _api.CreateStation(out var stationName);
                    StationName = stationName;
                    madeStation = true;
                    _api.Grant(_station, DesktopObjectKind.Station, AppContainerSids);
                    _api.LabelLowIntegrity(_station);
                }
                var name = DesktopPrefix + "-run-" + ++_next;
                desktop = _api.CreateDesktop(_station, name);
                _api.Grant(desktop, DesktopObjectKind.Desktop, AppContainerSids);
                _api.LabelLowIntegrity(desktop);
                _users++;
                return new RunDesktop(this, desktop, StationName + "\\" + name);
            }
            catch (Win32Exception e)
            {
                if (desktop != 0) _api.CloseDesktop(desktop);
                if ((madeStation || _users == 0) && _station != 0)
                {
                    _api.CloseStation(_station);
                    _station = 0;
                    StationName = null;
                }
                _log?.Invoke("the hidden desktop for a member run could not be made: " + e.Message);
                throw new SandboxStartException(NotStartedStatus, NotStartedReason + e.Message);
            }
        }
    }

    internal IReadOnlyList<DesktopWindow> Windows(nint desktop) => _api.ShownWindows(desktop);

    internal void Release(nint desktop)
    {
        lock (_lock)
        {
            _api.CloseDesktop(desktop);
            if (--_users > 0 || _station == 0) return;
            _api.CloseStation(_station);
            _station = 0;
            StationName = null;
        }
    }
}

/// <summary>One run's hidden desktop. <see cref="Name"/> is what STARTUPINFO.lpDesktop carries ("station\desktop").</summary>
public sealed class RunDesktop : IDisposable
{
    private readonly HiddenDesktops _owner;
    private readonly nint _handle;
    private int _released;

    internal RunDesktop(HiddenDesktops owner, nint handle, string name)
    {
        _owner = owner;
        _handle = handle;
        Name = name;
    }

    public string Name { get; }

    /// <summary>The one line naming what the run's windows show (<see cref="ShownWindows.Line"/>); null when none is shown or it cannot be read.</summary>
    public string? Shown()
    {
        if (Volatile.Read(ref _released) != 0) return null;
        try
        {
            return ShownWindows.Line(_owner.Windows(_handle));
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) _owner.Release(_handle);
    }
}

/// <summary>A live run that can say what its windows show (the supervisor asks at a timeout or idle stop, before the kill).</summary>
public interface IShownWindows
{
    string? WindowsShown();
}

public static class ShownWindows
{
    /// <summary>The longest line the run's output and end reason get.</summary>
    public const int MaxLength = 500;

    /// <summary>
    /// One line for the windows a run showed: "electron.exe showed: Error launching app: Unable to find ..." (title, then
    /// text), several joined with " | "; null when no window has a title or text to read.
    /// </summary>
    public static string? Line(IReadOnlyList<DesktopWindow> windows)
    {
        var parts = new List<string>();
        foreach (var w in windows)
        {
            var said = new[] { Clean(w.Title), Clean(w.Text) }.Where(s => s.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            if (said.Count == 0) continue;
            var program = Clean(w.Program);
            parts.Add($"{(program.Length > 0 ? program : $"process {w.ProcessId}")} showed: {string.Join(": ", said)}");
        }
        if (parts.Count == 0) return null;
        var line = string.Join(" | ", parts.Distinct(StringComparer.Ordinal));
        return line.Length <= MaxLength ? line : line[..(MaxLength - 1)] + "…";
    }

    /// <summary>The run's end reason with the shown windows' line after it (unchanged when nothing was shown).</summary>
    public static string? WithShown(string? reason, string? shown) =>
        string.IsNullOrEmpty(shown) ? reason : string.IsNullOrEmpty(reason) ? shown : reason + "; " + shown;

    private static string Clean(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "" : string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>
/// A member run's process with its hidden desktop: the desktop is released after the process is disposed. The run's
/// processes are listed by the process inside (its job), where that can.
/// </summary>
internal sealed class DesktopSandboxProcess(ISandboxProcess inner, RunDesktop desktop) : ISandboxProcess, IShownWindows, IRunProcessSource
{
    public IReadOnlyList<int>? RunProcessIds() => (inner as IRunProcessSource)?.RunProcessIds();

    public int Id => inner.Id;
    public Stream? Output => inner.Output;
    public Stream? Error => inner.Error;
    public Stream? Input => inner.Input;

    public RunDesktop Desktop => desktop;

    public SandboxExit? TryWait() => inner.TryWait();

    public void Kill() => inner.Kill();

    public void KillForTimeout() => inner.KillForTimeout();

    public void Resize(PtySize size) => inner.Resize(size);

    public string? WindowsShown() => desktop.Shown();

    public void Dispose()
    {
        try
        {
            inner.Dispose();
        }
        finally
        {
            desktop.Dispose();
        }
    }
}

/// <summary>The real Win32 calls (user32, advapi32). Used only by the running core, never by a test.</summary>
[SupportedOSPlatform("windows")]
internal sealed class Win32DesktopApi : IDesktopApi
{
    // A desktop is made in the calling process's window station, so the process switches to the run station for the
    // call; one switch at a time.
    private static readonly Lock s_switch = new();

    private const uint WinstaAllAccess = 0x037F;
    private const uint DesktopAllAccess = 0x01FF;
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint WriteOwner = 0x00080000;
    private const int SeWindowObject = 7;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint LabelSecurityInformation = 0x00000010;
    private const int GrantAccess = 1;
    private const int TrusteeIsSid = 0;
    private const int TrusteeIsWellKnownGroup = 5;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int UoiName = 2;

    public nint CreateStation(out string name)
    {
        // Unnamed: a named station is refused (Access is denied) to a user who is not an administrator.
        // WRITE_OWNER: setting the integrity label needs it.
        var station = CreateWindowStationW(null, 0, WinstaAllAccess | ReadControl | WriteDac | WriteOwner, IntPtr.Zero);
        if (station == 0) throw new Win32Exception();
        var buffer = new StringBuilder(256);
        if (!GetUserObjectInformationW(station, UoiName, buffer, buffer.Capacity * 2, out _))
        {
            var error = Marshal.GetLastPInvokeError();
            CloseWindowStation(station);
            throw new Win32Exception(error);
        }
        name = buffer.ToString();
        return station;
    }

    public nint CreateDesktop(nint station, string name)
    {
        lock (s_switch)
        {
            var own = GetProcessWindowStation();
            if (!SetProcessWindowStation(station)) throw new Win32Exception();
            nint desktop;
            int error;
            try
            {
                desktop = CreateDesktopW(name, IntPtr.Zero, IntPtr.Zero, 0, DesktopAllAccess | ReadControl | WriteDac | WriteOwner, IntPtr.Zero);
                error = Marshal.GetLastPInvokeError();
            }
            finally
            {
                SetProcessWindowStation(own);
            }
            if (desktop == 0) throw new Win32Exception(error);
            return desktop;
        }
    }

    public void Grant(nint handle, DesktopObjectKind kind, IReadOnlyList<string> sids)
    {
        var mask = (kind == DesktopObjectKind.Station ? WinstaAllAccess : DesktopAllAccess) | ReadControl;
        var sidPtrs = new List<IntPtr>();
        IntPtr descriptor = IntPtr.Zero, newAcl = IntPtr.Zero;
        try
        {
            var rc = GetSecurityInfo(handle, SeWindowObject, DaclSecurityInformation, IntPtr.Zero, IntPtr.Zero, out var dacl, IntPtr.Zero, out descriptor);
            if (rc != 0) throw new Win32Exception(rc);
            var entries = new ExplicitAccess[sids.Count];
            for (var i = 0; i < sids.Count; i++)
            {
                if (!ConvertStringSidToSidW(sids[i], out var sid)) throw new Win32Exception();
                sidPtrs.Add(sid);
                entries[i] = new ExplicitAccess
                {
                    AccessPermissions = mask,
                    AccessMode = GrantAccess,
                    Inheritance = 0,
                    Trustee = new Trustee { TrusteeForm = TrusteeIsSid, TrusteeType = TrusteeIsWellKnownGroup, Name = sid },
                };
            }
            rc = SetEntriesInAclW(entries.Length, entries, dacl, out newAcl);
            if (rc != 0) throw new Win32Exception(rc);
            rc = SetSecurityInfo(handle, SeWindowObject, DaclSecurityInformation, IntPtr.Zero, IntPtr.Zero, newAcl, IntPtr.Zero);
            if (rc != 0) throw new Win32Exception(rc);
        }
        finally
        {
            foreach (var sid in sidPtrs) LocalFree(sid);
            if (newAcl != IntPtr.Zero) LocalFree(newAcl);
            if (descriptor != IntPtr.Zero) LocalFree(descriptor);
        }
    }

    public void LabelLowIntegrity(nint handle)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;;NW;;;LW)", 1, out var descriptor, IntPtr.Zero))
            throw new Win32Exception();
        try
        {
            if (!GetSecurityDescriptorSacl(descriptor, out _, out var sacl, out _)) throw new Win32Exception();
            var rc = SetSecurityInfo(handle, SeWindowObject, LabelSecurityInformation, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, sacl);
            if (rc != 0) throw new Win32Exception(rc);
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    public IReadOnlyList<DesktopWindow> ShownWindows(nint desktop)
    {
        // On a thread of its own, set to the run's desktop: nothing of the caller's thread changes.
        List<DesktopWindow> found = [];
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try
            {
                SetThreadDesktop(desktop);
                var windows = new List<nint>();
                EnumWindowsProc collect = (hwnd, _) =>
                {
                    if (IsWindowVisible(hwnd)) windows.Add(hwnd);
                    return true;
                };
                EnumDesktopWindows(desktop, collect, IntPtr.Zero);
                GC.KeepAlive(collect);
                foreach (var hwnd in windows)
                {
                    GetWindowThreadProcessId(hwnd, out var pid);
                    found.Add(new DesktopWindow((int)pid, ProgramOf(pid), TextOf(hwnd), StaticTextOf(hwnd)));
                }
            }
            catch (Exception e)
            {
                failed = e;
            }
        })
        { IsBackground = true, Name = "hidden-desktop-windows" };
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5))) throw new TimeoutException("reading the run's windows took over 5 s");
        if (failed is not null) throw new InvalidOperationException("reading the run's windows failed: " + failed.Message, failed);
        return found;
    }

    public void CloseDesktop(nint desktop) => CloseDesktopNative(desktop);

    public void CloseStation(nint station) => CloseWindowStation(station);

    private static string? ProgramOf(uint pid)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == 0) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageNameW(process, 0, buffer, ref size) ? Path.GetFileName(buffer.ToString()) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static string? TextOf(nint hwnd)
    {
        var buffer = new StringBuilder(512);
        return GetWindowTextW(hwnd, buffer, buffer.Capacity) > 0 ? buffer.ToString() : null;
    }

    /// <summary>A message box's text is in its Static child controls.</summary>
    private static string? StaticTextOf(nint hwnd)
    {
        var texts = new List<string>();
        EnumWindowsProc collect = (child, _) =>
        {
            var cls = new StringBuilder(64);
            if (GetClassNameW(child, cls, cls.Capacity) > 0 && string.Equals(cls.ToString(), "Static", StringComparison.OrdinalIgnoreCase)
                && TextOf(child) is { Length: > 0 } t)
                texts.Add(t);
            return true;
        };
        EnumChildWindows(hwnd, collect, IntPtr.Zero);
        GC.KeepAlive(collect);
        return texts.Count == 0 ? null : string.Join(' ', texts);
    }

    private delegate bool EnumWindowsProc(nint hwnd, IntPtr param);

    [StructLayout(LayoutKind.Sequential)]
    private struct Trustee
    {
        public IntPtr MultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public IntPtr Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExplicitAccess
    {
        public uint AccessPermissions;
        public int AccessMode;
        public uint Inheritance;
        public Trustee Trustee;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowStationW(string? name, uint flags, uint access, IntPtr attributes);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, StringBuilder info, int length, out int needed);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateDesktopW(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr attributes);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetProcessWindowStation();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessWindowStation(nint station);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "CloseDesktop")]
    private static extern bool CloseDesktopNative(nint desktop);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseWindowStation(nint station);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDesktopWindows(nint desktop, EnumWindowsProc callback, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder name, int max);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityInfo(nint handle, int type, uint info, IntPtr owner, IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll")]
    private static extern int SetSecurityInfo(nint handle, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetEntriesInAclW(int count, [In] ExplicitAccess[] entries, IntPtr oldAcl, out IntPtr newAcl);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSidToSidW(string sid, out IntPtr result);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl, uint revision, out IntPtr descriptor, IntPtr size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetSecurityDescriptorSacl(IntPtr descriptor, out bool present, out IntPtr sacl, out bool defaulted);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(nint process, uint flags, StringBuilder name, ref int size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
