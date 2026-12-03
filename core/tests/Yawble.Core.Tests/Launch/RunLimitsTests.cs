using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Run limits on Linux and macOS against a fake host (commands, holder, /proc, cgroup files), so they run on every OS:
/// the exact systemd-run, busctl, prlimit and systemctl argument lists, the startup probe's line for each mechanism,
/// macOS's process limit on the command line, and each limit event mapped to its exact reason.
/// </summary>
public class RunLimitsTests
{
    private const int Core = 4242;
    private const string Unit = "yawble-run-4242-1.scope";
    private const string Cgroup = "/user.slice/user-1000.slice/user@1000.service/app.slice/" + Unit;
    private const string Folder = "/sys/fs/cgroup" + Cgroup;

    private static readonly ComputeLimits All = new(600, 3600, 512, 50, 64);

    private sealed class FakeHolder(IEnumerable<string> lines, string error = "") : IRunLimitHolder
    {
        private readonly Queue<string> _lines = new(lines);
        public bool Disposed { get; private set; }
        public string? ReadLine(TimeSpan timeout) => _lines.TryDequeue(out var l) ? l : null;
        public string Error() => error;
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeHost : IRunLimitHost
    {
        public HashSet<string> Tools { get; } = ["systemd-run", "busctl", "systemctl", "prlimit"];
        public List<IReadOnlyList<string>> Commands { get; } = [];
        public List<IReadOnlyList<string>> Holders { get; } = [];
        public Func<IReadOnlyList<string>, RunLimitCommandResult> Answer { get; set; } = _ => new(0, "", "");
        public FakeHolder Holder { get; set; } = new(["0::" + Cgroup, ""]);
        public Dictionary<string, string> Files { get; } = [];
        /// <summary>Each call of Descendants takes the next tree (the last one stays).</summary>
        public Queue<int[]> Trees { get; } = new();
        private int[] _last = [];
        public HashSet<int> Gone { get; } = [];
        public int UserProcesses { get; set; } = 300;
        public long? Hard { get; set; }

        public bool OnPath(string name) => Tools.Contains(name);
        public RunLimitCommandResult Run(IReadOnlyList<string> argv) { Commands.Add(argv); return Answer(argv); }
        public IRunLimitHolder StartHolder(IReadOnlyList<string> argv) { Holders.Add(argv); return Holder; }
        public string? ReadFile(string path) => Files.GetValueOrDefault(path);
        public IReadOnlyList<int> Descendants(int pid) => _last = Trees.TryDequeue(out var t) ? t : _last;
        public bool Exists(int pid) => !Gone.Contains(pid);
        public int UserProcessCount() => UserProcesses;
        public long? ProcessLimitHard() => Hard;
    }

    private static RunLimits Linux(FakeHost host) => new(RunLimitOs.Linux, host, Core);

    private static string Joined(IReadOnlyList<string> argv) => string.Join(" | ", argv);

    // ---- The contract's reasons

    [Theory]
    [InlineData(SandboxLimitKind.Memory, 512, "stopped: memory limit (512 MB)")]
    [InlineData(SandboxLimitKind.Cpu, 50, "stopped: CPU limit (50%)")]
    [InlineData(SandboxLimitKind.Processes, 64, "stopped: process limit (64)")]
    [InlineData(SandboxLimitKind.Disk, 2048, "stopped: disk quota (2048 MB)")]
    public void EachLimitHit_HasItsExactReason(SandboxLimitKind kind, long limit, string reason) =>
        Assert.Equal(reason, new SandboxLimitHit(kind, limit).Reason);

    [Fact]
    public void ASandboxExit_HasNoLimitUnlessGiven() =>
        Assert.Null(new SandboxExit(0, false).Limit);

    // ---- Linux: the systemd scope

    [Fact]
    public void SystemdRun_TheExactArgumentList_FromTheRequestsCompute()
    {
        Assert.Equal(
            ["systemd-run", "--user", "--scope", "-p", "MemoryMax=512M", "-p", "TasksMax=64", "-p", "CPUQuota=50%",
                "-p", "Delegate=yes", "--unit=" + Unit, "--quiet", "--", "/bin/sh", "-c",
                "cat /proc/self/cgroup; echo; while kill -0 4242 2>/dev/null; do sleep 5; done"],
            RunLimits.SystemdRunArgs(All, Unit, Core));
    }

    [Fact]
    public void SystemdRun_ANullFieldIsNoLimit()
    {
        var argv = RunLimits.SystemdRunArgs(new ComputeLimits(600, 3600, null, 25, null), Unit, Core);
        Assert.Equal(["systemd-run", "--user", "--scope", "-p", "CPUQuota=25%", "-p", "Delegate=yes"], argv.Take(7));
        Assert.DoesNotContain(argv, a => a.StartsWith("MemoryMax", StringComparison.Ordinal) || a.StartsWith("TasksMax", StringComparison.Ordinal));
    }

    [Fact]
    public void Detect_ScopeWhenTheUserManagerAnswers_ItsProbeLine()
    {
        var host = new FakeHost();
        var limits = Linux(host);
        Assert.Equal(RunLimitMechanism.SystemdScope, limits.Mechanism);
        Assert.Equal(["systemd-run", "--user", "--scope", "--quiet", "-p", "Delegate=yes", "--", "true"], Assert.Single(host.Commands));
        Assert.Equal(new HostCheck("run-limits", true, "limits: systemd user scope (memory, processes and CPU)", null), limits.Check());
    }

    [Fact]
    public void ABegunRun_StartsTheHolderWithTheExactArgs_ThenAttachesTheWholeTree_UntilNothingIsNew()
    {
        var host = new FakeHost();
        // First scan: bwrap's two children; second: one more forked meanwhile; third: nothing new.
        host.Trees.Enqueue([101, 102]);
        host.Trees.Enqueue([101, 102, 103]);
        var limits = Linux(host);
        _ = limits.Mechanism;
        host.Commands.Clear();
        using var session = limits.Begin(All);
        Assert.Equal(RunLimits.SystemdRunArgs(All, Unit, Core), Assert.Single(host.Holders));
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
        var limits = Linux(host);
        limits.Begin(All);
        host.Holder = new(["0::/x", ""]);
        limits.Begin(All);
        Assert.Equal(["--unit=yawble-run-4242-1.scope", "--unit=yawble-run-4242-2.scope"],
            host.Holders.Select(h => h.Single(a => a.StartsWith("--unit=", StringComparison.Ordinal))));
    }

    [Fact]
    public void AHolderThatEnds_RefusesTheRun_WithSystemdRunsWords()
    {
        var host = new FakeHost { Holder = new([], "Failed to connect to bus: No medium found") };
        var e = Assert.Throws<SandboxStartException>(() => Linux(host).Begin(All));
        Assert.Equal(NativeSandboxBackend.PreflightStatus, e.Status);
        Assert.Equal("not started: the run's limits could not be applied: systemd-run did not make the run's scope: Failed to connect to bus: No medium found", e.Message);
        Assert.True(host.Holder.Disposed);
    }

    [Fact]
    public void AnAttachThatFailsForALiveProcess_RefusesTheRun()
    {
        var host = new FakeHost { Answer = a => new(a[0] == "busctl" ? 1 : 0, "", "") };
        host.Trees.Enqueue([101]);
        using var session = Linux(host).Begin(All);
        var e = Assert.Throws<SandboxStartException>(() => session.Attach(100));
        Assert.Equal($"not started: the run's limits could not be applied: moving into {Unit} failed for process 100", e.Message);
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
        using var session = Linux(host).Begin(All);
        session.Attach(100);
    }

    [Fact]
    public void ATreeThatNeverStopsGrowing_RefusesTheRun()
    {
        var host = new FakeHost();
        var next = 1000;
        var limits = Linux(host);
        using var session = limits.Begin(All);
        for (var i = 0; i < RunLimits.AttachPasses + 1; i++) host.Trees.Enqueue([next++]);
        var e = Assert.Throws<SandboxStartException>(() => session.Attach(100));
        Assert.Contains("kept growing", e.Message);
    }

    [Fact]
    public void AnOomKill_IsTheMemoryLimit()
    {
        var host = new FakeHost();
        host.Files[Folder + "/memory.events"] = "low 0\nhigh 0\nmax 12\noom 1\noom_kill 1\noom_group_kill 0\n";
        using var session = Linux(host).Begin(All);
        var exit = session.Finish(new SandboxExit(137, false));
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Memory, 512), exit.Limit);
        Assert.Equal("stopped: memory limit (512 MB)", exit.Limit!.Value.Reason);
    }

    [Fact]
    public void AScopeAlreadyStoppedByItsOomPolicy_IsTheMemoryLimitByItsResult()
    {
        var host = new FakeHost();
        host.Answer = a => a is ["systemctl", "--user", "show", "--property=Result", "--value", Unit] ? new(0, "oom-kill\n", "") : new(0, "", "");
        using var session = Linux(host).Begin(All);
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Memory, 512), session.Finish(new SandboxExit(-1, false)).Limit);
    }

    [Fact]
    public void AStoppedScopeWithAnotherResult_IsNoLimit()
    {
        var host = new FakeHost();
        host.Answer = a => a[0] == "systemctl" ? new(0, "success\n", "") : new(0, "", "");
        using var session = Linux(host).Begin(All);
        Assert.Null(session.Finish(new SandboxExit(1, false)).Limit);
    }

    [Fact]
    public void ARefusedFork_InARunThatFailed_IsTheProcessLimit()
    {
        var host = new FakeHost();
        host.Files[Folder + "/memory.events"] = "oom 0\noom_kill 0\n";
        host.Files[Folder + "/pids.events"] = "max 3\n";
        using var session = Linux(host).Begin(All);
        var exit = session.Finish(new SandboxExit(1, false));
        Assert.Equal("stopped: process limit (64)", exit.Limit!.Value.Reason);
    }

    [Fact]
    public void ARefusedFork_InARunThatStillExited0_IsNoLimit()
    {
        var host = new FakeHost();
        host.Files[Folder + "/memory.events"] = "oom_kill 0\n";
        host.Files[Folder + "/pids.events"] = "max 3\n";
        using var session = Linux(host).Begin(All);
        Assert.Null(session.Finish(new SandboxExit(0, false)).Limit);
    }

    [Fact]
    public void ATimedOutRun_IsNotALimitStop_AndFinishIsReadOnce()
    {
        var host = new FakeHost();
        host.Files[Folder + "/memory.events"] = "oom_kill 1\n";
        using var session = Linux(host).Begin(All);
        Assert.Null(session.Finish(new SandboxExit(0, true)).Limit);
        // The same answer later, even though the file says otherwise now.
        Assert.Null(session.Finish(new SandboxExit(137, false)).Limit);
    }

    [Fact]
    public void AMemoryEventWithNoMemoryLimit_IsNotNamed()
    {
        var host = new FakeHost();
        host.Files[Folder + "/memory.events"] = "oom_kill 1\n";
        using var session = Linux(host).Begin(new ComputeLimits(600, 3600, null, null, 64));
        Assert.Null(session.Finish(new SandboxExit(137, false)).Limit);
    }

    [Fact]
    public void Dispose_StopsTheScope_KillsTheHolder_AndResetsTheUnit_Once()
    {
        var host = new FakeHost();
        var session = Linux(host).Begin(All);
        host.Commands.Clear();
        session.Dispose();
        session.Dispose();
        Assert.True(host.Holder.Disposed);
        Assert.Equal(["systemctl | --user | stop | " + Unit, "systemctl | --user | reset-failed | " + Unit], host.Commands.Select(Joined));
    }

    [Fact]
    public void NoLimitsSet_NoScope()
    {
        var host = new FakeHost();
        var session = Linux(host).Begin(new ComputeLimits(600, 3600, null, null, null));
        Assert.Same(RunLimitSession.None, session);
        Assert.Empty(host.Holders);
    }

    // ---- Linux: the prlimit fallback

    [Theory]
    [InlineData(1)] // the user manager is not reachable
    [InlineData(-1)] // systemd-run is missing (checked by PATH below)
    public void Detect_PrlimitWhenThereIsNoUserManager_ItsProbeLine(int probeExit)
    {
        var host = new FakeHost { Answer = _ => new(1, "", "Failed to connect to bus") };
        if (probeExit == -1) host.Tools.Remove("systemd-run");
        var limits = Linux(host);
        Assert.Equal(RunLimitMechanism.Prlimit, limits.Mechanism);
        var check = limits.Check()!;
        Assert.True(check.Ok);
        Assert.StartsWith("limits: prlimit fallback, CPU not limited.", check.Message);
        Assert.Equal(RunLimits.PrlimitMessage, check.Message);
    }

    [Fact]
    public void Prlimit_SetsDataAndNproc_OnEveryProcessOfTheTree()
    {
        var host = new FakeHost { Answer = a => a[0] == "systemd-run" ? new(1, "", "") : new(0, "", "") };
        host.Trees.Enqueue([101]);
        var limits = Linux(host);
        _ = limits.Mechanism;
        host.Commands.Clear();
        using var session = limits.Begin(All);
        Assert.Empty(host.Holders);
        session.Attach(100);
        Assert.Equal(
        [
            "prlimit | --pid | 100 | --nproc=64:64 | --data=536870912:536870912",
            "prlimit | --pid | 101 | --nproc=64:64 | --data=536870912:536870912",
        ], host.Commands.Select(Joined));
        // No events to read: a limit hit is not named.
        Assert.Null(session.Finish(new SandboxExit(137, false)).Limit);
    }

    [Fact]
    public void Prlimit_OnlyTheLimitsThatAreSet_AndNoneForCpuAlone()
    {
        Assert.Equal(["prlimit", "--pid", "7", "--nproc=10:10"], RunLimits.PrlimitArgs(new ComputeLimits(1, 1, null, 50, 10), 7));
        Assert.Equal(["prlimit", "--pid", "7", "--data=1048576:1048576"], RunLimits.PrlimitArgs(new ComputeLimits(1, 1, 1, null, null), 7));
        Assert.Null(RunLimits.PrlimitArgs(new ComputeLimits(1, 1, null, 50, null), 7));
        var host = new FakeHost { Answer = _ => new(1, "", "") };
        Assert.Same(RunLimitSession.None, Linux(host).Begin(new ComputeLimits(1, 1, null, 50, null)));
    }

    [Fact]
    public void Prlimit_NeverLimitsAddressSpace()
    {
        // RLIMIT_AS counts reserved address space, so Node/V8-based agent CLIs would not start under a low memoryMb.
        // No prlimit call, for any mix of limits, carries --as (or its short form -v) or names AS.
        int?[] memories = [null, 1, 64, 512, 4096];
        int?[] processes = [null, 1, 64];
        int?[] cpus = [null, 50];
        foreach (var m in memories)
        foreach (var p in processes)
        foreach (var c in cpus)
        {
            var argv = RunLimits.PrlimitArgs(new ComputeLimits(1, 1, m, c, p), 42);
            if (argv is null) continue;
            Assert.DoesNotContain(argv, a => a.StartsWith("--as", StringComparison.Ordinal)
                || a.StartsWith("-v", StringComparison.Ordinal) || a.Contains("AS", StringComparison.Ordinal));
            if (m is not null) Assert.Contains($"--data={m * 1024L * 1024L}:{m * 1024L * 1024L}", argv);
        }

        // The calls a session really makes, over a growing tree.
        var host = new FakeHost { Answer = a => a[0] == "systemd-run" ? new(1, "", "") : new(0, "", "") };
        host.Trees.Enqueue([101, 102]);
        var limits = Linux(host);
        _ = limits.Mechanism;
        host.Commands.Clear();
        using var session = limits.Begin(All);
        session.Attach(100);
        var prlimits = host.Commands.Where(cmd => cmd[0] == "prlimit").ToList();
        Assert.Equal(3, prlimits.Count);
        Assert.All(prlimits, cmd =>
        {
            Assert.DoesNotContain(cmd, a => a.StartsWith("--as", StringComparison.Ordinal) || a.StartsWith("-v", StringComparison.Ordinal));
            Assert.Contains(cmd, a => a.StartsWith("--data=", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void Prlimit_FailingOnALiveProcess_RefusesTheRun()
    {
        var host = new FakeHost { Answer = _ => new(1, "", "") };
        using var session = Linux(host).Begin(All);
        var e = Assert.Throws<SandboxStartException>(() => session.Attach(100));
        Assert.Equal("not started: the run's limits could not be applied: prlimit failed for process 100", e.Message);
    }

    [Fact]
    public void Detect_NeitherMechanism_IsAFailedCheckWithItsFix()
    {
        var host = new FakeHost { Answer = _ => new(1, "", "") };
        host.Tools.Remove("prlimit");
        var limits = Linux(host);
        Assert.Equal(RunLimitMechanism.None, limits.Mechanism);
        Assert.Equal(new HostCheck("run-limits", false, RunLimits.NoneMessage, RunLimits.NoneFix), limits.Check());
        Assert.Same(RunLimitSession.None, limits.Begin(All));
    }

    // ---- macOS: setrlimit through the run's shell

    [Fact]
    public void MacOS_ProbeLine_SaysWhatItCannotLimit_AndRunsNoCommand()
    {
        var host = new FakeHost();
        var limits = new RunLimits(RunLimitOs.MacOS, host, Core);
        Assert.Equal(RunLimitMechanism.Setrlimit, limits.Mechanism);
        Assert.Equal(new HostCheck("run-limits", true,
            "limits: setrlimit process limit only (RLIMIT_NPROC, counted over all of the person's processes); macOS cannot limit a run's memory or CPU.", null),
            limits.Check());
        Assert.Empty(host.Commands);
        Assert.False(RunLimits.MacHonoursMemoryRlimit);
    }

    [Fact]
    public void MacOS_TheCommandLineSetsRlimitNproc_ToTheUsersCountPlusTheLimit()
    {
        var host = new FakeHost { UserProcesses = 300 };
        using var session = new RunLimits(RunLimitOs.MacOS, host, Core).Begin(All);
        var request = new JsonObject { ["process"] = new JsonObject { ["commandLine"] = "claude -p 'hi'", ["timeout"] = 5 } };
        var applied = JsonNode.Parse(session.ApplyToRequest(request.ToJsonString()))!;
        Assert.Equal("ulimit -u 364 || exit 125; claude -p 'hi'", applied["process"]!["commandLine"]!.GetValue<string>());
        Assert.Equal(5, applied["process"]!["timeout"]!.GetValue<int>());
        session.Attach(100);
        Assert.Empty(host.Commands);
        Assert.Empty(host.Holders);
        Assert.Null(session.Finish(new SandboxExit(1, false)).Limit);
    }

    [Fact]
    public void MacOS_TheProcessLimitNeverPassesTheHardLimit()
    {
        Assert.Equal(364, RunLimits.MacProcessLimit(300, 64, null));
        Assert.Equal(350, RunLimits.MacProcessLimit(300, 64, 350));
        Assert.Equal(364, RunLimits.MacProcessLimit(300, 64, 2000));
    }

    [Fact]
    public void MacOS_MemoryOrCpuAlone_ChangesNothing()
    {
        var host = new FakeHost();
        Assert.Same(RunLimitSession.None, new RunLimits(RunLimitOs.MacOS, host, Core).Begin(new ComputeLimits(1, 1, 512, 50, null)));
    }

    [Fact]
    public void Windows_HasNoMechanismHere_AndNoProbeLine()
    {
        var host = new FakeHost();
        var limits = new RunLimits(RunLimitOs.Other, host, Core);
        Assert.Equal(RunLimitMechanism.None, limits.Mechanism);
        Assert.Null(limits.Check());
        Assert.Empty(host.Commands);
    }

    // ---- The pieces read from the host

    [Theory]
    [InlineData("123 (bash) S 45 123 123 0 -1", 45)]
    [InlineData("200 (a) b (c)) R 7 200 200", 7)]
    [InlineData("300 (with space) S 1 300", 1)]
    [InlineData("garbage", null)]
    public void ProcStat_ReadsTheParent_PastAnyParenthesesInTheName(string stat, int? parent) =>
        Assert.Equal(parent, ProcStat.Parent(stat));

    [Theory]
    [InlineData("low 0\nhigh 0\nmax 4\noom 1\noom_kill 2\n", "oom_kill", 2)]
    [InlineData("low 0\nhigh 0\nmax 4\noom 1\noom_kill 2\n", "max", 4)]
    [InlineData("max 0\n", "max", 0)]
    [InlineData("", "max", 0)]
    [InlineData(null, "oom_kill", 0)]
    public void EventCount_ReadsTheExactKey(string? events, string key, long count) =>
        Assert.Equal(count, RunLimits.EventCount(events, key));

    [Fact]
    public void TheStartupProbe_CarriesTheLimitsLine_OnLinux()
    {
        var limits = Linux(new FakeHost());
        var checks = new HostChecks(_ => null, _ => true, null, limits.Check).RunLinux();
        Assert.DoesNotContain(checks, c => c.Id == "run-limits");
        // Run() adds it on Linux and macOS only; on this OS it is the same list the core reports.
        var all = new HostChecks(_ => null, _ => true, null, limits.Check).Run();
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) Assert.Equal(RunLimits.ScopeMessage, all.Single(c => c.Id == "run-limits").Message);
        else Assert.Empty(all);
    }
}
