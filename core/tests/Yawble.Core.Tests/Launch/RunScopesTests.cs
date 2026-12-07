using Xunit;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The Linux run scope against a fake host (commands, holder, /proc), so it runs on every OS: containment only, with no
/// resource property on the scope; the exact systemd-run, busctl and systemctl argument lists; no scope (and no command)
/// on macOS, on Windows, or on Linux without a systemd user manager. Nothing is started.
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

    internal sealed class FakeHost : IRunScopeHost
    {
        public HashSet<string> Tools { get; } = ["systemd-run", "busctl", "systemctl"];
        public List<IReadOnlyList<string>> Commands { get; } = [];
        public List<IReadOnlyList<string>> Holders { get; } = [];
        public Func<IReadOnlyList<string>, RunScopeCommandResult> Answer { get; set; } = _ => new(0, "", "");
        public FakeHolder Holder { get; set; } = new(["0::" + Cgroup, ""]);
        public Dictionary<string, string> Files { get; } = [];
        /// <summary>Each call of Descendants takes the next tree (the last one stays).</summary>
        public Queue<int[]> Trees { get; } = new();
        private int[] _last = [];
        public HashSet<int> Gone { get; } = [];

        public bool OnPath(string name) => Tools.Contains(name);
        public RunScopeCommandResult Run(IReadOnlyList<string> argv) { Commands.Add(argv); return Answer(argv); }
        public IRunScopeHolder StartHolder(IReadOnlyList<string> argv) { Holders.Add(argv); return Holder; }
        public string? ReadFile(string path) => Files.GetValueOrDefault(path);
        public IReadOnlyList<int> Descendants(int pid) => _last = Trees.TryDequeue(out var t) ? t : _last;
        public bool Exists(int pid) => !Gone.Contains(pid);
    }

    private static RunScopes Linux(FakeHost host) => new(RunScopeOs.Linux, host, Core);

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
    public void Detect_ScopesWhenTheUserManagerAnswers()
    {
        var host = new FakeHost();
        var scopes = Linux(host);
        Assert.True(scopes.HasScopes);
        Assert.Equal(["systemd-run", "--user", "--scope", "--quiet", "-p", "Delegate=yes", "--", "true"], Assert.Single(host.Commands));
        Assert.True(scopes.HasScopes);
        Assert.Single(host.Commands); // detected once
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
            "busctl | --user | call | org.freedesktop.systemd1 | /org/freedesktop/systemd1 | org.freedesktop.systemd1.Manager | AttachProcessesToUnit | ssau | " + Unit + " |  | 3 | 100 | 101 | 102",
            "busctl | --user | call | org.freedesktop.systemd1 | /org/freedesktop/systemd1 | org.freedesktop.systemd1.Manager | AttachProcessesToUnit | ssau | " + Unit + " |  | 1 | 103",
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
    public void AnAttachThatFailsForALiveProcess_RefusesTheRun()
    {
        var host = new FakeHost { Answer = a => new(a[0] == "busctl" ? 1 : 0, "", "") };
        host.Trees.Enqueue([101]);
        using var session = Linux(host).Begin();
        var e = Assert.Throws<SandboxStartException>(() => session.Attach(100));
        Assert.Equal($"not started: the run's processes could not be put in their scope: moving into {Unit} failed for process 100", e.Message);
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
