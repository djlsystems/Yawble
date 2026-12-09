using Xunit;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The Linux run scope against a fake host (commands, holder, /proc), so it runs on every OS: containment only, with no
/// resource property on the scope; the exact systemd-run, busctl and systemctl argument lists; the moves go to systemd's
/// own user manager (its private socket, else the user bus), never the session bus; detection moves a probe process, so
/// a host where nothing moves has no scopes; no scope (and no command) on macOS, on Windows, or on Linux without a
/// systemd user manager. Nothing is started.
/// </summary>
public class RunScopesTests
{
    private const int Core = 4242;
    private const string Unit = "yawble-run-4242-1.scope";
    private const string Cgroup = "/user.slice/user-1000.slice/user@1000.service/app.slice/" + Unit;

    internal sealed class FakeHolder(IEnumerable<string> lines, string error = "") : IRunScopeHolder
    {
        private readonly Queue<string> _lines = new(lines);
        public bool Disposed { get; private set; }
        public string? ReadLine(TimeSpan timeout) => _lines.TryDequeue(out var l) ? l : null;
        public string Error() => error;
        public void Dispose() => Disposed = true;
    }

    private const int ProbeChild = 777;
    private const string ProbeUnit = "yawble-run-4242-probe-1.scope";
    private const string Private = "unix:path=/run/user/1000/systemd/private";
    private const string UserBus = "unix:path=/run/user/1000/bus";
    private const string SessionBus = "unix:path=/tmp/dbus-Stale,guid=0123";

    internal sealed class FakeHost : IRunScopeHost
    {
        public HashSet<string> Tools { get; } = ["systemd-run", "busctl", "systemctl"];
        public List<IReadOnlyList<string>> Commands { get; } = [];
        /// <summary>The runs' scope holders (detection's probe scopes and probe process are kept apart).</summary>
        public List<IReadOnlyList<string>> Holders { get; } = [];
        public List<IReadOnlyList<string>> ProbeScopes { get; } = [];
        public List<FakeHolder> ProbeHolders { get; } = [];
        public Func<IReadOnlyList<string>, RunScopeCommandResult> Answer { get; set; } = _ => new(0, "", "");
        public FakeHolder Holder { get; set; } = new(["0::" + Cgroup, ""]);
        public string[] ProbeChildLines { get; set; } = [RunScopes.Num(ProbeChild)];
        public Dictionary<string, string> Files { get; } = [];
        public Dictionary<string, string> Env { get; } = new()
        {
            ["XDG_RUNTIME_DIR"] = "/run/user/1000",
            ["DBUS_SESSION_BUS_ADDRESS"] = SessionBus,
        };
        public List<string> VariablesRead { get; } = [];
        public HashSet<string> Paths { get; } = ["/run/user/1000/systemd/private", "/run/user/1000/bus"];
        /// <summary>Each call of Descendants takes the next tree (the last one stays).</summary>
        public Queue<int[]> Trees { get; } = new();
        private int[] _last = [];
        public HashSet<int> Gone { get; } = [];

        public bool OnPath(string name) => Tools.Contains(name);
        public RunScopeCommandResult Run(IReadOnlyList<string> argv) { Commands.Add(argv); return Answer(argv); }
        public IRunScopeHolder StartHolder(IReadOnlyList<string> argv)
        {
            FakeHolder holder;
            if (argv.SequenceEqual(RunScopes.ProbeChildArgs)) holder = new(ProbeChildLines);
            else if (argv.Any(a => a.Contains("-probe-", StringComparison.Ordinal))) { ProbeScopes.Add(argv); holder = new(["0::/probe", ""]); }
            else { Holders.Add(argv); return Holder; }
            ProbeHolders.Add(holder);
            return holder;
        }
        public string? ReadFile(string path) => Files.GetValueOrDefault(path);
        public IReadOnlyList<int> Descendants(int pid) => _last = Trees.TryDequeue(out var t) ? t : _last;
        public bool Exists(int pid) => !Gone.Contains(pid);
        public string? Variable(string name) { VariablesRead.Add(name); return Env.GetValueOrDefault(name); }
        public bool PathExists(string path) => Paths.Contains(path);
    }

    private static RunScopes Linux(FakeHost host) => new(RunScopeOs.Linux, host, Core);

    private static string AttachLine(string address, string unit, params int[] pids) =>
        Joined(RunScopes.AttachArgs(address, unit, pids));

    private static bool IsBusctl(IReadOnlyList<string> a) => a[0] == "busctl";

    private static string Joined(IReadOnlyList<string> argv) => string.Join(" | ", argv);

    [Fact]
    public void SystemdRun_TheExactArgumentList_WithNoResourceProperty()
    {
        var argv = RunScopes.SystemdRunArgs(Unit, Core);
        Assert.Equal(
            ["systemd-run", "--user", "--scope", "-p", "Delegate=yes", "--unit=" + Unit, "--quiet", "--", "/bin/sh", "-c",
                "cat /proc/self/cgroup; echo; while kill -0 4242 2>/dev/null; do sleep 5; done"],
            argv);
        Assert.DoesNotContain(argv, a => a.StartsWith("MemoryMax", StringComparison.Ordinal) || a.StartsWith("TasksMax", StringComparison.Ordinal)
            || a.StartsWith("CPUQuota", StringComparison.Ordinal) || a.StartsWith("CPUWeight", StringComparison.Ordinal));
    }

    [Fact]
    public void Detect_ScopesWhenTheUserManagerMakesAScope_AndTakesAProcessIntoIt()
    {
        var host = new FakeHost();
        var scopes = Linux(host);
        Assert.True(scopes.HasScopes);
        Assert.Equal(Private, scopes.UserManagerAddress);
        Assert.Equal(
        [
            "systemd-run | --user | --scope | --quiet | -p | Delegate=yes | -- | true",
            "busctl | --address=" + Private + " | call | org.freedesktop.systemd1 | /org/freedesktop/systemd1 | org.freedesktop.systemd1.Manager | AttachProcessesToUnit | ssau | " + ProbeUnit + " |  | 1 | 777",
            "systemctl | --user | stop | " + ProbeUnit,
            "systemctl | --user | reset-failed | " + ProbeUnit,
        ], host.Commands.Select(Joined));
        Assert.Equal(RunScopes.SystemdRunArgs(ProbeUnit, Core), Assert.Single(host.ProbeScopes));
        Assert.Equal(["/bin/sh", "-c", "echo $$; exec sleep 30"], RunScopes.ProbeChildArgs);
        Assert.All(host.ProbeHolders, h => Assert.True(h.Disposed)); // the probe process and the probe scope's holder
        Assert.Equal(2, host.ProbeHolders.Count);
        Assert.Empty(host.Holders);
        Assert.True(scopes.HasScopes);
        Assert.Equal(4, host.Commands.Count); // detected once
    }

    [Fact]
    public void TheMove_GoesToSystemdsPrivateSocket_NeverTheSessionBus()
    {
        var host = new FakeHost();
        host.Trees.Enqueue([]);
        var scopes = Linux(host);
        using var session = scopes.Begin();
        session.Attach(100);
        var moves = host.Commands.Where(IsBusctl).ToList();
        Assert.Equal(2, moves.Count); // the probe's and the run's
        Assert.Equal(AttachLine(Private, Unit, 100), Joined(moves[1]));
        Assert.All(moves, m =>
        {
            Assert.Equal("--address=" + Private, m[1]);
            Assert.DoesNotContain("--user", m);
            Assert.DoesNotContain(m, a => a.Contains("dbus-Stale", StringComparison.Ordinal));
        });
        Assert.DoesNotContain("DBUS_SESSION_BUS_ADDRESS", host.VariablesRead);
    }

    [Fact]
    public void WithoutThePrivateSocket_TheMoveGoesToTheUserBus()
    {
        var host = new FakeHost();
        host.Paths.Remove("/run/user/1000/systemd/private");
        host.Trees.Enqueue([]);
        var scopes = Linux(host);
        Assert.Equal(UserBus, scopes.UserManagerAddress);
        using var session = scopes.Begin();
        session.Attach(100);
        Assert.Equal(AttachLine(UserBus, Unit, 100), Joined(host.Commands.Where(IsBusctl).Last()));
    }

    [Fact]
    public void WhenThePrivateSocketWillNotMove_TheUserBusIsTried_AndUsed()
    {
        var host = new FakeHost { Answer = a => new(IsBusctl(a) && a[1] == "--address=" + Private ? 1 : 0, "", "") };
        var scopes = Linux(host);
        Assert.Equal(UserBus, scopes.UserManagerAddress);
        Assert.Equal(
        [
            AttachLine(Private, ProbeUnit, ProbeChild),
            AttachLine(UserBus, "yawble-run-4242-probe-2.scope", ProbeChild),
        ], host.Commands.Where(IsBusctl).Select(Joined));
        Assert.All(host.ProbeHolders, h => Assert.True(h.Disposed));
    }

    [Fact]
    public void WithoutXdgRuntimeDir_TheRuntimeFolderIsRunUserUid()
    {
        var host = new FakeHost();
        host.Env.Remove("XDG_RUNTIME_DIR");
        host.Files["/proc/self/status"] = "Name:\tyawble\nUmask:\t0022\nUid:\t1001\t1001\t1001\t1001\nGid:\t1001\t1001\t1001\t1001\n";
        host.Paths.Clear();
        host.Paths.Add("/run/user/1001/systemd/private");
        Assert.Equal("unix:path=/run/user/1001/systemd/private", Linux(host).UserManagerAddress);
    }

    [Theory]
    [InlineData("/run/user/1000/", "unix:path=/run/user/1000/systemd/private")]
    [InlineData("/tmp/run dir,x=1", "unix:path=/tmp/run%20dir%2cx%3d1/systemd/private")]
    public void TheAddress_IsTheRuntimeFolder_EscapedForDBus(string dir, string address)
    {
        var host = new FakeHost();
        host.Env["XDG_RUNTIME_DIR"] = dir;
        host.Paths.Add(dir.TrimEnd('/') + "/systemd/private");
        Assert.Equal(address, RunScopes.UserManagerAddresses(host)[0]);
    }

    [Theory]
    [InlineData(true)]  // a runtime folder with neither socket
    [InlineData(false)] // no runtime folder at all
    public void WithNoUserManagerSocket_ThereAreNoScopes_AndNoMoveIsTried(bool runtimeDir)
    {
        var host = new FakeHost();
        host.Paths.Clear();
        if (!runtimeDir) host.Env.Remove("XDG_RUNTIME_DIR");
        var scopes = Linux(host);
        Assert.False(scopes.HasScopes);
        Assert.Same(RunScopeSession.None, scopes.Begin());
        Assert.DoesNotContain(host.Commands, IsBusctl);
        Assert.Empty(host.ProbeScopes);
        Assert.Empty(host.Holders);
    }

    [Fact]
    public void ScopesThatCanBeMadeButTakeNoProcess_AreNoScopes_AndTheRunGoesAhead()
    {
        // As under dbus-run-session: systemd-run reaches the user manager, but the move into the scope fails.
        var host = new FakeHost { Answer = a => IsBusctl(a) ? new(1, "", "Call failed: Unit yawble-run-4242-probe-1.scope not found.") : new(0, "", "") };
        host.Trees.Enqueue([101]);
        var scopes = Linux(host);
        Assert.False(scopes.HasScopes);
        Assert.Null(scopes.UserManagerAddress);
        var session = scopes.Begin();
        Assert.Same(RunScopeSession.None, session);
        session.Attach(100); // not refused
        session.Dispose();
        Assert.Empty(host.Holders);
        Assert.Equal(2, host.ProbeScopes.Count); // the private socket, then the user bus
        Assert.All(host.ProbeHolders, h => Assert.True(h.Disposed));
        Assert.Equal(
        [
            "systemctl | --user | stop | " + ProbeUnit,
            "systemctl | --user | reset-failed | " + ProbeUnit,
            "systemctl | --user | stop | yawble-run-4242-probe-2.scope",
            "systemctl | --user | reset-failed | yawble-run-4242-probe-2.scope",
        ], host.Commands.Where(a => a[0] == "systemctl").Select(Joined));
    }

    [Fact]
    public void AProbeProcessThatPrintsNoPid_IsNoScopes()
    {
        var host = new FakeHost { ProbeChildLines = [] };
        var scopes = Linux(host);
        Assert.False(scopes.HasScopes);
        Assert.DoesNotContain(host.Commands, IsBusctl);
        Assert.All(host.ProbeHolders, h => Assert.True(h.Disposed));
    }

    [Theory]
    [InlineData("systemd-run")]
    [InlineData("busctl")]
    [InlineData("systemctl")]
    [InlineData(null)] // all there, but the user manager does not answer
    public void Linux_WithoutAUserManager_HasNoScope_AndBeginsNone(string? missing)
    {
        var host = new FakeHost { Answer = _ => new(1, "", "Failed to connect to bus") };
        if (missing is not null) host.Tools.Remove(missing);
        var scopes = Linux(host);
        Assert.False(scopes.HasScopes);
        Assert.Same(RunScopeSession.None, scopes.Begin());
        Assert.Empty(host.Holders);
    }

    [Theory]
    [InlineData(RunScopeOs.MacOS)]
    [InlineData(RunScopeOs.Other)]
    public void MacOSAndWindows_HaveNoScope_AndRunNoCommand(RunScopeOs os)
    {
        var host = new FakeHost();
        var scopes = new RunScopes(os, host, Core);
        Assert.False(scopes.HasScopes);
        Assert.Same(RunScopeSession.None, scopes.Begin());
        Assert.Empty(host.Commands);
        Assert.Empty(host.Holders);
    }

    [Fact]
    public void ABegunRun_StartsTheHolderWithTheExactArgs_ThenAttachesTheWholeTree_UntilNothingIsNew()
    {
        var host = new FakeHost();
        // First scan: bwrap's two children; second: one more forked meanwhile; third: nothing new.
        host.Trees.Enqueue([101, 102]);
        host.Trees.Enqueue([101, 102, 103]);
        var scopes = Linux(host);
        _ = scopes.HasScopes;
        host.Commands.Clear();
        using var session = scopes.Begin();
        Assert.Equal(RunScopes.SystemdRunArgs(Unit, Core), Assert.Single(host.Holders));
        session.Attach(100);
        Assert.Equal(
        [
            "busctl | --address=" + Private + " | call | org.freedesktop.systemd1 | /org/freedesktop/systemd1 | org.freedesktop.systemd1.Manager | AttachProcessesToUnit | ssau | " + Unit + " |  | 3 | 100 | 101 | 102",
            "busctl | --address=" + Private + " | call | org.freedesktop.systemd1 | /org/freedesktop/systemd1 | org.freedesktop.systemd1.Manager | AttachProcessesToUnit | ssau | " + Unit + " |  | 1 | 103",
        ], host.Commands.Select(Joined));
    }

    [Fact]
    public void EachRun_GetsItsOwnUnit()
    {
        var host = new FakeHost();
        var scopes = Linux(host);
        scopes.Begin();
        host.Holder = new(["0::/x", ""]);
        scopes.Begin();
        Assert.Equal(["--unit=yawble-run-4242-1.scope", "--unit=yawble-run-4242-2.scope"],
            host.Holders.Select(h => h.Single(a => a.StartsWith("--unit=", StringComparison.Ordinal))));
    }

    [Fact]
    public void AHolderThatEnds_RefusesTheRun_WithSystemdRunsWords()
    {
        var host = new FakeHost { Holder = new([], "Failed to connect to bus: No medium found") };
        var e = Assert.Throws<SandboxStartException>(() => Linux(host).Begin());
        Assert.Equal(NativeSandboxBackend.PreflightStatus, e.Status);
        Assert.Equal("not started: the run's processes could not be put in their scope: systemd-run did not make the run's scope: Failed to connect to bus: No medium found", e.Message);
        Assert.True(host.Holder.Disposed);
    }

    [Fact]
    public void AnAttachThatFailsForALiveProcess_RefusesTheRun_SayingWhyAndTheFix()
    {
        // The probe moved a process; the run's move fails later.
        var host = new FakeHost
        {
            Answer = a => IsBusctl(a) && a.Contains(Unit) ? new(1, "", "Call failed: Access denied\n") : new(0, "", ""),
        };
        host.Trees.Enqueue([101]);
        using var session = Linux(host).Begin();
        var e = Assert.Throws<SandboxStartException>(() => session.Attach(100));
        Assert.Equal(NativeSandboxBackend.PreflightStatus, e.Status);
        Assert.Equal(
            $"not started: the run's processes could not be put in their scope: moving into {Unit} failed for process 100: "
            + "Call failed: Access denied. systemd's user manager (" + Private + ") made the run's scope but would not take its"
            + " processes. Start Yawble from your desktop login's session (not under dbus-run-session, dbus-launch or another"
            + " user's session), or unset a stale DBUS_SESSION_BUS_ADDRESS, then start Yawble again",
            e.Message);
    }

    [Fact]
    public void AScopeSessionWithNoAddress_RefusesToMove_AndRunsNoBusctl()
    {
        var host = new FakeHost();
        using var session = new ScopeSession(host, Unit, Cgroup, new FakeHolder([]));
        var e = Assert.Throws<SandboxStartException>(() => session.Attach(100));
        Assert.Contains("no systemd user manager address", e.Message);
        Assert.DoesNotContain(host.Commands, IsBusctl);
    }

    [Fact]
    public void AnAttachThatFailsOnlyForAProcessThatEnded_IsNotAFailure()
    {
        // The batch fails because 101 ended between the scan and the call; 100 alone moves.
        var host = new FakeHost();
        host.Answer = a => new(a[0] == "busctl" && a.Contains("101") ? 1 : 0, "", "");
        host.Trees.Enqueue([101]);
        host.Trees.Enqueue([]);
        host.Gone.Add(101);
        using var session = Linux(host).Begin();
        session.Attach(100);
    }

    [Fact]
    public void ATreeThatNeverStopsGrowing_RefusesTheRun()
    {
        var host = new FakeHost();
        var next = 1000;
        using var session = Linux(host).Begin();
        for (var i = 0; i < RunScopes.AttachPasses + 1; i++) host.Trees.Enqueue([next++]);
        var e = Assert.Throws<SandboxStartException>(() => session.Attach(100));
        Assert.Contains("kept growing", e.Message);
    }

    [Fact]
    public void Dispose_StopsTheScope_KillsTheHolder_AndResetsTheUnit_Once()
    {
        var host = new FakeHost();
        var session = Linux(host).Begin();
        host.Commands.Clear();
        session.Dispose();
        session.Dispose();
        Assert.True(host.Holder.Disposed);
        Assert.Equal(["systemctl | --user | stop | " + Unit, "systemctl | --user | reset-failed | " + Unit], host.Commands.Select(Joined));
    }

    [Fact]
    public void TheScopesProcesses_AreItsCgroupProcs()
    {
        var host = new FakeHost();
        host.Files["/sys/fs/cgroup" + Cgroup + "/cgroup.procs"] = "100\n101\n";
        using var session = Linux(host).Begin();
        Assert.Equal([100, 101], Assert.IsType<ScopeSession>(session).ProcessIds());
    }

    [Theory]
    [InlineData("123 (bash) S 45 123 123 0 -1", 45)]
    [InlineData("200 (a) b (c)) R 7 200 200", 7)]
    [InlineData("300 (with space) S 1 300", 1)]
    [InlineData("garbage", null)]
    public void ProcStat_ReadsTheParent_PastAnyParenthesesInTheName(string stat, int? parent) =>
        Assert.Equal(parent, ProcStat.Parent(stat));

    [Fact]
    public void TheStartupProbe_HasNoRunLimitsLine()
    {
        Assert.DoesNotContain(new HostChecks(_ => null, _ => true, null).RunLinux(), c => c.Id == "run-limits");
        Assert.DoesNotContain(new HostChecks(_ => null, _ => true, null).Run(), c => c.Id == "run-limits");
    }
}
