using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scheduling;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Scheduling;

/// <summary>A budget the test sets.</summary>
internal sealed class FakeRunMemoryBudget(long mb) : IRunMemoryBudget
{
    public long Mb { get; set; } = mb;

    public long BudgetMb() => Mb;
}

/// <summary>
/// The memory budget as a start gate at run admission: a queued run starts only while the going runs' measured memory is
/// below the budget, one run always starts when none is going, a running run is never stopped, and every answer that
/// reports a queued run says when it waits for memory rather than a slot. Fakes only: a fake budget and fake usage.
/// </summary>
public class RunMemoryGateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-runmem-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ the rule

    [Fact]
    public void TheGate_AdmitsUnderTheBudget_WaitsAtOrOverIt_AndNeverWhenNoRunIsGoing()
    {
        Assert.Null(RunMemoryGate.Check(new RunMemoryUse(2, 999.9), 1000));
        Assert.Equal(new MemoryWait(1000, 1000), RunMemoryGate.Check(new RunMemoryUse(1, 1000), 1000));
        Assert.Equal(new MemoryWait(12800, 9830), RunMemoryGate.Check(new RunMemoryUse(3, 12799.6), 9830));
        // No run going: one can always start, however small the budget.
        Assert.Null(RunMemoryGate.Check(RunMemoryUse.None, 0));
        Assert.Null(RunMemoryGate.Open.Check());

        var budget = new FakeRunMemoryBudget(2048);
        var use = new RunMemoryUse(1, 1024);
        var gate = new RunMemoryGate(budget, () => use);
        Assert.Null(gate.Check());
        use = new RunMemoryUse(2, 2048);
        Assert.Equal(new MemoryWait(2048, 2048), gate.Check());
        budget.Mb = 4096; // read at every check
        Assert.Null(gate.Check());
    }

    [Fact]
    public void TheWaitText_SaysGbAsRunMemoryBudgetGb_RoundedDown()
    {
        Assert.Equal("waiting for memory (12.5 GB of 9.5 GB in use)", new MemoryWait(12800, 9830).Text);
        Assert.Equal("waiting for memory (1 GB of 1 GB in use)", new MemoryWait(1024, 1024).Text);
        Assert.Equal("waiting for memory (0 GB of 16 GB in use)", new MemoryWait(0, 16384).Text);
        // Rounded down like RunMemoryBudget.Gb (the Settings row): 16232 MB is 15.85 GB, never "15.9" or "16.0".
        Assert.Equal("waiting for memory (15.8 GB of 16 GB in use)", new MemoryWait(16232, 16384).Text);
        Assert.Equal("waiting for memory (9.5 GB of 15.8 GB in use)", new MemoryWait(9830, 16232).Text);
        Assert.Equal("2 run(s) queued, waiting for memory (1 GB of 1 GB in use).", new RunSlots(1, 4, 2) { MemoryWait = new(1024, 1024) }.QueuedText);
        Assert.Equal("2 run(s) queued for a slot.", new RunSlots(1, 4, 2).QueuedText);
        Assert.Equal("Queued · position 1 of 2 · waiting for memory (1 GB of 1 GB in use)", SchedulerSnapshot.QueuedLabel("run", 1, 2, new(1024, 1024)));
        Assert.Equal("waiting for memory (1 GB of 1 GB in use) (position 3)", SchedulerSnapshot.QueuedLabel("interactive", 3, 4, new(1024, 1024)));
        Assert.Equal("Queued · position 1 of 2", SchedulerSnapshot.QueuedLabel("run", 1, 2));
        Assert.Equal("waiting for a run slot (position 3)", SchedulerSnapshot.QueuedLabel("interactive", 3, 4));
    }

    [Fact]
    public void Admission_UnderTheBudgetBySlots_OverItNoneWhileARunGoes_OneWhenNoneGoes_AndASlotWaitIsNoMemoryWait()
    {
        var over = new MemoryWait(5000, 4000);
        Assert.Equal([1, 2], RunScheduler.Admit(0, 2, [1, 2, 3], null, out var wait));
        Assert.Null(wait);
        Assert.Empty(RunScheduler.Admit(1, 4, [1, 2, 3], over, out wait));
        Assert.Equal(over, wait);
        Assert.Equal([1], RunScheduler.Admit(0, 4, [1, 2, 3], over, out wait));
        Assert.Equal(over, wait); // the rest wait for memory
        Assert.Equal([1], RunScheduler.Admit(0, 4, [1], over, out wait));
        Assert.Null(wait); // nobody is left waiting
        Assert.Empty(RunScheduler.Admit(2, 2, [1, 2], over, out wait));
        Assert.Null(wait); // no slot is free: waiting for a slot as today
    }

    [Fact]
    public void ABurstFarBelowTheBudget_AllStartWithoutAMeasure()
    {
        var budget = new FakeRunMemoryBudget(16_384);
        var use = new RunMemoryUse(1, 1000);
        var gate = new RunMemoryGate(budget, () => use);

        Assert.Null(gate.Check()); // only reports: counts nothing
        // Eight ready runs, memory far below the budget: every one starts, no measure in between.
        for (var i = 0; i < 8; i++) Assert.Null(gate.TryStart());
        Assert.Null(gate.Check()); // 1000 MB measured + 8 x 512 MB estimated, still below 16 GB
        Assert.Equal(512, RunMemoryGate.StartEstimateMb);

        // The measure counts them at their measured size; the estimates are dropped.
        use = new RunMemoryUse(9, 4000);
        gate.Measured();
        Assert.Null(gate.TryStart());

        // Over the budget the answer is the budget's wait, measured or not.
        gate.Measured();
        use = new RunMemoryUse(3, 20_000);
        Assert.Equal(new MemoryWait(20_000, 16_384), gate.TryStart());
        Assert.Equal(new MemoryWait(20_000, 16_384), gate.TryStart());
    }

    [Fact]
    public void ABurstNearTheBudget_StopsWhereTheEstimatesReachIt_UntilTheNextMeasure()
    {
        var budget = new FakeRunMemoryBudget(4096);
        var use = new RunMemoryUse(2, 2500);
        var gate = new RunMemoryGate(budget, () => use);

        // 2500 MB measured: four starts are counted at 512 MB each (3012, 3524, 4036 before each of the next three are
        // below 4096), and the four estimates reach 4548: the fifth waits.
        for (var i = 0; i < 4; i++) Assert.Null(gate.TryStart());
        Assert.Equal(new MemoryWait(4548, 4096), gate.Check()); // what the queued runs see: the measured memory and the estimates
        Assert.Equal(new MemoryWait(4548, 4096), gate.TryStart()); // held: counted nothing
        Assert.Equal(new MemoryWait(4548, 4096), gate.TryStart());

        // The next measure finds the four smaller than estimated: one more starts, and its estimate reaches the budget.
        use = new RunMemoryUse(6, 3700);
        gate.Measured();
        Assert.Null(gate.TryStart());
        Assert.Equal(new MemoryWait(4212, 4096), gate.TryStart());

        // The caller's own estimate: with 2 GB per start, two starts reach a 4 GB budget.
        var big = new RunMemoryGate(new FakeRunMemoryBudget(4096), () => RunMemoryUse.None, startEstimateMb: 2048);
        Assert.Null(big.TryStart());
        Assert.Null(big.TryStart());
        Assert.Equal(new MemoryWait(4096, 4096), big.TryStart());
    }

    [Fact]
    public void OneRunAlwaysStarts_WhenNoneGoes_HoweverSmallTheBudget_AndThatStartIsCountedToo()
    {
        var budget = new FakeRunMemoryBudget(256); // below a single start's estimate
        var use = RunMemoryUse.None;
        var gate = new RunMemoryGate(budget, () => use);

        Assert.Null(gate.TryStart()); // none goes: it starts
        Assert.Equal(new MemoryWait(512, 256), gate.TryStart()); // the next waits for memory
        gate.Measured();
        Assert.Null(gate.TryStart()); // measured: still none goes (it ended at once), so one starts again

        // The one run that starts when none goes, although memory said wait (the bus's own rule), is counted as a start too.
        gate.Measured();
        use = new RunMemoryUse(0, 0);
        gate.Started();
        Assert.Equal(new MemoryWait(512, 256), gate.Check());
        gate.Measured();
        Assert.Null(gate.Check());
    }

    [Fact]
    public void WithNoBudget_StartsAreNeverHeld()
    {
        // No budget (no setting and the machine's memory unknown): starts are never held, however many.
        var gate = new RunMemoryGate(new FakeRunMemoryBudget(long.MaxValue), () => new RunMemoryUse(2, 3000));
        for (var i = 0; i < 20; i++) Assert.Null(gate.TryStart());
        gate.Started();
        Assert.Null(gate.Check());
        Assert.Null(RunMemoryGate.Open.TryStart());
        Assert.Null(RunMemoryGate.Open.TryStart());
    }

    // ------------------------------------------------------------------ the setting

    [Fact]
    public void TheSavedSetting_DrivesTheGate_WithoutARestart_AndClearedItIsSixtyPercentOfTheMachine()
    {
        var dbPath = Path.Combine(_dir, "p.db");
        var cs = $"Data Source={dbPath};Pooling=False";
        Yawble.Core.Tests.Bus.TemplateDb.CopyTo(dbPath); // the migrated copy, not 105 migration steps
        var store = new Yawble.Core.Policy.PolicyStore(cs);
        var global = Yawble.Core.Tests.Policy.PolicyFixtures.Global;
        long machine = 16384; // a fake 16 GB computer
        var budget = new PolicyRunMemoryBudget(() => store.GetGlobal().App, () => machine);
        var use = new RunMemoryUse(1, 5000);
        var gate = new RunMemoryGate(budget, () => use);

        // No setting: 60% of the machine.
        Assert.Equal(9830, budget.BudgetMb());
        Assert.Null(gate.Check());

        // A saved app.runMemoryMb applies at the next check.
        store.SaveGlobal(global with { App = global.App with { RunMemoryMb = 4096 } });
        Assert.Equal(4096, budget.BudgetMb());
        Assert.Equal(new MemoryWait(5000, 4096), gate.Check());
        Assert.Equal("waiting for memory (4.8 GB of 4 GB in use)", gate.Check()!.Text);

        // Cleared: back to the default.
        store.SaveGlobal(global with { App = global.App with { RunMemoryMb = null } });
        Assert.Equal(9830, budget.BudgetMb());
        Assert.Null(gate.Check());
        machine = 32768;
        Assert.Equal(19660, budget.BudgetMb()); // the machine's memory is read at every check too

        // No setting and the machine's memory unknown: no gate.
        machine = 0;
        Assert.Equal(long.MaxValue, budget.BudgetMb());
        use = new RunMemoryUse(3, 1e9);
        Assert.Null(gate.Check());

        // An unreadable policy counts as no setting.
        var logged = new List<string>();
        var broken = new PolicyRunMemoryBudget(() => throw new InvalidOperationException("locked"), () => 16384, logged.Add);
        Assert.Equal(9830, broken.BudgetMb());
        Assert.Equal(9830, broken.BudgetMb());
        Assert.Single(logged);

        // The core's own: the saved policy over this computer's memory, as the helper computes it.
        store.SaveGlobal(global with { App = global.App with { RunMemoryMb = 2048 } });
        Assert.Equal(2048, PolicyRunMemoryBudget.From(cs).BudgetMb());
        store.SaveGlobal(global with { App = global.App with { RunMemoryMb = null } });
        Assert.Equal(Yawble.Core.Policy.RunMemoryBudget.EffectiveMb(store.GetGlobal().App, Yawble.Core.Policy.RunMemoryBudget.MachineMemoryMb()),
            PolicyRunMemoryBudget.From(cs).BudgetMb());
    }

    // ------------------------------------------------------------------ the bus

    [Fact]
    public async Task ABurstFarBelowTheBudget_TheBusAdmitsEveryReadyRun_WithoutAMeasure()
    {
        string[] members = ["a1", "a2", "a3", "a4", "a5", "a6"];
        await using var bus = new MemoryBus(limit: 8, budgetMb: 16_384, mbPerRun: 1000, autoMeasure: false);
        var engine = await bus.StartAsync(members);
        foreach (var m in members) await engine.PersonTellAsync("Alpha", m, "job", ct: Ct);

        // Six ready runs with slots and memory to spare: all start, no measure (the keeper's tick) needed.
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 6, "all six run");
        Assert.Equal(6, bus.AdmittedMembers().Count);
        Assert.Null((await engine.RunSlotsAsync(Ct)).MemoryWait);
    }

    [Fact]
    public async Task ABurstNearTheBudget_TheBusStopsAtTheEstimates_AndTheRestWaitForMemoryUntilTheNextMeasure()
    {
        string[] members = ["a1", "a2", "a3", "a4", "a5", "a6"];
        // The runs measure at nothing yet: only the gate's 512 MB per start counts. 2 GB: four starts reach it.
        await using var bus = new MemoryBus(limit: 8, budgetMb: 2048, mbPerRun: 0, autoMeasure: false);
        var engine = await bus.StartAsync(members);
        foreach (var m in members) await engine.PersonTellAsync("Alpha", m, "job", ct: Ct);

        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 4, "four run");
        await Wait.UntilAsync(async () => (await engine.RunSlotsAsync(Ct)).MemoryWait == new MemoryWait(2048, 2048), "the rest wait for memory");
        await Task.Delay(300, Ct); // the bus's own polls admit nothing more
        Assert.Equal(4, bus.AdmittedMembers().Count);
        Assert.Equal(new MemoryWait(2048, 2048), (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a6").MemoryWait);

        // The measure finds the four small: the last two start.
        bus.Measure();
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 6, "the rest after the measure");
        await Wait.UntilAsync(async () => (await engine.RunSlotsAsync(Ct)).MemoryWait is null, "no memory wait left");
        lock (bus.Cancelled) Assert.Empty(bus.Cancelled);
    }

    [Fact]
    public async Task WithNoBudget_TheBusAdmitsBySlotsAtOnce_NoMeasureNeeded()
    {
        await using var bus = new MemoryBus(limit: 4, budgetMb: long.MaxValue, mbPerRun: 1000, autoMeasure: false);
        var engine = await bus.StartAsync("a1", "a2", "a3");
        foreach (var m in new[] { "a1", "a2", "a3" }) await engine.PersonTellAsync("Alpha", m, "job", ct: Ct);
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 3, "all three admitted");
        Assert.Null((await engine.RunSlotsAsync(Ct)).MemoryWait);
    }

    /// <summary>
    /// A bus whose runs each use <paramref name="mbPerRun"/> MB while they go, under a fake budget. With
    /// <paramref name="autoMeasure"/> the runs' memory is measured every 50 ms (the run-process keeper's tick, sped up);
    /// without it only <see cref="Measure"/> measures.
    /// </summary>
    private sealed class MemoryBus(int limit, long budgetMb, double mbPerRun, int otherRuns = 0, bool autoMeasure = true) : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly FakeRunMemoryBudget Budget = new(budgetMb);
        public readonly Dictionary<string, TaskCompletionSource> Gates = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Cancelled = [];
        public int Going;
        public int OtherRuns = otherRuns; // sandboxed runs outside the bus (a script's), each using mbPerRun
        public ScriptedRunner Runner = null!;
        public BusEngine Engine = null!;
        public RunMemoryGate Gate = null!;
        private readonly CancellationTokenSource _stopMeasuring = new();

        /// <summary>What the keeper's tick does: the gate counts the runs started since, then admission runs again.</summary>
        public void Measure()
        {
            Gate.Measured();
            Engine.MemoryMeasured();
        }

        public TaskCompletionSource GateOf(string who)
        {
            lock (Gates) return Gates.TryGetValue(who, out var g) ? g : Gates[who] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public RunMemoryUse Use()
        {
            var runs = Volatile.Read(ref Going) + Volatile.Read(ref OtherRuns);
            return new RunMemoryUse(runs, runs * mbPerRun);
        }

        public async Task<BusEngine> StartAsync(params string[] members)
        {
            Runner = new ScriptedRunner
            {
                Default = async (run, ct) =>
                {
                    if (run.Member.Role == MemberRole.Manager) return RunResult.Ok;
                    Interlocked.Increment(ref Going);
                    try
                    {
                        await GateOf(run.Member.Qualified).Task.WaitAsync(ct);
                        return RunResult.Ok;
                    }
                    catch (OperationCanceledException)
                    {
                        lock (Cancelled) Cancelled.Add(run.Member.Qualified);
                        throw;
                    }
                    finally { Interlocked.Decrement(ref Going); }
                },
            };
            Gate = new RunMemoryGate(Budget, Use);
            Engine = new BusEngine(Db.OpenStore(), Runner, new BusOptions
            {
                MaxConcurrentAgents = () => limit,
                MemoryGate = Gate,
                SafetyPoll = TimeSpan.FromMilliseconds(100),
            });
            await Engine.CreateTeamAsync("Alpha", ct: Ct);
            foreach (var m in members) await Engine.AddMemberAsync("Alpha", m, ct: Ct);
            await Engine.StartAsync(Ct);
            if (autoMeasure)
            {
                _ = Task.Run(async () =>
                {
                    while (!_stopMeasuring.IsCancellationRequested)
                    {
                        try { await Task.Delay(50, _stopMeasuring.Token); }
                        catch (OperationCanceledException) { return; }
                        Measure();
                    }
                });
            }
            return Engine;
        }

        public List<string> AdmittedMembers() =>
            [.. Runner.AdmittedNames().Where(n => !n.EndsWith("/Manager", StringComparison.Ordinal))];

        private RpcDispatcher? _rpc;

        /// <summary>An RPC as the window calls it (UiRpc over this bus's engine).</summary>
        public async Task<JsonNode?> Call(string method, object args)
        {
            if (_rpc is null)
            {
                var terminals = new TerminalHub(new AppEvents());
                var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
                var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
                var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
                var ui = new UiRpc(Engine, new PolicyStore(Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                    new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, Engine), terminals, 16_384);
                _rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui);
            }
            return await _rpc.DispatchAsync(method, System.Text.Json.JsonSerializer.SerializeToNode(args)!.AsObject(), Ct);
        }

        /// <summary>The terminal banner, the bus.deliverables item and the deliverables.list row (with its member) of <paramref name="member"/>'s tell.</summary>
        public async Task<(JsonObject Banner, JsonObject Item, JsonObject Row, JsonObject Worker)> WireOf(string member, long deliverable)
        {
            var teamId = (await Engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
            var memberId = (await Engine.AgentCardsAsync(teamId, Ct)).Single(c => c.Member.Name == member).Member.Id;
            var banner = (await Call("terminal.banner", new { memberId }))!.AsObject();
            var item = (await Call("bus.deliverables", new { teamId }))!.AsArray().Single(w => w!["id"]!.GetValue<long>() == deliverable)!.AsObject();
            var row = (await Call("deliverables.list", new { teamId }))!["deliverables"]!.AsArray().Single(w => w!["id"]!.GetValue<long>() == deliverable)!.AsObject();
            var worker = row["members"]!.AsArray().Single(m => m!["name"]!.GetValue<string>() == member)!.AsObject();
            return (banner, item, row, worker);
        }

        public async ValueTask DisposeAsync()
        {
            await _stopMeasuring.CancelAsync();
            lock (Gates) foreach (var g in Gates.Values) g.TrySetResult();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task UnderTheBudget_QueuedRunsAreAdmittedBySlotsAsBefore()
    {
        await using var bus = new MemoryBus(limit: 4, budgetMb: 10_000, mbPerRun: 1000);
        var engine = await bus.StartAsync("a1", "a2", "a3");
        foreach (var m in new[] { "a1", "a2", "a3" }) await engine.PersonTellAsync("Alpha", m, "job", ct: Ct);
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 3, "all three admitted");
        Assert.Null((await engine.RunSlotsAsync(Ct)).MemoryWait);
    }

    [Fact]
    public async Task OverTheBudget_QueuedRunsWaitForMemory_EveryQueuedAnswerSaysSo_ARunningRunIsNeverStopped_AndARunsEndAdmitsTheNext()
    {
        await using var bus = new MemoryBus(limit: 4, budgetMb: 1024, mbPerRun: 1024);
        var engine = await bus.StartAsync("a1", "a2", "a3", "a4");
        var a1Tell = await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 1, "a1 running");

        // a1 uses 1.0 GB of a 1.0 GB budget: a2 and a3 wait for memory with three slots free.
        var a2Tell = await engine.PersonTellAsync("Alpha", "a2", "job", ct: Ct);
        await engine.PersonTellAsync("Alpha", "a3", "job", ct: Ct);
        var expected = new MemoryWait(1024, 1024);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a3").MemoryWait is not null, "a3 waits for memory");
        await Task.Delay(300, Ct); // further passes admit nothing
        Assert.Equal(["Alpha/a1"], bus.AdmittedMembers());

        // MCP status (and the Concierge's team status): each queued member carries the wait.
        var status = await engine.TeamStatusAsync("Alpha", Ct);
        Assert.Equal(("queued", expected), (status.Single(s => s.Name == "a2").State, status.Single(s => s.Name == "a2").MemoryWait));
        Assert.Null(status.Single(s => s.Name == "a1").MemoryWait);
        // The member cards.
        var teamId = (await engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
        var cards = await engine.AgentCardsAsync(teamId, Ct);
        Assert.Equal((WaitStates.Queued, expected), (cards.Single(c => c.Member.Name == "a3").State, cards.Single(c => c.Member.Name == "a3").MemoryWait));
        Assert.Null(cards.Single(c => c.Member.Name == "a1").MemoryWait);
        var screenCards = await engine.AgentCardsForScreenAsync(teamId, Ct);
        Assert.Equal(expected, screenCards.Single(c => c.Member.Name == "a2").MemoryWait);
        // The run slots (system status, the overview, the MCP status line).
        var slots = await engine.RunSlotsAsync(Ct);
        Assert.Equal((1, 2, expected), (slots.Running, slots.Queued, slots.MemoryWait));
        Assert.Equal("2 run(s) queued, waiting for memory (1 GB of 1 GB in use).", slots.QueuedText);
        Assert.Equal(expected, (await engine.RunSlotsForScreenAsync(Ct)).MemoryWait);
        // The run queue (scheduler.getState).
        var snapshot = await engine.SchedulerSnapshotAsync(Ct);
        Assert.Equal(expected, snapshot.MemoryWait);
        Assert.All(snapshot.Queue, q => Assert.Equal(expected, q.MemoryWait));
        Assert.Equal("Queued · position 1 of 2 · waiting for memory (1 GB of 1 GB in use)", snapshot.Queue[0].Label);
        // On the wire: the terminal banner, the deliverable's bus.deliverables item, its deliverables.list row and its queued member.
        var wire = """{"inUseMb":1024,"budgetMb":1024,"text":"waiting for memory (1 GB of 1 GB in use)"}""";
        var (banner, item, row, worker) = await bus.WireOf("a2", a2Tell.Seq);
        Assert.Equal(("queued", wire), (banner["state"]!.GetValue<string>(), banner["memoryWait"]!.ToJsonString()));
        Assert.Equal(("slot", wire), (item["waitingFor"]!.GetValue<string>(), item["memoryWait"]!.ToJsonString()));
        Assert.Equal(("slot", wire), (row["waitingFor"]!.GetValue<string>(), row["memoryWait"]!.ToJsonString()));
        Assert.Equal(("queued", wire), (worker["state"]!.GetValue<string>(), worker["memoryWait"]!.ToJsonString()));
        var running = await bus.WireOf("a1", a1Tell.Seq);
        Assert.Equal(("running", null), (running.Banner["state"]!.GetValue<string>(), running.Banner["memoryWait"]));
        Assert.Equal(("running", null), (running.Worker["state"]!.GetValue<string>(), running.Worker["memoryWait"]));
        Assert.Null(running.Row["memoryWait"]);
        Assert.Null(running.Item["memoryWait"]);

        // Over budget, a1 keeps running: the budget only gates starts.
        bus.Budget.Mb = 512;
        await Task.Delay(300, Ct);
        Assert.Equal(1, Volatile.Read(ref bus.Going));
        lock (bus.Cancelled) Assert.Empty(bus.Cancelled);

        // a1 ends: its memory is gone and no run goes, so the next queued run starts. Only one: a2's start counts at the
        // estimate until it is measured, which fills the 512 MB budget, and a2's measured 1.0 GB then holds a3 too.
        bus.GateOf("Alpha/a1").SetResult();
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 2, "a2 admitted");
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 1, "a2 running");
        await Task.Delay(300, Ct);
        Assert.Equal(["Alpha/a1", "Alpha/a2"], bus.AdmittedMembers());
        Assert.Equal(new MemoryWait(1024, 512), (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a3").MemoryWait);

        // a3 and a4 (and the Manager a1's end woke, gated like any run) wait for memory; the budget is raised and the
        // next admissions start them, no run ending.
        await engine.PersonTellAsync("Alpha", "a4", "job", ct: Ct);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a4").MemoryWait is not null, "a4 waits for memory");
        bus.Budget.Mb = 4096;
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 4, "a4 admitted");
        await Wait.UntilAsync(async () => (await engine.RunSlotsAsync(Ct)).MemoryWait is null, "no memory wait left");
        lock (bus.Cancelled) Assert.Empty(bus.Cancelled);
    }

    [Fact]
    public async Task WithNoSlotFree_AQueuedRunWaitsForASlot_NotForMemory()
    {
        await using var bus = new MemoryBus(limit: 1, budgetMb: 1024, mbPerRun: 4096);
        var engine = await bus.StartAsync("a1", "a2");
        await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 1, "a1 running");
        var a2Tell = await engine.PersonTellAsync("Alpha", "a2", "job", ct: Ct);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").State == "queued", "a2 queued");
        await Task.Delay(300, Ct);
        Assert.Null((await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").MemoryWait);
        // On the wire: queued for a slot, so no memoryWait on the banner, the item, the row or its member (the key is there, null).
        var (banner, item, row, worker) = await bus.WireOf("a2", a2Tell.Seq);
        Assert.Equal(("queued", true, null), (banner["state"]!.GetValue<string>(), banner.ContainsKey("memoryWait"), banner["memoryWait"]));
        Assert.Equal(("slot", true, null), (item["waitingFor"]!.GetValue<string>(), item.ContainsKey("memoryWait"), item["memoryWait"]));
        Assert.Equal(("slot", true, null), (row["waitingFor"]!.GetValue<string>(), row.ContainsKey("memoryWait"), row["memoryWait"]));
        Assert.Equal(("queued", true, null), (worker["state"]!.GetValue<string>(), worker.ContainsKey("memoryWait"), worker["memoryWait"]));
        var slots = await engine.RunSlotsAsync(Ct);
        Assert.Null(slots.MemoryWait);
        Assert.Equal("1 run(s) queued for a slot.", slots.QueuedText);
        Assert.Equal("Queued · position 1 of 1", (await engine.SchedulerSnapshotAsync(Ct)).Queue[0].Label);
    }

    [Fact]
    public async Task WithNoBusRunGoing_OneRunStarts_EvenOverTheBudget_AndAnInteractiveSessionWaitsForMemoryToo()
    {
        // Two script runs outside the bus already hold 8 GB of a 1 GB budget.
        await using var bus = new MemoryBus(limit: 4, budgetMb: 1024, mbPerRun: 4096, otherRuns: 2);
        var engine = await bus.StartAsync("a1", "a2", "s1");
        await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await engine.PersonTellAsync("Alpha", "a2", "job", ct: Ct);
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 1, "one admitted");
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").MemoryWait is not null, "a2 waits for memory");
        await Task.Delay(300, Ct);
        Assert.Equal(["Alpha/a1"], bus.AdmittedMembers());
        Assert.Equal(new MemoryWait(12288, 1024), (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").MemoryWait);

        // An interactive session queues behind a2 and waits for memory as well (guardrail.get and the terminal read this).
        var ticket = await engine.RequestSessionAsync("Alpha", "s1", _ => Task.CompletedTask, Ct);
        await Wait.UntilAsync(async () => await ticket.MemoryWaitAsync() is not null, "the session waits for memory");
        Assert.Equal(2, await ticket.PositionAsync());
        var snapshot = await engine.SchedulerSnapshotAsync(Ct);
        Assert.Equal("waiting for memory (12 GB of 1 GB in use) (position 2)", snapshot.Queue[1].Label);
        await ticket.WithdrawAsync();
        Assert.Null(await ticket.MemoryWaitAsync());
    }

    // ------------------------------------------------------------------ what is counted

    private static LiveRun Live(string runKey, FakeProcess process, RunKind kind, string member) =>
        new(runKey, 1, "alpha", member, kind, process,
            new RunSupervisor(process, 60, 0, new RunActivity(TimeProvider.System), null), new RunOutputBuffer());

    [Fact]
    public void TheMeasuredMemory_CountsHeadlessInteractiveAndScriptRuns_NotHostRunsOrEndedRuns()
    {
        var registry = new RunRegistry();
        var os = new FakeRunOs();
        using var keeper = new RunProcessKeeper(registry, Path.Combine(_dir, RunProcessKeeper.FileName), os, TimeProvider.System);
        Assert.Equal(RunMemoryUse.None, keeper.MeasuredMemory());

        // A host run's program (and the person's own) is never a sandboxed run: not in the registry, never counted.
        os.Spawn(7777, 1, FakeRunOs.T0, "dotnet", memoryMb: 30_000);

        LiveRun Start(RunKind kind, string member, long mb)
        {
            var process = new FakeProcess(kind);
            os.Spawn(process.Id, 1, FakeRunOs.T0, "wxc-exec", memoryMb: 1);
            os.Spawn(process.Id + 100000, process.Id, FakeRunOs.T0.AddSeconds(1), "node", memoryMb: mb - 1);
            var run = Live("r-" + member, process, kind, member);
            registry.Add(run); // measured as it starts
            return run;
        }
        Start(RunKind.Headless, "dev1", 1000);
        var session = Start(RunKind.Interactive, "dev2", 2000);
        Start(RunKind.Headless, "nightly-script", 500);
        Assert.Equal(new RunMemoryUse(3, 3500), keeper.MeasuredMemory());

        // The next refresh measures what grew.
        os.Spawn(session.SandboxPid + 200000, session.SandboxPid, FakeRunOs.T0.AddSeconds(2), "node", memoryMb: 1500);
        var measured = 0;
        keeper.Measured += () => measured++;
        keeper.Tick();
        Assert.Equal(1, measured);
        Assert.Equal(new RunMemoryUse(3, 5000), keeper.MeasuredMemory());

        // A run that ended is not counted, at once.
        registry.Remove(session);
        Assert.Equal(new RunMemoryUse(2, 1500), keeper.MeasuredMemory());
    }
}
