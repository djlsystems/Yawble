using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// On macOS (no PID namespace) the core ends a run's whole tree itself: SIGTERM, a grace, SIGKILL, then the run's
/// temp folder, then the run is done. All against <see cref="FakeProcessTable"/>: no real process, any OS.
/// </summary>
public class RunTreeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly RunTreeOptions Fast = new()
    {
        ObserveEvery = TimeSpan.Zero,
        Grace = TimeSpan.FromMilliseconds(200),
        KillWait = TimeSpan.FromMilliseconds(200),
        Poll = TimeSpan.FromMilliseconds(10),
    };

    [Fact]
    public void AChildThatIgnoresSigtermIsSigkilledAfterTheGrace()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var shell = table.Add(501, root, ignoresTerm: true);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        table.End(root);

        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.False(table.IsAlive(shell));
        var term = table.Log.Single(e => e.Pid == shell && e.Signal == RunTree.SIGTERM && !e.Group);
        var kill = table.Log.Single(e => e.Pid == shell && e.Signal == RunTree.SIGKILL && !e.Group);
        Assert.True(kill.At - term.At >= Fast.Grace - TimeSpan.FromMilliseconds(15), $"SIGKILL {(kill.At - term.At).TotalMilliseconds} ms after SIGTERM");
    }

    [Fact]
    public void AChildThatEndsOnSigtermIsNotSigkilled()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var child = table.Add(501, root);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        table.End(root);

        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.Equal(1, result.Signalled);
        Assert.DoesNotContain(table.Log, e => e.Signal == RunTree.SIGKILL);
        Assert.False(table.IsAlive(child));
    }

    [Fact]
    public void AGrandchildInItsOwnGroupIsKilledEvenAfterItsParentEnded()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var cli = table.Add(501, root);
        // The shell wrapper the CLI starts in a session of its own, and the build under it (in the shell's group).
        var shell = table.Add(502, cli, group: 502, ignoresTerm: true);
        var build = table.Add(503, shell, group: 502, ignoresTerm: true);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        // The CLI and the sandbox end: launchd (pid 1) adopts the shell.
        table.End(cli);
        table.End(root);
        Assert.Equal(1, table.Get(shell).ParentPid);

        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.False(table.IsAlive(shell));
        Assert.False(table.IsAlive(build));
        Assert.Contains(table.Log, e => e.Group && e.Pid == 502 && e.Signal == RunTree.SIGTERM);
        Assert.Contains(table.Log, e => e.Group && e.Pid == 502 && e.Signal == RunTree.SIGKILL);
    }

    [Fact]
    public void AProcessInARecordedGroupIsKilledThoughItsParentWasNeverSeen()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var shell = table.Add(502, root, group: 502);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        // Started and orphaned between two reads of the list: only its group says it is the run's.
        var orphan = table.Add(510, 1, group: 502, ignoresTerm: true);

        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.False(table.IsAlive(orphan));
        Assert.False(table.IsAlive(shell));
    }

    [Fact]
    public void AnUnkillableChildIsReportedAsASurvivor()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var stuck = table.Add(501, root, ignoresTerm: true, unkillable: true);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        table.End(root);

        var result = tree.Reap();

        Assert.Equal([stuck], result.Survivors);
    }

    [Fact]
    public void AReusedPidTheCoresGroupAndUnrelatedProcessesAreNeverSignalled()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var child = table.Add(501, root);
        // A child left in the core's own process group: it is signalled alone, never the core's group.
        var inCoreGroup = table.Add(502, root, group: table.SelfGroup);
        var stranger = table.Add(600, 1);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        table.End(child);
        table.End(root);
        // The pid comes back as another program.
        table.Add(501, 1);

        tree.Reap();

        Assert.True(table.IsAlive(501));
        Assert.True(table.IsAlive(stranger));
        Assert.False(table.IsAlive(inCoreGroup));
        Assert.DoesNotContain(table.Log, e => e.Pid == 501 || e.Pid == stranger || e.Group && e.Pid == table.SelfGroup);
    }

    [Fact]
    public void ARootThatIsNotTheCoresChildIsNotFollowed()
    {
        var table = new FakeProcessTable();
        var notOurs = table.Add(500, 1);
        table.Add(501, notOurs);
        var tree = new RunTree(table, notOurs, Fast);
        tree.Track();

        var result = tree.Reap();

        Assert.Equal(0, result.Signalled);
        Assert.Empty(table.Log);
    }

    [Fact]
    public void ARootPidThatIsNotThereAtTheFirstReadIsNeverFollowedLater()
    {
        var table = new FakeProcessTable();
        var tree = new RunTree(table, 500, Fast);
        tree.Track();
        // Later, another child of the core happens to get that pid.
        var later = table.Add(500, table.Self);
        table.Add(501, later);
        tree.Track();

        Assert.Equal(0, tree.Reap().Signalled);
        Assert.Empty(table.Log);
    }

    [Fact]
    public void AChildLeftInTheGroupOfALeaderThatEndedBeforeItWasSeenIsReaped()
    {
        var table = new FakeProcessTable();
        // The sandbox's process leads its group; the first read records it (and its group) just after the spawn.
        var root = table.Add(500, table.Self);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        // Between two reads: it starts a build in its group and ends; launchd adopts the build.
        var build = table.Add(501, root, group: 500, ignoresTerm: true);
        table.End(root);
        Assert.Equal(1, table.Get(build).ParentPid);

        tree.Observe();
        Assert.True(tree.Tracked.ContainsKey(build));
        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.False(table.IsAlive(build));
        Assert.Contains(table.Log, e => e.Group && e.Pid == 500 && e.Signal == RunTree.SIGKILL);
    }

    [Fact]
    public void ABuildBackgroundedByAShellThatWasSeenOnceAndThenEndedIsReaped()
    {
        // Seen on a Mac: the shell (its own group) runs `dotnet build &` and exits within a second.
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var cli = table.Add(501, root);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        var shell = table.Add(25720, cli, group: 25720);
        tree.Observe();
        Assert.True(tree.Tracked.ContainsKey(shell));
        // Between two reads: the build starts under the shell, the shell exits, the build is launchd's.
        var build = table.Add(25723, shell, group: 25720, ignoresTerm: true);
        table.End(shell);
        var sleep = table.Add(25735, build, group: 25720, ignoresTerm: true);
        Assert.Equal(1, table.Get(build).ParentPid);

        tree.Observe();
        Assert.True(tree.Tracked.ContainsKey(build));
        Assert.True(tree.Tracked.ContainsKey(sleep));
        table.End(cli);
        table.End(root);
        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.False(table.IsAlive(build));
        Assert.False(table.IsAlive(sleep));
        Assert.Contains(table.Log, e => e.Group && e.Pid == 25720 && e.Signal == RunTree.SIGTERM);
    }

    [Fact]
    public void AGroupIdReusedByAProcessFromBeforeTheRunIsNeverSignalled()
    {
        var table = new FakeProcessTable();
        // An unrelated process from before the run that has the same group id (and one with a ppid in the tree).
        var old = table.Add(700, 1, group: 502, startedAt: 0);
        var oldChild = table.Add(701, 503, group: 701, startedAt: 0);
        var before = RunTree.ListBefore(table);
        var root = table.Add(500, table.Self);
        var shell = table.Add(502, root, group: 502);
        var build = table.Add(503, shell, group: 502, ignoresTerm: true);
        var tree = new RunTree(table, root, Fast, before);
        tree.Track();
        table.End(shell);
        tree.Observe();

        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.False(table.IsAlive(build));
        Assert.True(table.IsAlive(old));
        Assert.True(table.IsAlive(oldChild));
        Assert.False(tree.Tracked.ContainsKey(old));
        Assert.DoesNotContain(table.Log, e => e.Pid is 700 or 701);
        // Not as a group either: 502 still holds a process that is not the run's, so its members go one by one.
        Assert.DoesNotContain(table.Log, e => e.Group && e.Pid == 502);
        Assert.Contains(table.Log, e => !e.Group && e.Pid == build && e.Signal == RunTree.SIGKILL);
    }

    [Fact]
    public void AGroupWhoseRecordedMembersAllEndedIsNotTheRunsWhenItsIdComesBack()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var shell = table.Add(502, root, group: 502);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        table.End(shell);
        tree.Observe();
        // The pid 502 comes back as another program's group leader, and a member joins it.
        var other = table.Add(502, 1, group: 502);
        var member = table.Add(503, other, group: 502);

        tree.Observe();
        tree.Reap();

        Assert.True(table.IsAlive(other));
        Assert.True(table.IsAlive(member));
        Assert.DoesNotContain(table.Log, e => e.Pid is 502 or 503);
    }

    [Fact]
    public void AnAdoptedProcessWithAnUnrelatedParentAndGroupIsReaped()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        // Found by the backstop (it holds a file under the run's folder): neither its ppid nor its pgid is the tree's.
        var holder = table.Add(800, 1, group: 800, ignoresTerm: true);
        var holderChild = table.Add(801, holder, group: 800, ignoresTerm: true);
        tree.Observe();
        Assert.False(tree.Tracked.ContainsKey(holder));

        Assert.Equal(1, tree.Adopt([holder]));
        Assert.Equal(0, tree.Adopt([holder]));
        table.End(root);
        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.False(table.IsAlive(holder));
        Assert.False(table.IsAlive(holderChild));
        Assert.Contains(table.Log, e => e.Group && e.Pid == 800 && e.Signal == RunTree.SIGKILL);
    }

    [Fact]
    public void AdoptIgnoresAProcessFromBeforeTheRunTheCoreAndPid1()
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self);
        var old = table.Add(900, 1, group: 900, startedAt: 0);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        table.Add(1, 0, group: 1, startedAt: 0);
        table.Add(table.Self, 1, group: table.SelfGroup, startedAt: 0);
        // A process of the run's age in the core's own group: taken alone, its group never.
        var inCoreGroup = table.Add(901, 1, group: table.SelfGroup);

        Assert.Equal(1, tree.Adopt([old, 1, table.Self, 0, 4242, inCoreGroup]));
        Assert.False(tree.Tracked.ContainsKey(old));
        Assert.False(tree.Tracked.ContainsKey(1));
        Assert.False(tree.Tracked.ContainsKey(table.Self));
        table.End(root);
        tree.Reap();

        Assert.True(table.IsAlive(old));
        Assert.True(table.IsAlive(1));
        Assert.True(table.IsAlive(table.Self));
        Assert.False(table.IsAlive(inCoreGroup));
        Assert.DoesNotContain(table.Log, e => e.Pid is 900 or 1 || e.Pid == table.Self || e.Group && e.Pid == table.SelfGroup);
    }

    // macOS's start times: microseconds of the clock as it was set when the process started.
    private const long Start = 1_800_000_000_000_000;
    private const long Minute = 60_000_000;

    [Theory]
    [InlineData(-5)]
    [InlineData(5)]
    public void ClockSet_WhatTheRunStartsAfterwardsIsTrackedEndedAndReported_AndWhatWasThereBeforeIsNot(int hours)
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self, startedAt: Start);
        // From an hour before the run: by the clock set back, younger than all the run starts from then on. One has a
        // group id the run gets, one a parent pid the run gets, one a pid that is free again later.
        var oldInGroup = table.Add(700, 1, group: 600, startedAt: Start - 60 * Minute);
        var oldChild = table.Add(701, 601, group: 701, startedAt: Start - 60 * Minute);
        var oldPid = table.Add(603, 1, startedAt: Start - 60 * Minute);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        table.End(oldPid);

        var at = Start + 10 * Minute + hours * 60 * Minute;
        var shell = table.Add(600, root, group: 600, startedAt: at);
        var build = table.Add(601, shell, group: 600, ignoresTerm: true, startedAt: at + 1);
        var stuck = table.Add(602, shell, group: 602, ignoresTerm: true, unkillable: true, startedAt: at + 2);
        var reused = table.Add(603, shell, group: 603, startedAt: at + 3);
        tree.Observe();
        // Started and orphaned between two reads: only its group says it is the run's.
        var orphan = table.Add(604, 1, group: 600, startedAt: at + 4);
        tree.Observe();
        Assert.Equal([root, shell, build, stuck, reused, orphan], tree.Tracked.Keys.Order());
        table.End(root);

        var result = tree.Reap();

        Assert.Equal([stuck], result.Survivors);
        Assert.Equal([shell, build, stuck, reused, orphan], result.SignalledPids);
        Assert.All(new[] { shell, build, reused, orphan }, pid => Assert.False(table.IsAlive(pid), $"{pid} outlived the run"));
        Assert.True(table.IsAlive(oldInGroup));
        Assert.True(table.IsAlive(oldChild));
        Assert.DoesNotContain(table.Log, e => e.Pid is 700 or 701 || e.Group && e.Pid == 600);
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(5)]
    public void ClockSet_TheBackstopTakesAProcessStartedAfterwards_AndNeverOneFromBeforeTheRun(int hours)
    {
        var table = new FakeProcessTable();
        var root = table.Add(500, table.Self, startedAt: Start);
        var old = table.Add(900, 1, startedAt: Start - 60 * Minute);
        table.Add(1, 0, group: 1, startedAt: 0);
        table.Add(table.Self, 1, group: table.SelfGroup, startedAt: Start - 90 * Minute);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        var holder = table.Add(800, 1, group: 800, ignoresTerm: true, startedAt: Start + 10 * Minute + hours * 60 * Minute);
        tree.Observe();
        Assert.False(tree.Tracked.ContainsKey(holder));

        Assert.Equal(1, tree.Adopt([holder, old, 1, table.Self]));
        table.End(root);
        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.Equal([holder], result.SignalledPids);
        Assert.False(table.IsAlive(holder));
        Assert.True(table.IsAlive(old) && table.IsAlive(1) && table.IsAlive(table.Self));
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(0)]
    [InlineData(5)]
    public void ClockSetBeforeTheRun_AnOlderProgramHoldingTheRunsFolderIsLeftAlone_AndWhatTheRunStartedBeforeTheFirstReadIsNot(int hours)
    {
        var table = new FakeProcessTable();
        // Started an hour before the run, then the clock was set: back 5 h, it looks 4 h younger than the run.
        var older = table.Add(900, 1, startedAt: Start - 60 * Minute - hours * 60 * Minute);
        var root = table.Add(500, table.Self, startedAt: Start);
        var shell = table.Add(501, root, group: 501, startedAt: Start + 1);
        var build = table.Add(502, shell, group: 502, ignoresTerm: true, startedAt: Start + 2);
        var tree = new RunTree(table, root, Fast);
        tree.Track();
        Assert.Equal([root, shell, build], tree.Tracked.Keys.Order());
        table.End(root);

        Assert.Equal(0, tree.Adopt([older]));
        var result = tree.Reap();

        Assert.Empty(result.Survivors);
        Assert.Equal([shell, build], result.SignalledPids);
        Assert.True(table.IsAlive(older));
        Assert.DoesNotContain(table.Log, e => e.Pid == older);
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(0)]
    [InlineData(5)]
    public void ClockSetBeforeTheRun_AnOrphanTheRunMadeBeforeTheFirstReadIsTaken_AndAnOlderProgramIsNot_ByTheListFromBeforeTheSpawn(int hours)
    {
        var table = new FakeProcessTable();
        var older = table.Add(900, 1, startedAt: Start - 60 * Minute - hours * 60 * Minute);
        var before = RunTree.ListBefore(table);
        var root = table.Add(500, table.Self, startedAt: Start);
        // Its shell ended before the first read: nothing but the folder it holds says it is the run's.
        var orphan = table.Add(502, 1, group: 501, ignoresTerm: true, startedAt: Start + 2);
        var tree = new RunTree(table, root, Fast, before);
        tree.Track();
        Assert.Equal([root], tree.Tracked.Keys);
        table.End(root);

        Assert.Equal(1, tree.Adopt([older, orphan]));
        var result = tree.Reap();

        Assert.Equal([orphan], result.SignalledPids);
        Assert.False(table.IsAlive(orphan));
        Assert.True(table.IsAlive(older));
    }

    [Theory]
    [InlineData(-5, false)]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(-5, true)]
    [InlineData(0, true)]
    [InlineData(5, true)]
    public void AnOlderProgramHoldingTheRunsFolderIsLeftAlone_WhenTheListFromBeforeTheSpawnIsEmptyOrLacksTheCore(int hours, bool cutOff)
    {
        var table = new FakeProcessTable();
        var older = table.Add(900, 1, startedAt: Start - 60 * Minute - hours * 60 * Minute);
        var listed = table.Add(899, 1, startedAt: Start - 60 * Minute);
        // The read before the spawn gives nothing, or a part without the core (which always runs); the next ones are whole.
        table.Listed = p => cutOff && p.Pid == listed;
        var before = RunTree.ListBefore(table);
        table.Listed = null;
        var root = table.Add(500, table.Self, startedAt: Start);
        var child = table.Add(501, root, startedAt: Start + 1);
        var tree = new RunTree(table, root, Fast, before);
        tree.Track();
        Assert.Equal([root, child], tree.Tracked.Keys.Order());
        table.End(root);

        Assert.Equal(0, tree.Adopt([older]));
        var result = tree.Reap();

        Assert.Equal([child], result.SignalledPids);
        Assert.True(table.IsAlive(older));
        Assert.DoesNotContain(table.Log, e => e.Pid == older);
    }

    [Fact]
    public void AdoptOnATreeThatIsNotFollowedTakesNothing()
    {
        var table = new FakeProcessTable();
        var notOurs = table.Add(500, 1);
        var tree = new RunTree(table, notOurs, Fast);
        var p = table.Add(800, 1);

        Assert.Equal(0, tree.Adopt([p]));
        Assert.Equal(0, tree.Reap().Signalled);
        Assert.Empty(table.Log);
    }

    [Fact]
    public async Task TheRunsTempFolderGoesOnlyAfterTheTreeIsGoneAndTheRunEndsAfterThat()
    {
        var table = new FakeProcessTable();
        var p = new FakeProcess(RunKind.Headless);
        var root = table.Add(p.Id, table.Self);
        var shell = table.Add(p.Id + 1, root, group: p.Id + 1, ignoresTerm: true);
        var build = table.Add(p.Id + 2, shell, group: p.Id + 1, ignoresTerm: true);
        var tree = new RunTree(table, root, Fast);
        int? aliveAtRemoval = null;
        var removedAfterLog = -1;
        var s = new RunSupervisor(p, 60, 0, new RunActivity(TimeProvider.System), null, tree: tree, treeGone: () =>
        {
            aliveAtRemoval = table.AliveCount;
            removedAfterLog = table.Log.Count;
        });
        var run = s.RunAsync(Ct);
        await Wait.UntilAsync(() => tree.Tracked.Count == 3, "the tree to be recorded");
        Assert.Null(aliveAtRemoval);
        // The CLI exits 0 on its own; its shell and the hung build live on (as seen on a Mac).
        table.End(root);
        p.Exit(0);

        var exit = await run;

        Assert.Equal(RunEnd.Completed, exit.End);
        Assert.Equal(0, aliveAtRemoval);
        Assert.Equal(table.Log.Count, removedAfterLog);
        Assert.Contains(table.Log, e => e.Pid == build && e.Signal == RunTree.SIGKILL);
        Assert.False(exit.TreeSurvived);
        Assert.Equal(0, exit.LeftBehind);
        Assert.Equal(2, exit.TreeSignalled);
    }

    [Fact]
    public async Task ASupervisedRunWhoseChildCannotBeKilledRecordsTreeSurvived()
    {
        var table = new FakeProcessTable();
        var p = new FakeProcess(RunKind.Headless);
        var root = table.Add(p.Id, table.Self);
        table.Add(p.Id + 1, root, ignoresTerm: true, unkillable: true);
        var tree = new RunTree(table, root, Fast);
        var removed = false;
        var s = new RunSupervisor(p, 60, 0, new RunActivity(TimeProvider.System), null, tree: tree, treeGone: () => removed = true);
        var run = s.RunAsync(Ct);
        await Wait.UntilAsync(() => tree.Tracked.Count == 2, "the tree to be recorded");
        table.End(root);
        p.Exit(0);

        var exit = await run;

        Assert.True(exit.TreeSurvived);
        Assert.Equal(1, exit.LeftBehind);
        // The folder is removed anyway, after the kill: what is left is reported, not waited on forever.
        Assert.True(removed);
    }

    private const string RunFolder = "/private/var/folders/xy/T/yr-0123abcd";

    [Fact]
    public async Task AProcessHoldingTheRunFolderOutsideTheTreeAndItsGroupIsReapedBeforeTheFolderGoesAndReported()
    {
        var table = new FakeProcessTable();
        var p = new FakeProcess(RunKind.Headless);
        var before = RunTree.ListBefore(table);
        var root = table.Add(p.Id, table.Self);
        var tree = new RunTree(table, root, Fast, before);
        // A build launchd's from the start, in a group of its own, with MSBuild's temp files under yr-*.
        var build = table.Add(p.Id + 7, 1, group: p.Id + 7, ignoresTerm: true);
        var holders = new FakeRunFolderHolders(table, RunFolder, build);
        bool? buildAliveAtRemoval = null;
        var log = new List<string>();
        var s = new RunSupervisor(p, 60, 0, new RunActivity(TimeProvider.System), null, tree: tree,
            treeGone: () => buildAliveAtRemoval = table.IsAlive(build), holders: holders, runFolder: RunFolder, log: log.Add);
        var run = s.RunAsync(Ct);
        await Wait.UntilAsync(() => tree.Tracked.Count == 1, "the root to be recorded");
        Assert.DoesNotContain(build, tree.Tracked.Keys);
        table.End(root);
        p.Exit(0);

        var exit = await run;

        Assert.Equal([RunFolder], holders.Asked);
        Assert.False(buildAliveAtRemoval);
        Assert.Contains(table.Log, e => e.Pid == build && e.Signal == RunTree.SIGKILL);
        Assert.True(exit.TreeSurvived);
        Assert.Equal(0, exit.LeftBehind);
        Assert.Equal(1, exit.TreeSignalled);
        var line = Assert.Single(log);
        Assert.Equal($"run teardown: tree survived: {build} (run-folder, reaped)", line);
    }

    [Fact]
    public async Task NothingHoldingTheRunFolderLeavesTreeSurvivedFalseAndLogsNothing()
    {
        var table = new FakeProcessTable();
        var p = new FakeProcess(RunKind.Headless);
        // The person's own shell, cd'd into the folder before the run: not the run's, never signalled.
        var before = table.Add(p.Id + 9, 1, startedAt: 0);
        var root = table.Add(p.Id, table.Self);
        var child = table.Add(p.Id + 1, root);
        var tree = new RunTree(table, root, Fast);
        var holders = new FakeRunFolderHolders(table, RunFolder, before);
        var removed = false;
        var log = new List<string>();
        var s = new RunSupervisor(p, 60, 0, new RunActivity(TimeProvider.System), null, tree: tree,
            treeGone: () => removed = true, holders: holders, runFolder: RunFolder, log: log.Add);
        var run = s.RunAsync(Ct);
        await Wait.UntilAsync(() => tree.Tracked.Count == 2, "the tree to be recorded");
        table.End(root);
        p.Exit(0);

        var exit = await run;

        Assert.Equal([RunFolder], holders.Asked);
        Assert.True(removed);
        Assert.False(table.IsAlive(child));
        Assert.True(table.IsAlive(before));
        Assert.DoesNotContain(table.Log, e => e.Pid == before);
        Assert.False(exit.TreeSurvived);
        Assert.Equal(0, exit.LeftBehind);
        Assert.Empty(log);
    }

    [Fact]
    public async Task ARunFolderHolderThatOutlivesSigkillIsLeftBehindAndLoggedWithTheTreesSurvivor()
    {
        var table = new FakeProcessTable();
        var p = new FakeProcess(RunKind.Headless);
        var before = RunTree.ListBefore(table);
        var root = table.Add(p.Id, table.Self);
        var stuck = table.Add(p.Id + 1, root, ignoresTerm: true, unkillable: true);
        var tree = new RunTree(table, root, Fast, before);
        var holder = table.Add(p.Id + 5, 1, group: p.Id + 5, ignoresTerm: true, unkillable: true);
        var log = new List<string>();
        var s = new RunSupervisor(p, 60, 0, new RunActivity(TimeProvider.System), null, tree: tree,
            holders: new FakeRunFolderHolders(table, RunFolder, holder), runFolder: RunFolder, log: log.Add);
        var run = s.RunAsync(Ct);
        await Wait.UntilAsync(() => tree.Tracked.Count == 2, "the tree to be recorded");
        table.End(root);
        p.Exit(0);

        var exit = await run;

        Assert.True(exit.TreeSurvived);
        Assert.Equal(2, exit.LeftBehind);
        Assert.Equal($"run teardown: tree survived: {stuck} (tree, still running after SIGKILL), {holder} (run-folder, still running after SIGKILL)",
            Assert.Single(log));
    }

    [Fact]
    public async Task TheRunRecordSaysTreeSurvivedWhenAProcessOfTheRunOutlivedSigkill()
    {
        var table = new FakeProcessTable();
        RunTree? tree = null;
        await using var kit = await LaunchKit.StartAsync(runTrees: pid =>
        {
            var root = table.Add(pid, table.Self);
            table.Add(pid + 100000, root, ignoresTerm: true, unkillable: true);
            return tree = new RunTree(table, root, Fast);
        });
        kit.Backend.Script = async (req, p) =>
        {
            if (!LaunchKit.Env(req).GetValueOrDefault("CLAUDE_CONFIG_DIR", "").Contains("dev1")) { p.Exit(0); return; }
            await Wait.UntilAsync(() => tree is { Tracked.Count: 2 }, "dev1's tree to be recorded");
            table.End(p.Id);
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build", ct: Ct);
        await kit.OutcomeAsync("dev1");

        var record = kit.Records.All().First(r => r.Member == "dev1");
        Assert.True(record.TreeSurvived);
        Assert.Contains("still running after SIGTERM and SIGKILL", record.Reason);
    }

    [Fact]
    public void MacProcessTableListsThisProcess()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("libproc is macOS's");
        var table = MacProcessTable.Instance;
        var self = table.List().Single(p => p.Pid == table.Self);
        Assert.Equal(table.SelfGroup, self.GroupId);
        Assert.True(self.StartedAt > 0);
    }
}

/// <summary>The backstop with no OS behind it: the given pids hold the folder while they are alive in the table.</summary>
internal sealed class FakeRunFolderHolders(FakeProcessTable table, string folder, params int[] holding) : IRunFolderHolders
{
    public List<string> Asked { get; } = [];

    public IReadOnlyList<int> Under(string asked)
    {
        Asked.Add(asked);
        return asked == folder ? [.. holding.Where(table.IsAlive)] : [];
    }
}

/// <summary>
/// A process table with no OS behind it. SIGTERM ends a process unless it ignores it; SIGKILL ends it unless it is
/// unkillable; an ended parent's children go to pid 1, as launchd adopts them. The core's own process is in it from the
/// start, as in the OS's list.
/// </summary>
internal sealed class FakeProcessTable : IProcessTable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<int, Proc> _procs = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private long _starts;

    public sealed record Entry(int Pid, int Signal, bool Group, TimeSpan At);

    private sealed class Proc
    {
        public required ProcessEntry Info { get; set; }
        public bool IgnoresTerm { get; init; }
        public bool Unkillable { get; init; }
    }

    public FakeProcessTable() => Add(Self, 1, group: SelfGroup, startedAt: 0);

    public int Self => 1000;
    public int SelfGroup => 1000;
    public List<Entry> Log { get; } = [];

    /// <summary>Which processes <see cref="List"/> gives; null: all.</summary>
    public Func<ProcessEntry, bool>? Listed { get; set; }

    /// <param name="startedAt">Its start time; by default one after the last process added (0: before any run).</param>
    public int Add(int pid, int parent, int? group = null, bool ignoresTerm = false, bool unkillable = false, long? startedAt = null)
    {
        lock (_lock)
        {
            var g = group ?? (parent is 1 or 1000 ? pid : _procs.TryGetValue(parent, out var pp) ? pp.Info.GroupId : pid);
            _procs[pid] = new Proc { Info = new ProcessEntry(pid, parent, g, startedAt ?? ++_starts), IgnoresTerm = ignoresTerm, Unkillable = unkillable };
            return pid;
        }
    }

    public ProcessEntry Get(int pid)
    {
        lock (_lock) return _procs[pid].Info;
    }

    public bool IsAlive(int pid)
    {
        lock (_lock) return _procs.ContainsKey(pid);
    }

    /// <summary>How many are alive, the core's own process not counted.</summary>
    public int AliveCount
    {
        get { lock (_lock) return _procs.Keys.Count(pid => pid != Self); }
    }

    public void End(int pid)
    {
        lock (_lock)
        {
            if (!_procs.Remove(pid)) return;
            foreach (var child in _procs.Values.Where(c => c.Info.ParentPid == pid)) child.Info = child.Info with { ParentPid = 1 };
        }
    }

    public IReadOnlyList<ProcessEntry> List()
    {
        lock (_lock) return [.. _procs.Values.Select(p => p.Info).Where(p => Listed?.Invoke(p) ?? true)];
    }

    public void Signal(int pid, int signal)
    {
        lock (_lock)
        {
            Log.Add(new Entry(pid, signal, false, _clock.Elapsed));
            Deliver(pid, signal);
        }
    }

    public void SignalGroup(int pgid, int signal)
    {
        lock (_lock)
        {
            Log.Add(new Entry(pgid, signal, true, _clock.Elapsed));
            foreach (var pid in _procs.Values.Where(p => p.Info.GroupId == pgid).Select(p => p.Info.Pid).ToList()) Deliver(pid, signal);
        }
    }

    private void Deliver(int pid, int signal)
    {
        if (!_procs.TryGetValue(pid, out var p)) return;
        if (signal == RunTree.SIGTERM && p.IgnoresTerm) return;
        if (signal == RunTree.SIGKILL && p.Unkillable) return;
        End(pid);
    }
}
