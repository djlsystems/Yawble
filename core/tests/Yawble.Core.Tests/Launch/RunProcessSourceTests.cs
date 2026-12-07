using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The native sandbox's process hands the run marker its Linux scope's processes, and a pseudo console whose close does
/// not return in time is logged. Fakes only: no scope, cgroup, console or program is made.
/// </summary>
public sealed class RunProcessSourceTests
{
    private sealed class CgroupHost(string? procs) : IRunScopeHost
    {
        public List<string> Read { get; } = [];
        public bool OnPath(string name) => true;
        public RunScopeCommandResult Run(IReadOnlyList<string> argv) => new(0, "", "");
        public IRunScopeHolder StartHolder(IReadOnlyList<string> argv) => throw new NotSupportedException();
        public string? ReadFile(string path) { Read.Add(path); return procs; }
        public IReadOnlyList<int> Descendants(int pid) => throw new InvalidOperationException("the scope's cgroup is read, not the tree");
        public bool Exists(int pid) => false;
    }

    private sealed class NoHolder : IRunScopeHolder
    {
        public string? ReadLine(TimeSpan timeout) => null;
        public string Error() => "";
        public void Dispose() { }
    }

    private sealed class OtherSession : RunScopeSession;

    private static ScopeSession Scope(IRunScopeHost host, string? cgroup) =>
        new(host, "yawble-run-1-1.scope", cgroup, new NoHolder());

    /// <summary>
    /// The console host's pid is read through kernel32 (ReadProcessMemory, GetProcessId, VirtualAlloc), which Linux and
    /// macOS do not have; [SupportedOSPlatform] only quiets the analyzer, it never skips a test.
    /// </summary>
    private static void SkipOffWindows() =>
        Assert.SkipUnless(OperatingSystem.IsWindows(), "reads the console host through kernel32, which only Windows has");

    [Fact]
    public void TheNativeSandboxProcess_IsARunProcessSource()
    {
        Assert.True(typeof(IRunProcessSource).IsAssignableFrom(typeof(NativeSandboxProcess)));
    }

    [Fact]
    public void WithAScope_TheRunsProcessesAreTheScopesCgroupProcs()
    {
        var host = new CgroupHost("5100\n5101\n5102\n");
        Assert.Equal([5100, 5101, 5102], NativeSandboxProcess.ProcessIdsOf(Scope(host, "/user.slice/yawble-run-1-1.scope")));
        Assert.Equal("/sys/fs/cgroup/user.slice/yawble-run-1-1.scope/cgroup.procs", Assert.Single(host.Read));
    }

    [Fact]
    public void WithoutAScope_OrAnUnreadableCgroup_ThereIsNoList()
    {
        Assert.Null(NativeSandboxProcess.ProcessIdsOf(RunScopeSession.None));
        Assert.Null(NativeSandboxProcess.ProcessIdsOf(new OtherSession()));
        Assert.Null(NativeSandboxProcess.ProcessIdsOf(Scope(new CgroupHost(null), "/u")));
        Assert.Null(NativeSandboxProcess.ProcessIdsOf(Scope(new CgroupHost("1\n"), null)));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void APseudoConsoleCloseThatReturns_LogsNothing()
    {
        var log = new List<string>();
        Assert.True(ConPtyProcess.CloseWithin(() => { }, TimeSpan.FromSeconds(5), 4200, 4300, log.Add));
        Assert.Empty(log);
        Assert.Equal(TimeSpan.FromSeconds(2), ConPtyProcess.CloseWait);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void APseudoConsoleCloseThatHangs_IsLoggedOnce_WithTheConsoleHostsPid()
    {
        using var release = new ManualResetEventSlim();
        var log = new List<string>();
        try
        {
            Assert.False(ConPtyProcess.CloseWithin(() => release.Wait(), TimeSpan.FromMilliseconds(50), 4200, 4300, log.Add));
            var line = Assert.Single(log);
            Assert.StartsWith("conpty: ", line);
            Assert.Contains("run process 4200", line);
            Assert.Contains("console host (pid 4300)", line);
            Assert.Contains("has not returned after", line);
        }
        finally { release.Set(); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AHungCloseWithAnUnknownConsoleHost_SaysSo()
    {
        using var release = new ManualResetEventSlim();
        var log = new List<string>();
        try
        {
            Assert.False(ConPtyProcess.CloseWithin(() => release.Wait(), TimeSpan.FromMilliseconds(50), 4200, null, log.Add));
            Assert.Contains("console host's pid is not known", Assert.Single(log));
        }
        finally { release.Set(); }
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void ACloseThatFails_IsNotAHang()
    {
        var log = new List<string>();
        Assert.True(ConPtyProcess.CloseWithin(() => throw new InvalidOperationException(), TimeSpan.FromSeconds(5), 4200, 4300, log.Add));
        Assert.Empty(log);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AnUnreadableConsoleAddress_GivesNoHostPid_WithoutCrashing()
    {
        SkipOffWindows();
        Assert.Null(ConPtyProcess.ReadHostHandle(IntPtr.Zero));
        Assert.Null(ConPtyProcess.ConsoleHostPid(IntPtr.Zero));
        Assert.Null(ConPtyProcess.ReadHostHandle(1));
        Assert.Null(ConPtyProcess.ConsoleHostPid(1));

        var freed = VirtualAlloc(IntPtr.Zero, 4096, MemCommit | MemReserve, PageReadWrite);
        Assert.NotEqual(IntPtr.Zero, freed);
        Assert.True(VirtualFree(freed, 0, MemRelease));
        Assert.Null(ConPtyProcess.ReadHostHandle(freed));
        Assert.Null(ConPtyProcess.ConsoleHostPid(freed));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void AReadableHandle_ReachesGetProcessId()
    {
        SkipOffWindows();
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var block = Marshal.AllocHGlobal(3 * IntPtr.Size);
        try
        {
            Marshal.WriteIntPtr(block, 2 * IntPtr.Size, self.Handle);
            Assert.Equal(self.Handle, ConPtyProcess.ReadHostHandle(block));
            Assert.Equal(Environment.ProcessId, ConPtyProcess.ConsoleHostPid(block));

            Marshal.WriteIntPtr(block, 2 * IntPtr.Size, IntPtr.Zero);
            Assert.Null(ConPtyProcess.ConsoleHostPid(block));

            // Not a handle: GetProcessId gives 0, which is "not known".
            Marshal.WriteIntPtr(block, 2 * IntPtr.Size, 0x7FF0);
            Assert.Null(ConPtyProcess.ConsoleHostPid(block));
        }
        finally { Marshal.FreeHGlobal(block); }
    }

    private const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, PageReadWrite = 0x04;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr address, nuint size, uint type, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr address, nuint size, uint type);
}
