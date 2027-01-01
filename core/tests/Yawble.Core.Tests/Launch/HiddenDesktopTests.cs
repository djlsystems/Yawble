using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A member's run starts on a hidden desktop of its own (window station + desktop that grant app containers access), a
/// host run stays on the person's desktop, the desktop's name reaches STARTUPINFO on both launch routes, a window shown at
/// a timeout or idle stop is named in the run's output and end reason, and the desktop goes with the last run. The Win32
/// calls are a fake: no test makes a desktop or a window, or starts a program.
/// </summary>
public sealed class HiddenDesktopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal sealed class FakeDesktopApi : IDesktopApi
    {
        private nint _next = 100;
        public List<string> Calls { get; } = [];
        public List<(DesktopObjectKind Kind, string[] Sids)> Grants { get; } = [];
        public HashSet<nint> OpenStations { get; } = [];
        public HashSet<nint> OpenDesktops { get; } = [];
        public List<DesktopWindow> Windows { get; } = [];
        public bool FailStation { get; set; }
        public bool FailDesktop { get; set; }
        public int WindowReads { get; private set; }

        public nint CreateStation(out string name)
        {
            name = "Service-0x0-7$";
            Calls.Add("station");
            if (FailStation) throw new Win32Exception(8, "Not enough memory resources are available to process this command.");
            OpenStations.Add(++_next);
            return _next;
        }

        public nint CreateDesktop(nint station, string name)
        {
            Calls.Add($"desktop {name} in {station}");
            if (FailDesktop) throw new Win32Exception(5, "Access is denied.");
            Assert.Contains(station, OpenStations);
            OpenDesktops.Add(++_next);
            return _next;
        }

        public void Grant(nint handle, DesktopObjectKind kind, IReadOnlyList<string> sids)
        {
            Calls.Add($"grant {kind}");
            Grants.Add((kind, sids.ToArray()));
        }

        public void LabelLowIntegrity(nint handle) => Calls.Add($"low {handle}");

        public IReadOnlyList<DesktopWindow> ShownWindows(nint desktop)
        {
            WindowReads++;
            Assert.Contains(desktop, OpenDesktops);
            return Windows;
        }

        public void CloseDesktop(nint desktop)
        {
            Calls.Add("close desktop");
            Assert.True(OpenDesktops.Remove(desktop), "closed a desktop that was not open");
        }

        public void CloseStation(nint station)
        {
            Calls.Add("close station");
            Assert.True(OpenStations.Remove(station), "closed a station that was not open");
        }
    }

    private static HiddenDesktops Desktops(FakeDesktopApi api, List<string>? log = null) =>
        new(api, "yawble-runs-7", log is null ? null : log.Add);

    [Fact]
    public void AMemberRunGetsAHiddenDesktop_AHostRunGetsNone()
    {
        var api = new FakeDesktopApi();
        var desktops = Desktops(api);

        Assert.Null(desktops.For(RunOwner.Host));
        Assert.Empty(api.Calls);

        using var run = desktops.For(RunOwner.Member);
        Assert.NotNull(run);
        Assert.Equal(@"Service-0x0-7$\yawble-runs-7-run-1", run.Name);
        Assert.Equal(["station", "grant Station", "low 101", "desktop yawble-runs-7-run-1 in 101", "grant Desktop", "low 102"], api.Calls);
        Assert.Equal(1, desktops.InUse);

        // A second member run: the same station, a desktop of its own (its windows are its own).
        using var second = desktops.For(RunOwner.Member);
        Assert.Equal(@"Service-0x0-7$\yawble-runs-7-run-2", second!.Name);
        Assert.Single(api.OpenStations);
        Assert.Equal(2, api.OpenDesktops.Count);
    }

    [Fact]
    public void TheStationAndEveryDesktopGrantTheAppContainerSids_AndAreLabelledLowIntegrity()
    {
        var api = new FakeDesktopApi();
        using var run = Desktops(api).For(RunOwner.Member);

        string[] sids = ["S-1-15-2-1", "S-1-15-2-2"];
        Assert.Equal(sids, HiddenDesktops.AppContainerSids);
        Assert.Equal([DesktopObjectKind.Station, DesktopObjectKind.Desktop], api.Grants.Select(g => g.Kind));
        Assert.All(api.Grants, g => Assert.Equal(sids, g.Sids));
        Assert.Equal(["low 101", "low 102"], api.Calls.Where(c => c.StartsWith("low ", StringComparison.Ordinal)));
    }

    [Fact]
    public void TheDesktopGoesWithItsRun_AndTheStationWithTheLastRun()
    {
        var api = new FakeDesktopApi();
        var desktops = Desktops(api);
        var first = desktops.For(RunOwner.Member)!;
        var second = desktops.For(RunOwner.Member)!;

        first.Dispose();
        Assert.Single(api.OpenDesktops);
        Assert.Single(api.OpenStations);
        first.Dispose();
        Assert.Equal(1, desktops.InUse);

        second.Dispose();
        Assert.Empty(api.OpenDesktops);
        Assert.Empty(api.OpenStations);
        Assert.Equal(0, desktops.InUse);

        // The next run makes the station again.
        using var third = desktops.For(RunOwner.Member);
        Assert.Single(api.OpenStations);
        Assert.Equal(2, api.Calls.Count(c => c == "station"));
    }

    [Fact]
    public void WhenTheStationCannotBeMade_TheMemberRunIsRefusedWithTheReason_AndNothingIsLeftOpen()
    {
        var api = new FakeDesktopApi { FailStation = true };
        var log = new List<string>();
        var desktops = Desktops(api, log);

        var e = Assert.Throws<SandboxStartException>(() => desktops.For(RunOwner.Member));
        Assert.Equal(HiddenDesktops.NotStartedStatus, e.Status);
        Assert.StartsWith(HiddenDesktops.NotStartedReason, e.Message);
        Assert.Contains("Not enough memory", e.Message);
        Assert.Null(e.Refusal);
        Assert.Single(log);
        Assert.Equal(0, desktops.InUse);
        Assert.Empty(api.OpenStations);
    }

    [Fact]
    public void WhenADesktopCannotBeMade_TheRunIsRefused_AndTheOtherRunsStationStays()
    {
        var api = new FakeDesktopApi();
        var desktops = Desktops(api);
        using var running = desktops.For(RunOwner.Member);

        api.FailDesktop = true;
        Assert.Throws<SandboxStartException>(() => desktops.For(RunOwner.Member));
        Assert.Single(api.OpenStations);
        Assert.Equal(1, desktops.InUse);

        // Alone, a failed desktop closes the station it made.
        var alone = new FakeDesktopApi { FailDesktop = true };
        Assert.Throws<SandboxStartException>(() => Desktops(alone).For(RunOwner.Member));
        Assert.Empty(alone.OpenStations);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheDesktopNameReachesStartupInfo_OnTheConPtyRoute()
    {
        var si = ConPtyProcess.NewStartupInfo(IntPtr.Zero, @"Service-0x0-7$\yawble-runs-7-run-1");
        Assert.Equal(@"Service-0x0-7$\yawble-runs-7-run-1", si.StartupInfo.lpDesktop);
        Assert.Equal(ConPtyProcess.StartfUseStdHandles, si.StartupInfo.dwFlags);
        Assert.Null(ConPtyProcess.NewStartupInfo(IntPtr.Zero, null).StartupInfo.lpDesktop);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TheDesktopNameReachesStartupInfo_OnThePipeRoute()
    {
        var si = JobPipeProcess.NewStartupInfo(IntPtr.Zero, 11, 12, 13, @"Service-0x0-7$\yawble-runs-7-run-2");
        Assert.Equal(@"Service-0x0-7$\yawble-runs-7-run-2", si.StartupInfo.lpDesktop);
        Assert.Equal((nint)12, si.StartupInfo.hStdOutput);
        Assert.Equal(JobPipeProcess.StartfUseStdHandles, si.StartupInfo.dwFlags);
        Assert.Null(JobPipeProcess.NewStartupInfo(IntPtr.Zero, 11, 12, 13, null).StartupInfo.lpDesktop);
    }

    [Fact]
    public void TheWindowsBackendTakesADesktopForAMemberRun_NotForAHostRun()
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-hiddendesktop-" + Guid.NewGuid().ToString("N")[..8]);
        var api = new FakeDesktopApi();
        var desktops = Desktops(api);

        using (var member = new WxcExecBackend(Path.Combine(dir, "wxc-exec.exe"), dir, desktops).DesktopForRun())
            Assert.Equal(@"Service-0x0-7$\yawble-runs-7-run-1", member!.Name);
        Assert.Null(new WxcExecBackend(Path.Combine(dir, "wxc-exec.exe"), dir, desktops, RunOwner.Host).DesktopForRun());
        // Without desktops (the tests' real sandbox host) nothing changes.
        Assert.Null(new WxcExecBackend(Path.Combine(dir, "wxc-exec.exe"), dir).DesktopForRun());
        Assert.Equal(0, desktops.InUse);
        Assert.Single(api.Calls, c => c.StartsWith("desktop ", StringComparison.Ordinal));
    }

    [Fact]
    public void AMemberRunWhoseDesktopCannotBeMadeIsNotStarted_AndWritesNoRequest()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("the wxc-exec backend runs only on Windows");
        var dir = Path.Combine(TestTemp.Root, "yawble-hiddendesktop-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        // Present, so the backend gets as far as the desktop; it is never started.
        var exe = Path.Combine(dir, "wxc-exec.exe");
        File.WriteAllBytes(exe, []);
        var requests = Path.Combine(dir, "requests");
        var backend = new WxcExecBackend(exe, requests, Desktops(new FakeDesktopApi { FailStation = true }));

        var headless = Assert.Throws<SandboxStartException>(() => backend.Spawn("{}"));
        var pty = Assert.Throws<SandboxStartException>(() => backend.SpawnWithPty("{}", PtySize.Default));
        Assert.All(new[] { headless, pty }, e => Assert.StartsWith(HiddenDesktops.NotStartedReason, e.Message));
        Assert.False(Directory.Exists(requests) && Directory.EnumerateFileSystemEntries(requests).Any());
    }

    [Fact]
    public async Task ARunStuckOnAWindow_IsEndedAtItsTimeout_AndTheWindowIsInItsOutputAndEndReason()
    {
        var api = new FakeDesktopApi();
        api.Windows.Add(new DesktopWindow(4242, "electron.exe", "Error launching app", "Unable to find Electron app at\r\n  C:\\x"));
        var desktops = Desktops(api);
        var inner = new FakeProcess(RunKind.Headless);
        using var process = new DesktopSandboxProcess(inner, desktops.For(RunOwner.Member)!);
        var output = new RunOutputBuffer();

        var exit = await new RunSupervisor(process, wallTimeoutSec: 1, idleTimeoutSec: 0, new RunActivity(TimeProvider.System), output)
            .RunAsync(Ct);

        const string line = "electron.exe showed: Error launching app: Unable to find Electron app at C:\\x";
        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.Equal(1, inner.TimeoutKillCalls);
        Assert.Equal(line, exit.WindowShown);
        Assert.Contains(line, System.Text.Encoding.UTF8.GetString(output.Snapshot()));
        Assert.Equal("timeout: ended at the 1 s wall-clock limit; " + line,
            ShownWindows.WithShown("timeout: ended at the 1 s wall-clock limit", exit.WindowShown));
    }

    [Fact]
    public async Task ARunStuckOnAMessageBox_IsEndedWhenIdle_AndTheBoxIsNamed()
    {
        var api = new FakeDesktopApi();
        api.Windows.Add(new DesktopWindow(77, "powershell.exe", "", "hello"));
        var inner = new FakeProcess(RunKind.Headless);
        using var process = new DesktopSandboxProcess(inner, Desktops(api).For(RunOwner.Member)!);

        var exit = await new RunSupervisor(process, wallTimeoutSec: 60, idleTimeoutSec: 1, new RunActivity(TimeProvider.System), null)
            .RunAsync(Ct);

        Assert.Equal(RunEnd.Idle, exit.End);
        Assert.Equal(1, inner.KillCalls);
        Assert.Equal("powershell.exe showed: hello", exit.WindowShown);
    }

    [Fact]
    public async Task ARunStoppedByThePersonOrEndingOnItsOwn_ReadsNoWindows()
    {
        var api = new FakeDesktopApi();
        api.Windows.Add(new DesktopWindow(1, "app.exe", "Title", null));
        var desktops = Desktops(api);

        var stopped = new DesktopSandboxProcess(new FakeProcess(RunKind.Headless), desktops.For(RunOwner.Member)!);
        var supervisor = new RunSupervisor(stopped, wallTimeoutSec: 60, idleTimeoutSec: 0, new RunActivity(TimeProvider.System), null);
        supervisor.RequestStop();
        Assert.Null((await supervisor.RunAsync(Ct)).WindowShown);

        var inner = new FakeProcess(RunKind.Headless);
        inner.Exit(0);
        var done = new DesktopSandboxProcess(inner, desktops.For(RunOwner.Member)!);
        var exit = await new RunSupervisor(done, wallTimeoutSec: 60, idleTimeoutSec: 0, new RunActivity(TimeProvider.System), null)
            .RunAsync(Ct);
        Assert.Equal(RunEnd.Completed, exit.End);
        Assert.Null(exit.WindowShown);
        Assert.Equal(0, api.WindowReads);

        stopped.Dispose();
        done.Dispose();
        Assert.Equal(0, desktops.InUse);
    }

    [Fact]
    public async Task ATimeoutWithNoWindowShown_KeepsItsReasonUnchanged()
    {
        var api = new FakeDesktopApi();
        // An offscreen window (show: false) is not visible: the real enumeration leaves it out, so none is listed.
        using var process = new DesktopSandboxProcess(new FakeProcess(RunKind.Headless), Desktops(api).For(RunOwner.Member)!);
        var exit = await new RunSupervisor(process, wallTimeoutSec: 1, idleTimeoutSec: 0, new RunActivity(TimeProvider.System), null)
            .RunAsync(Ct);

        Assert.Equal(RunEnd.Timeout, exit.End);
        Assert.Null(exit.WindowShown);
        Assert.Equal(1, api.WindowReads);
        Assert.Equal("timeout", ShownWindows.WithShown("timeout", exit.WindowShown));
    }

    [Fact]
    public void DisposingTheRunEndsTheProcessFirst_ThenReleasesItsDesktop()
    {
        var api = new FakeDesktopApi();
        var desktops = Desktops(api);
        var desktop = desktops.For(RunOwner.Member)!;
        var process = new DesktopSandboxProcess(new FakeProcess(RunKind.Headless), desktop);

        process.Dispose();
        Assert.Equal(0, desktops.InUse);
        Assert.Equal(["close desktop", "close station"], api.Calls.TakeLast(2));
        // A released desktop is never read.
        Assert.Null(process.WindowsShown());
        Assert.Equal(0, api.WindowReads);
    }

    private sealed class FakeJob(IReadOnlyList<int>? pids) : IRunJob
    {
        public IReadOnlyList<int>? ProcessIds() => pids;
    }

    [Fact]
    public void TheRunsProcessesAreListedThroughItsDesktop_AndNotKnownWhereTheProcessInsideCannotListThem()
    {
        var desktops = Desktops(new FakeDesktopApi());
        IReadOnlyList<int>? Listed(ISandboxProcess inner)
        {
            using var process = new DesktopSandboxProcess(inner, desktops.For(RunOwner.Member)!);
            return Assert.IsAssignableFrom<IRunProcessSource>(process).RunProcessIds();
        }

        Assert.Equal([41, 42], Listed(new JobSandboxProcess(new FakeProcess(RunKind.Headless), new FakeJob([41, 42]))));
        Assert.Null(Listed(new JobSandboxProcess(new FakeProcess(RunKind.Headless), new FakeJob(null))));
        Assert.Null(Listed(new FakeProcess(RunKind.Headless)));
    }

    [Fact]
    public void TheLineNamesEachWindowOnce_AndStaysShort()
    {
        Assert.Null(ShownWindows.Line([]));
        Assert.Null(ShownWindows.Line([new DesktopWindow(5, "a.exe", " ", null)]));
        Assert.Equal("process 9 showed: Oops", ShownWindows.Line([new DesktopWindow(9, null, "Oops", "Oops")]));
        Assert.Equal("a.exe showed: T: x y | b.exe showed: U",
            ShownWindows.Line([new DesktopWindow(1, "a.exe", "T", "x\n\ty"), new DesktopWindow(1, "a.exe", "T", "x y"), new DesktopWindow(2, "b.exe", "U", null)]));
        var longLine = ShownWindows.Line([new DesktopWindow(1, "a.exe", new string('z', 2000), null)])!;
        Assert.Equal(ShownWindows.MaxLength, longLine.Length);
        Assert.EndsWith("…", longLine);
        Assert.Equal("a; b", ShownWindows.WithShown("a", "b"));
        Assert.Equal("b", ShownWindows.WithShown(null, "b"));
        Assert.Null(ShownWindows.WithShown(null, null));
    }

    [Fact]
    public void LinuxAndMacRuns_GetNoDisplayVariables()
    {
        const string request = """{"process":{"commandLine":"x","env":["DISPLAY=:0","HOME=/h","WAYLAND_DISPLAY=wayland-0","DISPLAYX=1"]}}""";
        var env = JsonNode.Parse(NativeSandboxBackend.WithoutDisplay(request))!["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.Equal(["HOME=/h", "DISPLAYX=1"], env);

        const string clean = """{"process":{"env":["HOME=/h"]}}""";
        Assert.Same(clean, NativeSandboxBackend.WithoutDisplay(clean));
    }
}
