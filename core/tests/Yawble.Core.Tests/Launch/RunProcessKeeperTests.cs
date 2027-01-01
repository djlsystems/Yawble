using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>A process table that is only a list: nothing here is a real process, and ending one only takes it off the list.</summary>
internal sealed class FakeRunOs : IRunProcessOs
{
    private readonly Lock _lock = new();
    private readonly Dictionary<int, (DateTimeOffset Started, string Name, long Memory, int Parent, string? Key)> _alive = [];

    public static readonly DateTimeOffset T0 = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    public int Self => 999_999;

    /// <summary>Pids whose End fails (access denied, say) while they are listed here.</summary>
    public HashSet<int> Refuse { get; } = [];

    /// <summary>Every End that ended a process, in order.</summary>
    public List<int> Ended { get; } = [];

    public void Spawn(int pid, int parent, DateTimeOffset started, string name = "node", long memoryMb = 100, string? key = null)
    {
        lock (_lock) _alive[pid] = (started, name, memoryMb * 1024 * 1024, parent, key);
    }

    public void Gone(int pid)
    {
        lock (_lock) _alive.Remove(pid);
    }

    public bool Alive(int pid)
    {
        lock (_lock) return _alive.ContainsKey(pid);
    }

    public RunOsProcess? Find(int pid)
    {
        lock (_lock) return _alive.TryGetValue(pid, out var p) ? new RunOsProcess(pid, p.Started, p.Name, p.Memory, p.Key) : null;
    }

    public IReadOnlyList<RunOsEntry> List()
    {
        lock (_lock) return [.. _alive.Select(a => new RunOsEntry(a.Key, a.Value.Parent, (a.Value.Started - DateTimeOffset.UnixEpoch).Ticks / 10))];
    }

    public bool End(int pid, DateTimeOffset startedAt)
    {
        lock (_lock)
        {
            if (Refuse.Contains(pid)) return false;
            if (!_alive.TryGetValue(pid, out var p)) return true;
            if (!RunProcessKeeper.Same(p.Started, startedAt)) return true;
            _alive.Remove(pid);
            Ended.Add(pid);
            return true;
        }
    }
}

/// <summary>
/// Nothing a member run starts outlives it: the run marker (pid and creation time), the end of a run however it ends, the
/// start-up cleanup, the 10-minute sweep, the app's quit, the health check and its fix, runs.processes and the default
/// limits. Fakes only: no real process is listed or ended.
/// </summary>
public class RunProcessKeeperTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-runproc-").FullName;
    private readonly List<string> _log = [];

    private string MarkerPath => Path.Combine(_dir, RunProcessKeeper.FileName);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private RunProcessKeeper Keeper(RunRegistry registry, FakeRunOs os, TimeProvider? clock = null) =>
        new(registry, MarkerPath, os, clock ?? new QuotaClock(), line => { lock (_log) _log.Add(line); });

    private static LiveRun Live(string runKey, ISandboxProcess process, long? runId = 12, string team = "alpha", string member = "dev1", RunTree? tree = null) =>
        new(runKey, runId, team, member, RunKind.Headless, process,
            new RunSupervisor(process, 60, 0, new RunActivity(TimeProvider.System), null), new RunOutputBuffer(), tree);

    // ------------------------------------------------------------------ a run's end, however it ends

    public enum Ending { Finish, Stop, Timeout, DiskQuota }

    [Theory]
    [InlineData(Ending.Finish)]
    [InlineData(Ending.Stop)]
    [InlineData(Ending.Timeout)]
    [InlineData(Ending.DiskQuota)]
    public async Task ARunsGrandchild_IsEndedWithTheRun_HoweverItEnds(Ending ending)
    {
        await using var kit = await LaunchKit.StartAsync(idleSec: 3600, wallSec: ending == Ending.Timeout ? 60 : 3600);
        var os = new FakeRunOs();
        using var keeper = Keeper(kit.Registry, os);
        os.Spawn(7777, 1, FakeRunOs.T0.AddHours(-1), "explorer"); // the person's own program: never the run's
        int root = 0, child = 0, grandchild = 0;
        int[] markedPids = [];
        using var marked = new ManualResetEventSlim(false);
        kit.Backend.Script = async (req, p) =>
        {
            if (!LaunchKit.IsFor(req.ToJsonString(), "dev1")) { p.Exit(0); return; }
            await Wait.UntilAsync(() => kit.Registry.ForMember("alpha", "dev1") is not null, "the run to be registered");
            (root, child, grandchild) = (p.Id, p.Id + 100_000, p.Id + 200_000);
            os.Spawn(root, 1, FakeRunOs.T0, "wxc-exec");
            os.Spawn(child, root, FakeRunOs.T0.AddSeconds(1), "claude");
            os.Spawn(grandchild, child, FakeRunOs.T0.AddSeconds(2), "dotnet", 900);
            keeper.Refresh(kit.Registry.ForMember("alpha", "dev1")!);
            markedPids = [.. keeper.Marked().Values.Single().Select(m => m.Pid)]; // read here: a run that finishes takes its marks with it
            marked.Set();
            switch (ending)
            {
                case Ending.Finish:
                    // The CLI and its child end; the build it started escaped and still runs.
                    os.Gone(root);
                    os.Gone(child);
                    p.Exit(0);
                    break;
                case Ending.DiskQuota:
                    os.Gone(root);
                    p.ExitWith(new SandboxExit(1, false, new SandboxLimitHit(SandboxLimitKind.Disk, 512)));
                    break;
            }
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        Assert.True(marked.Wait(TimeSpan.FromSeconds(30), Ct), "the run's processes were not marked");
        Assert.Contains(grandchild, markedPids);
        if (ending == Ending.Stop) Assert.True(kit.Registry.Stop("alpha", "dev1"));

        var outcome = await kit.OutcomeAsync("dev1");
        var end = JsonDocument.Parse(outcome.Payload).RootElement.GetProperty("run").GetProperty("end").GetString();
        Assert.Equal(ending switch { Ending.Finish => "completed", Ending.Stop => "stopped", Ending.Timeout => "timeout", _ => "failed" }, end);
        Assert.Contains(grandchild, os.Ended);
        Assert.False(os.Alive(grandchild));
        Assert.True(os.Alive(7777), "an unmarked process is never ended");
        Assert.Empty(keeper.Marked());
        lock (_log) Assert.Contains(_log, l => l.Contains($"ended dotnet (pid {grandchild}, 900 MB, ran ") && l.Contains("its run ended"));
    }

    [Fact]
    public async Task AppQuit_EndsEveryMarkedProcess_AndLeavesTheMarkerEmpty()
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        var keeper = Keeper(registry, os);
        var process = new FakeProcess(RunKind.Headless);
        os.Spawn(process.Id, 1, FakeRunOs.T0, "wxc-exec");
        os.Spawn(process.Id + 100000, process.Id, FakeRunOs.T0.AddSeconds(1), "node");
        os.Spawn(7777, 1, FakeRunOs.T0, "code");
        var run = Live("r-quit", process);
        registry.Add(run);
        Assert.Equal(2, keeper.Marked()["r-quit"].Count);

        keeper.Dispose();

        Assert.Equal([process.Id, process.Id + 100000], os.Ended.Order());
        Assert.True(os.Alive(7777));
        var marker = JsonNode.Parse(await File.ReadAllTextAsync(MarkerPath, Ct))!;
        Assert.Empty(marker["runs"]!.AsArray());
        lock (_log) Assert.Contains(_log, l => l.Contains("the app is closing"));
    }

    // ------------------------------------------------------------------ the marker and the start-up cleanup

    [Fact]
    public void TheMarker_RecordsPidCreationTimeRunTeamAndMember_AndNeverAProcessThatStartedBeforeTheRun()
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        using var keeper = Keeper(registry, os);
        var process = new FakeProcess(RunKind.Headless);
        os.Spawn(process.Id, 1, FakeRunOs.T0, "wxc-exec");
        os.Spawn(process.Id + 100000, process.Id, FakeRunOs.T0.AddSeconds(3), "node");
        // A pid listed under the run that started before it: its parent's pid was reused. Never the run's.
        os.Spawn(process.Id + 200000, process.Id, FakeRunOs.T0.AddMinutes(-5), "svchost");
        registry.Add(Live("r-mark", process, runId: 41));

        var file = JsonNode.Parse(File.ReadAllText(MarkerPath))!;
        var run = file["runs"]!.AsArray().Single()!;
        Assert.Equal("r-mark", run["runKey"]!.GetValue<string>());
        Assert.Equal(41, run["runId"]!.GetValue<long>());
        Assert.Equal("alpha", run["team"]!.GetValue<string>());
        Assert.Equal("dev1", run["member"]!.GetValue<string>());
        var processes = run["processes"]!.AsArray().Select(p => (Pid: p!["pid"]!.GetValue<int>(), Started: DateTimeOffset.Parse(p["startedAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture))).ToList();
        Assert.Equal([(process.Id, FakeRunOs.T0), (process.Id + 100000, FakeRunOs.T0.AddSeconds(3))], processes);

        // A marked process that ends is dropped from the marker at the next look.
        os.Gone(process.Id + 100000);
        keeper.Refresh(registry.Get("r-mark")!);
        Assert.Equal([process.Id], keeper.Marked()["r-mark"].Select(p => p.Pid));
    }

    [Fact]
    public void StartUpCleanup_EndsAnEarlierSessionsLeftovers_AndSkipsAPidWhoseCreationTimeDiffers()
    {
        // Session one marks a run's processes, then the app is killed: nothing ends them, the marker stays.
        var os = new FakeRunOs();
        var first = new RunRegistry();
        var crashed = Keeper(first, os);
        var process = new FakeProcess(RunKind.Headless);
        os.Spawn(process.Id, 1, FakeRunOs.T0, "wxc-exec");
        os.Spawn(process.Id + 100000, process.Id, FakeRunOs.T0.AddSeconds(1), "node", 300);
        os.Spawn(process.Id + 200000, process.Id, FakeRunOs.T0.AddSeconds(2), "python");
        first.Add(Live("r-crash", process));
        Assert.Equal(3, crashed.Marked()["r-crash"].Count);

        // Before the next start: the root is gone, node still runs, and python's pid now belongs to another program.
        os.Gone(process.Id);
        os.Gone(process.Id + 200000);
        os.Spawn(process.Id + 200000, 1, FakeRunOs.T0.AddHours(2), "notepad");

        var clock = new QuotaClock();
        clock.Advance(FakeRunOs.T0.AddMinutes(30) - clock.GetUtcNow());
        using var next = Keeper(new RunRegistry(), os, clock);
        Assert.Equal(1, next.CleanUpEarlierSession());

        Assert.Equal([process.Id + 100000], os.Ended);
        Assert.True(os.Alive(process.Id + 200000), "a pid with another creation time is another process: left alone");
        Assert.Empty(next.Marked());
        Assert.Empty(JsonNode.Parse(File.ReadAllText(MarkerPath))!["runs"]!.AsArray());
        lock (_log)
        {
            Assert.Contains(_log, l => l.Contains($"alpha/dev1: ended node (pid {process.Id + 100000}, 300 MB, ran 29 min 59 s)") && l.Contains("earlier session"));
            Assert.Contains(_log, l => l.Contains($"pid {process.Id + 200000} is another process now (notepad") && l.Contains("left alone"));
        }
    }

    [Fact]
    public void StartUpCleanup_KeepsWhatItCouldNotEnd_ForTheHealthCheck_AndReadsAMissingOrBrokenMarkerAsNone()
    {
        var os = new FakeRunOs();
        using (var none = Keeper(new RunRegistry(), os)) Assert.Equal(0, none.CleanUpEarlierSession());
        File.WriteAllText(MarkerPath, "{ not json");
        using (var broken = Keeper(new RunRegistry(), os)) Assert.Equal(0, broken.CleanUpEarlierSession());

        var first = new RunRegistry();
        var crashed = Keeper(first, os);
        var process = new FakeProcess(RunKind.Headless);
        os.Spawn(process.Id, 1, FakeRunOs.T0, "wxc-exec");
        first.Add(Live("r-stuck", process));
        os.Refuse.Add(process.Id);

        using var next = Keeper(new RunRegistry(), os);
        Assert.Equal(0, next.CleanUpEarlierSession());
        var left = Assert.Single(next.Leftovers());
        Assert.Equal(("wxc-exec", process.Id, "alpha", "dev1"), (left.Name, left.Pid, left.Team, left.Member));
        lock (_log) Assert.Contains(_log, l => l.Contains("could not be ended") && l.Contains("stays marked"));
    }

    // ------------------------------------------------------------------ the clock set while a run goes

    public enum ListedBy { Job, JobOnADesktop, ParentPids, ParentPidsOnADesktop, Tree }

    private sealed class FakeJob : IRunJob
    {
        public List<int> Pids { get; } = [];
        public IReadOnlyList<int>? ProcessIds() => [.. Pids];
    }

    [Theory]
    [InlineData(ListedBy.Job, -5)]
    [InlineData(ListedBy.Job, 5)]
    [InlineData(ListedBy.JobOnADesktop, -5)]
    [InlineData(ListedBy.JobOnADesktop, 5)]
    [InlineData(ListedBy.ParentPids, -5)]
    [InlineData(ListedBy.ParentPids, 5)]
    [InlineData(ListedBy.ParentPidsOnADesktop, -5)]
    [InlineData(ListedBy.ParentPidsOnADesktop, 5)]
    [InlineData(ListedBy.Tree, -5)]
    [InlineData(ListedBy.Tree, 5)]
    public void ClockSet_AProcessTheRunStartsAfterwards_IsMarkedCountedAndEnded_AndOneFromBeforeTheRunIsNot(ListedBy by, int hours)
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        using var keeper = Keeper(registry, os);
        var process = new FakeProcess(RunKind.Headless);
        var (root, child, grandchild, old) = (process.Id, process.Id + 100000, process.Id + 200000, process.Id + 300000);
        os.Spawn(root, 1, FakeRunOs.T0, "wxc-exec", 10);
        // There an hour before the run, under a parent whose pid the run's process has now.
        os.Spawn(old, root, FakeRunOs.T0.AddHours(-1), "explorer", 5000);
        var job = new FakeJob();
        job.Pids.Add(root);
        var table = new FakeProcessTable();
        table.Add(root, table.Self, startedAt: 1000);
        var tree = by == ListedBy.Tree ? new RunTree(table, root, new RunTreeOptions { ObserveEvery = TimeSpan.Zero }) : null;
        tree?.Track();
        // A member's run on Windows is its job's process inside its hidden desktop's.
        ISandboxProcess sandbox = by is ListedBy.Job or ListedBy.JobOnADesktop ? new JobSandboxProcess(process, job) : process;
        if (by is ListedBy.JobOnADesktop or ListedBy.ParentPidsOnADesktop)
            sandbox = new DesktopSandboxProcess(sandbox, new HiddenDesktops(new HiddenDesktopTests.FakeDesktopApi(), "yawble-runs-7").For(RunOwner.Member)!);
        var run = Live("r-clock", sandbox, tree: tree);
        registry.Add(run);
        Assert.Equal([root], keeper.Marked()["r-clock"].Select(m => m.Pid));

        // Ten minutes into the run, after the clock was set. What only the job or the tree knows has no parent in the run by now.
        var at = FakeRunOs.T0.AddMinutes(10).AddHours(hours);
        var byParent = by is ListedBy.ParentPids or ListedBy.ParentPidsOnADesktop;
        os.Spawn(child, byParent ? root : 1, at, "claude", 200);
        os.Spawn(grandchild, byParent ? child : 1, at.AddSeconds(1), "dotnet", 900);
        job.Pids.AddRange([child, grandchild]);
        table.Add(child, root, startedAt: 2000);
        table.Add(grandchild, child, startedAt: 2001);
        tree?.Track();

        Assert.Equal([root, child, grandchild], keeper.Refresh(run).Select(p => p.Pid));
        Assert.Equal(1110.0, Assert.Single(keeper.Usage()).MemoryMb);
        Assert.Equal([root, child, grandchild], keeper.Marked()["r-clock"].Select(m => m.Pid));

        os.Gone(root);
        registry.Remove(run);
        Assert.Equal([child, grandchild], os.Ended.Order());
        Assert.True(os.Alive(old), "a process from before the run is never ended");
    }

    [Fact]
    public void ClockSetBack_AnotherProgramsChildWhoseParentPidTheRunGotLater_IsNotTheRuns()
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        using var keeper = Keeper(registry, os);
        var process = new FakeProcess(RunKind.Headless);
        var (root, reused, stranger) = (process.Id, process.Id + 100000, process.Id + 200000);
        os.Spawn(root, 1, FakeRunOs.T0, "wxc-exec");
        var run = Live("r-stale", process);
        registry.Add(run);
        // While the run goes the person starts a program, and its launcher (the pid `reused`) ends.
        os.Spawn(stranger, reused, FakeRunOs.T0.AddMinutes(5), "code");
        keeper.Refresh(run);
        // The clock goes back 5 h; then the run starts a process that gets the launcher's pid. By the clock the program is the younger.
        os.Spawn(reused, root, FakeRunOs.T0.AddMinutes(10).AddHours(-5), "node");

        Assert.Equal([root, reused], keeper.Refresh(run).Select(p => p.Pid));
        registry.Remove(run);
        Assert.Equal([root, reused], os.Ended.Order());
        Assert.True(os.Alive(stranger));
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(0)]
    [InlineData(5)]
    public void ClockSet_APidTheRunHadThatAnotherProgramHasNow_IsNotMarkedNorEnded(int hours)
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        using var keeper = Keeper(registry, os);
        var process = new FakeProcess(RunKind.Headless);
        var (root, child) = (process.Id, process.Id + 100000);
        os.Spawn(root, 1, FakeRunOs.T0, "sandbox-exec");
        os.Spawn(child, root, FakeRunOs.T0.AddSeconds(1), "node");
        var table = new FakeProcessTable();
        table.Add(root, table.Self);
        table.Add(child, root);
        var tree = new RunTree(table, root, new RunTreeOptions { ObserveEvery = TimeSpan.Zero });
        tree.Track();
        var run = Live("r-reused", process, tree: tree);
        registry.Add(run);
        Assert.Equal([root, child], keeper.Marked()["r-reused"].Select(m => m.Pid));

        // Both end (the tree, read every 250 ms, sees it), and both pids come back as the person's programs.
        var at = FakeRunOs.T0.AddMinutes(10).AddHours(hours);
        table.End(child);
        table.End(root);
        tree.Track();
        table.Add(root, 1);
        table.Add(child, 1);
        os.Spawn(root, 1, at, "chrome");
        os.Spawn(child, 1, at, "code");
        tree.Track();

        Assert.Empty(keeper.Refresh(run));
        registry.Remove(run);
        Assert.Empty(os.Ended);
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(5)]
    public void ClockSet_BeforeTheAppStartsAgain_LeftoversAreKnownByTheirStartKey_WhereTheirTimeOfDayMoved(int hours)
    {
        var os = new FakeRunOs();
        var first = new RunRegistry();
        var crashed = Keeper(first, os);
        var process = new FakeProcess(RunKind.Headless);
        var (root, child, reused) = (process.Id, process.Id + 100000, process.Id + 200000);
        os.Spawn(root, 1, FakeRunOs.T0, "bwrap", key: "boot-a:100");
        os.Spawn(child, root, FakeRunOs.T0.AddSeconds(1), "node", key: "boot-a:200");
        os.Spawn(reused, root, FakeRunOs.T0.AddSeconds(2), "python", key: "boot-a:300");
        first.Add(Live("r-linux", process));
        Assert.Equal(3, crashed.Marked()["r-linux"].Count);

        // The app is killed, the clock is set, the app starts: Linux now gives every process another time of day.
        os.Gone(root);
        os.Spawn(child, 1, FakeRunOs.T0.AddSeconds(1).AddHours(hours), "node", key: "boot-a:200");
        // A pid that is another program now, though its time of day happens to be the marked one.
        os.Spawn(reused, 1, FakeRunOs.T0.AddSeconds(2), "notepad", key: "boot-a:99999");

        using var next = Keeper(new RunRegistry(), os);
        Assert.Equal(1, next.CleanUpEarlierSession());
        Assert.Equal([child], os.Ended);
        Assert.True(os.Alive(reused));
        Assert.Empty(next.Marked());
    }

    [Fact]
    public void ThisComputersList_HasThisProcess_AndOnlyLinuxGivesAStartKey()
    {
        var os = SystemRunProcessOs.Instance;
        var self = Assert.Single(os.List(), p => p.Pid == os.Self);
        Assert.True(self.StartOrder > 0);
        Assert.Equal(OperatingSystem.IsLinux(), os.Find(os.Self)!.Value.StartKey is not null);
    }

    // ------------------------------------------------------------------ the sweep

    [Fact]
    public void TheSweep_EveryTenMinutesOnTheCoresClock_EndsOnlyMarkedProcessesOfRunsThatAreOver()
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        var clock = new QuotaClock();
        using var keeper = Keeper(registry, os, clock);
        os.Spawn(7777, 1, FakeRunOs.T0, "code"); // unmarked: never touched

        var going = new FakeProcess(RunKind.Headless);
        os.Spawn(going.Id, 1, FakeRunOs.T0, "wxc-exec");
        os.Spawn(going.Id + 100000, going.Id, FakeRunOs.T0.AddSeconds(1), "node");
        registry.Add(Live("r-going", going, member: "dev1"));

        var over = new FakeProcess(RunKind.Headless);
        os.Spawn(over.Id, 1, FakeRunOs.T0, "wxc-exec");
        os.Spawn(over.Id + 100000, over.Id, FakeRunOs.T0.AddSeconds(1), "dotnet");
        var overRun = Live("r-over", over, member: "dev2");
        registry.Add(overRun);
        // Its end could not end the build (access denied then): it is left for the sweep.
        os.Refuse.Add(over.Id + 100000);
        os.Gone(over.Id);
        registry.Remove(overRun);
        os.Refuse.Clear();
        Assert.Equal([over.Id + 100000], keeper.Marked()["r-over"].Select(p => p.Pid));

        clock.Advance(TimeSpan.FromMinutes(9));
        keeper.Tick();
        Assert.True(os.Alive(over.Id + 100000), "no sweep before 10 minutes");

        clock.Advance(TimeSpan.FromMinutes(1));
        keeper.Tick();
        Assert.Equal([over.Id + 100000], os.Ended);
        Assert.True(os.Alive(going.Id) && os.Alive(going.Id + 100000), "a going run's processes are never swept");
        Assert.True(os.Alive(7777), "an unmarked process is never swept");
        Assert.False(keeper.Marked().ContainsKey("r-over"));
        lock (_log) Assert.Contains(_log, l => l.Contains($"alpha/dev2: ended dotnet (pid {over.Id + 100000}") && l.Contains("sweep"));

        // The next sweep is 10 minutes after this one.
        os.Spawn(over.Id + 500000, 1, FakeRunOs.T0, "orphan");
        clock.Advance(TimeSpan.FromMinutes(9));
        keeper.Tick();
        Assert.Single(os.Ended);
    }

    // ------------------------------------------------------------------ the health check and its fix

    private static (RunRegistry Registry, FakeRunOs Os, RunProcessKeeper Keeper, int Pid) WithLeftover(RunProcessKeeperTests t, QuotaClock clock)
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        var keeper = t.Keeper(registry, os, clock);
        var process = new FakeProcess(RunKind.Headless);
        os.Spawn(process.Id, 1, FakeRunOs.T0, "wxc-exec");
        os.Spawn(process.Id + 100000, process.Id, FakeRunOs.T0.AddSeconds(10), "node", 256);
        var run = Live("r-left", process);
        registry.Add(run);
        os.Refuse.Add(process.Id + 100000);
        os.Gone(process.Id);
        registry.Remove(run);
        os.Refuse.Clear();
        return (registry, os, keeper, process.Id + 100000);
    }

    [Fact]
    public async Task TheHealthCheck_SaysNone_OrOneLinePerLeftover_WithItsProcessesOnTheWire()
    {
        var clock = new QuotaClock();
        clock.Advance(FakeRunOs.T0.AddSeconds(130) - clock.GetUtcNow());
        var empty = new DoctorService(new StubSystem(), null, null, null, null, null, clock, runLeftovers: Keeper(new RunRegistry(), new FakeRunOs(), clock));
        var none = (await empty.RunAsync(Ct)).Single(c => c.Id == "leftover-run-processes");
        Assert.Equal((DoctorStatus.Ok, "none"), (none.Status, none.Detail));
        Assert.Null(none.Fix);

        var (_, _, keeper, pid) = WithLeftover(this, clock);
        using var _k = keeper;
        var doctor = new DoctorService(new StubSystem(), null, null, null, null, null, clock, runLeftovers: keeper);
        var check = (await doctor.RunAsync(Ct)).Single(c => c.Id == "leftover-run-processes");
        Assert.Equal(DoctorStatus.Warn, check.Status);
        Assert.Equal($"node (pid {pid}, 256 MB, running 120 s) left by alpha/dev1", check.Detail);
        Assert.Equal(new DoctorFix("end-leftover-run-processes", "End 1 leftover process(es)", "run", true), check.Fix);

        var wire = (await new DoctorRpc(doctor).DispatchAsync("ops.doctor", null, Ct))!["checks"]!.AsArray()
            .Single(c => c!["id"]!.GetValue<string>() == "leftover-run-processes")!;
        var process = Assert.Single(wire["processes"]!.AsArray())!.AsObject();
        Assert.Equal(["name", "pid", "memoryMb", "runningForSec", "team", "member"], process.Select(kv => kv.Key));
        Assert.Equal("node", process["name"]!.GetValue<string>());
        Assert.Equal(pid, process["pid"]!.GetValue<int>());
        Assert.Equal(256.0, process["memoryMb"]!.GetValue<double>());
        Assert.Equal(120, process["runningForSec"]!.GetValue<long>());
        Assert.Equal(("alpha", "dev1"), (process["team"]!.GetValue<string>(), process["member"]!.GetValue<string>()));
        // Every other check carries no processes.
        Assert.All(wire.Parent!.AsArray().Where(c => c!["id"]!.GetValue<string>() != "leftover-run-processes"), c => Assert.Null(c!["processes"]));
    }

    [Fact]
    public async Task TheFix_AsksFirst_EndsOnConfirm_AndDoesNothingWhenTheListMovedSinceTheYes()
    {
        var clock = new QuotaClock();
        var (registry, os, keeper, pid) = WithLeftover(this, clock);
        using var _k = keeper;
        var doctor = new DoctorService(new StubSystem(), null, null, null, null, null, clock, runLeftovers: keeper);

        var ask = await doctor.RunFixAsync("end-leftover-run-processes", confirmed: false, Ct);
        Assert.True(ask.NeedsConfirm);
        Assert.False(ask.Done);
        Assert.Contains($"node (pid {pid}", ask.Message);
        var seen = Assert.Single(ask.Targets!);
        Assert.Contains($"pid {pid} started ", seen);
        Assert.Empty(os.Ended);

        // Another leftover since the person said yes: the yes does not cover it, nothing is ended.
        var other = new FakeProcess(RunKind.Headless);
        os.Spawn(other.Id, 1, FakeRunOs.T0, "wxc-exec");
        var otherRun = Live("r-other", other, member: "dev2");
        registry.Add(otherRun);
        os.Refuse.Add(other.Id);
        registry.Remove(otherRun);
        os.Refuse.Clear();
        var moved = await doctor.RunFixAsync("end-leftover-run-processes", confirmed: true, Ct, expected: ask.Targets);
        Assert.True(moved.Changed);
        Assert.True(moved.NeedsConfirm);
        Assert.Equal(2, moved.Targets!.Count);
        Assert.Empty(os.Ended);

        var done = await doctor.RunFixAsync("end-leftover-run-processes", confirmed: true, Ct, expected: moved.Targets);
        Assert.True(done.Done);
        Assert.Equal("ended 2 leftover run process(es)", done.Message);
        Assert.Equal(new[] { pid, other.Id }.Order(), os.Ended.Order());
        Assert.Empty(keeper.Leftovers());

        var nothing = await doctor.RunFixAsync("end-leftover-run-processes", confirmed: true, Ct);
        Assert.Equal((true, false, "no leftover run processes"), (nothing.Done, nothing.NeedsConfirm, nothing.Message));
    }

    [Fact]
    public void ALeftoverWhosePidWasReused_IsNotListed_NorEnded()
    {
        var clock = new QuotaClock();
        var (_, os, keeper, pid) = WithLeftover(this, clock);
        using var _k = keeper;
        os.Gone(pid);
        os.Spawn(pid, 1, FakeRunOs.T0.AddHours(3), "chrome");
        Assert.Empty(keeper.Leftovers());
        Assert.Equal(0, keeper.Sweep());
        Assert.True(os.Alive(pid));
    }

    // ------------------------------------------------------------------ runs.processes

    [Fact]
    public async Task RunsProcesses_AnswersEachGoingRun_InTheCardsShape()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        await bus.CreateTeamAsync("alpha", ct: Ct);
        var teamId = (await bus.TeamsAsync(Ct)).Single(t => t.Name == "alpha").Id;
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        using var keeper = Keeper(registry, os);
        var a = new FakeProcess(RunKind.Headless);
        os.Spawn(a.Id, 1, FakeRunOs.T0, "wxc-exec", 10);
        os.Spawn(a.Id + 100000, a.Id, FakeRunOs.T0.AddSeconds(1), "claude", 400);
        os.Spawn(a.Id + 200000, a.Id + 100000, FakeRunOs.T0.AddSeconds(2), "dotnet", 1250);
        registry.Add(Live("r-a", a, runId: 77));
        var b = new FakeProcess(RunKind.Interactive);
        os.Spawn(b.Id, 1, FakeRunOs.T0, "wxc-exec", 20);
        registry.Add(Live("r-b", b, runId: null, team: "_concierge", member: "concierge"));

        var routes = new RouteTable();
        new RunRoutes(bus, () => keeper).Register(routes);
        var route = routes.Find("runs.processes")!;
        Assert.Equal(RouteKind.Read, route.Kind);
        var answer = (await route.Handler(new Yawble.Core.Ipc.RpcArgs(null), Ct))!.AsObject();

        Assert.Equal(["at", "runs"], answer.Select(kv => kv.Key));
        Assert.EndsWith("Z", answer["at"]!.GetValue<string>());
        var runs = answer["runs"]!.AsArray().Select(r => r!.AsObject()).ToList();
        Assert.Equal(2, runs.Count);
        Assert.All(runs, r => Assert.Equal(["teamId", "team", "member", "runId", "processes", "memoryMb"], r.Select(kv => kv.Key)));
        Assert.Equal(["alpha", "_concierge"], runs.Select(r => r["team"]!.GetValue<string>()));
        var concierge = runs[1];
        Assert.Equal((0L, "_concierge", "concierge", 1, 20.0), (concierge["teamId"]!.GetValue<long>(), concierge["team"]!.GetValue<string>(),
            concierge["member"]!.GetValue<string>(), concierge["processes"]!.GetValue<int>(), concierge["memoryMb"]!.GetValue<double>()));
        Assert.Null(concierge["runId"]);
        var member = runs[0];
        Assert.Equal((teamId, "alpha", "dev1", 77L, 3, 1660.0), (member["teamId"]!.GetValue<long>(), member["team"]!.GetValue<string>(),
            member["member"]!.GetValue<string>(), member["runId"]!.GetValue<long>(), member["processes"]!.GetValue<int>(), member["memoryMb"]!.GetValue<double>()));

        // No keeper in the core: refused, not an empty answer.
        var bare = new RouteTable();
        new RunRoutes(bus, () => null).Register(bare);
        await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => bare.Find("runs.processes")!.Handler(new Yawble.Core.Ipc.RpcArgs(null), Ct));
    }

    [Fact]
    public async Task TheConciergesSystemStatus_SaysEachGoingRunsProcessesAndMemory()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        JsonNode? answer = JsonNode.Parse("""
            {"at":"2026-12-06T09:00:00.0000000Z","runs":[
              {"teamId":1,"team":"alpha","member":"dev1","runId":77,"processes":3,"memoryMb":1660.4},
              {"teamId":0,"team":"_concierge","member":"concierge","runId":null,"processes":1,"memoryMb":20}]}
            """);
        Task<JsonNode?> Ui(string method, JsonObject? p, CancellationToken ct) => method == "runs.processes"
            ? Task.FromResult(answer?.DeepClone())
            : throw new Yawble.Core.Ipc.RpcException("unknown_method", method);
        var tools = new Yawble.Core.Concierge.ConciergeReadTools(bus, Ui, db.ConnectionString, remote: true);

        var text = await tools.CallAsync("system_status", [], Ct);
        Assert.Contains("Runs' processes and memory now: alpha/dev1 (run 77): 3 processes, 1660.4 MB; _concierge/concierge: 1 process, 20 MB.", text);

        answer = JsonNode.Parse("""{"at":"2026-12-06T09:00:00.0000000Z","runs":[]}""");
        Assert.Contains("Runs' processes and memory: no run is going.", await tools.CallAsync("system_status", [], Ct));

        var unread = new Yawble.Core.Concierge.ConciergeReadTools(bus, (_, _, _) => throw new Yawble.Core.Ipc.RpcException("unavailable", "not followed"), db.ConnectionString, remote: true);
        Assert.Contains("Runs' processes and memory: not available from here (not followed); check not run.", await unread.CallAsync("system_status", [], Ct));
    }

    [Fact]
    public void RunsProcesses_IsARead_ForTheAuditLog_TheCloudLink_AndTheScreensDispatcher()
    {
        Assert.True(Yawble.Core.Provenance.AuditLog.IsReadOnly("runs.processes"));
        Assert.Equal(Yawble.Core.Link.RemoteAccess.Kind.Reads, Yawble.Core.Link.RemoteAccess.Kinds["runs.processes"]);
        Assert.True(Yawble.Core.Link.RemoteAccess.OnAllowList("runs.processes"));
        Assert.True(Yawble.Core.Ui.UiRpc.Handles("runs.processes"));
    }

    // ------------------------------------------------------------------ limits: defaults and the memory reason
    // ------------------------------------------------------------------ a hard limit (the disk quota) and its reason

    [Fact]
    public async Task ARunStoppedAtItsDiskQuota_SaysSoOnItsCard_AndAtTheEndOfItsOutput()
    {
        await using var kit = await LaunchKit.StartAsync(idleSec: 3600, wallSec: 3600);
        var output = new System.Text.StringBuilder();
        kit.Registry.Added += r => r.Output.Data += d => { lock (output) output.Append(System.Text.Encoding.UTF8.GetString(d.Span)); };
        kit.Backend.Script = (req, p) =>
        {
            p.ExitWith(LaunchKit.IsFor(req.ToJsonString(), "dev1") ? new SandboxExit(1, false, new SandboxLimitHit(SandboxLimitKind.Disk, 512)) : new SandboxExit(0, false));
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Failed, outcome.Type);
        Assert.Contains("stopped: disk quota (512 MB)", outcome.Payload);
        lock (output) Assert.Contains("[yawble] stopped: disk quota (512 MB)", output.ToString());
    }

    private sealed class CgroupHost(string? procs) : IRunScopeHost
    {
        public List<string> Read { get; } = [];
        public bool OnPath(string name) => true;
        public RunScopeCommandResult Run(IReadOnlyList<string> argv) => new(0, "", "");
        public IRunScopeHolder StartHolder(IReadOnlyList<string> argv) => throw new NotSupportedException();
        public string? ReadFile(string path) { Read.Add(path); return procs; }
        public IReadOnlyList<int> Descendants(int pid) => [];
        public bool Exists(int pid) => false;
    }

    private sealed class NoHolder : IRunScopeHolder
    {
        public string? ReadLine(TimeSpan timeout) => null;
        public string Error() => "";
        public void Dispose() { }
    }

    [Fact]
    public void ALinuxScope_ListsItsProcessesFromItsCgroup_OrNullWhenItCannot()
    {
        var host = new CgroupHost("4100\n4101\n\n 4102 \nx\n");
        var scope = new ScopeSession(host, "yawble-run-1-1.scope", "/user.slice/yawble-run-1-1.scope", new NoHolder());
        Assert.Equal([4100, 4101, 4102], scope.ProcessIds());
        Assert.Equal("/sys/fs/cgroup/user.slice/yawble-run-1-1.scope/cgroup.procs", Assert.Single(host.Read));
        Assert.Null(new ScopeSession(new CgroupHost(null), "u", "/u", new NoHolder()).ProcessIds());
        Assert.Null(new ScopeSession(host, "u", null, new NoHolder()).ProcessIds());
    }

    private sealed class StubSystem : IDoctorSystem
    {
        public string QuickCheck() => "ok";
        public IReadOnlyList<string> AppliedMigrations() => [];
        public IReadOnlyList<string> ShippedMigrations() => [];
        public long FreeBytesOnDataDrive() => 100L << 30;
        public IReadOnlyDictionary<string, long> TeamFolderSizes() => new Dictionary<string, long>();
        public long LogBytes() => 0;
        public SandboxState Sandbox() => new(null, "done", null, null);
        public LinkState Link() => new("off", null);
    }
}
