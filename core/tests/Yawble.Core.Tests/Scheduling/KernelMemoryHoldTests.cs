using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scheduling;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Scheduling;

/// <summary>
/// The kernel memory watchdog's hold as a start gate at run admission: a run queued at hold waits and every answer that
/// reports it says why (kernelMemoryHold next to memoryWait), nothing starts at hold even with no run going, a running run
/// is never stopped, and the queue starts at once after Run anyway or when the pool falls below hold. Not applicable never
/// holds. A fake source only: no real counter is read and no program is started.
/// </summary>
public class KernelMemoryHoldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const long Mb = 1024 * 1024;
    private const long Ram = 16_384 * Mb; // 16 GB

    internal sealed class FakeSource : IKernelPoolSource
    {
        private KernelPoolSample? _next;

        public KernelPoolSample? Read() { lock (this) return _next; }

        /// <summary>The paged pool at this percent of 16 GB; null: the source reads nothing (not applicable).</summary>
        public void At(int? percent)
        {
            lock (this) _next = percent is { } p ? new KernelPoolSample((Ram * p + 99) / 100, null, Ram, TimeSpan.FromHours(30)) : null;
        }
    }

    /// <summary>A watchdog over the fake source and the default thresholds (warn 25%, hold 40%), sampled by the test only.</summary>
    internal static (KernelMemoryWatchdog Dog, FakeSource Source) Watchdog(int? percent)
    {
        var source = new FakeSource();
        source.At(percent);
        var dog = new KernelMemoryWatchdog(source, () => GlobalPolicy.Default.App);
        dog.Sample();
        return (dog, source);
    }

    // ------------------------------------------------------------------ the gate

    [Fact]
    public void TheGate_HoldsOnlyAtHold_NotAfterRunAnyway_AndNeverWhenNotApplicable()
    {
        var (dog, source) = Watchdog(45);
        var gate = KernelHoldGate.Of(dog);
        Assert.Equal(KernelMemoryState.Hold, dog.Current.State);
        Assert.Equal(dog.HoldReason, gate());
        Assert.Equal(40, gate()!.HoldPercent);

        dog.Override();
        Assert.Null(gate()); // Run anyway

        source.At(30);
        dog.Sample();
        Assert.Null(gate()); // warn does not hold
        source.At(41);
        dog.Sample();
        Assert.NotNull(gate()); // a new hold: Run anyway ended when the pool fell below hold

        source.At(null);
        dog.Sample();
        Assert.Equal(KernelMemoryState.NotApplicable, dog.Current.State);
        Assert.Null(gate());
        Assert.Null(KernelHoldGate.Of(null)());
        Assert.Null(KernelHoldGate.Open());
    }

    [Fact]
    public void TheTexts_SayTheHold_InPlaceOfTheMemoryWait()
    {
        var hold = new KernelMemoryHold(7372, 45, 40);
        Assert.Equal($"2 run(s) queued, {hold.Text}.", new RunSlots(1, 4, 2) { KernelMemoryHold = hold, MemoryWait = new(1024, 1024) }.QueuedText);
        Assert.Equal("2 run(s) queued for a slot.", new RunSlots(1, 4, 2).QueuedText);
        Assert.Equal("0 run(s) queued for a slot.", new RunSlots(1, 4, 0) { KernelMemoryHold = hold }.QueuedText);
        Assert.Equal($"Queued · position 1 of 2 · {hold.Text}", SchedulerSnapshot.QueuedLabel("run", 1, 2, null, hold));
        Assert.Equal($"{hold.Text} (position 3)", SchedulerSnapshot.QueuedLabel("interactive", 3, 4, new(1024, 1024), hold));
        Assert.StartsWith("held: the kernel paged pool is ", hold.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadmitOnChange_CallsEveryReadmit_OnHold_RunAnyway_AndFallingBelowHold()
    {
        var (dog, source) = Watchdog(10);
        var calls = 0;
        KernelHoldGate.ReadmitOnChange(dog, () => calls++, () => calls += 100);
        source.At(45);
        dog.Sample();
        Assert.Equal(101, calls);
        dog.Override();
        Assert.Equal(202, calls);
        source.At(20);
        dog.Sample();
        Assert.Equal(303, calls);
        dog.Sample(); // no change: nothing
        Assert.Equal(303, calls);
    }

    // ------------------------------------------------------------------ the bus

    [Fact]
    public async Task ARunQueuedAtHold_WaitsWithTheReason_EveryAnswerSaysIt_ARunningRunIsNotStopped_AndRunAnywayStartsIt()
    {
        await using var bus = new HoldBus(limit: 4, startPercent: 10);
        var engine = await bus.StartAsync("a1", "a2", "a3");
        await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 1, "a1 running");

        // The pool reaches hold: a1 keeps running, a2 queued after it waits with the hold's reason, three slots free.
        bus.Source.At(45);
        bus.Dog.Sample();
        var expected = bus.Dog.HoldReason!;
        await engine.PersonTellAsync("Alpha", "a2", "job", ct: Ct);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").KernelMemoryHold is not null, "a2 held");
        await Task.Delay(300, Ct); // further passes admit nothing
        Assert.Equal(["Alpha/a1"], bus.AdmittedMembers());
        Assert.Equal(1, Volatile.Read(ref bus.Going));
        lock (bus.Cancelled) Assert.Empty(bus.Cancelled);

        // The member's status (MCP status, the Concierge's team status).
        var status = await engine.TeamStatusAsync("Alpha", Ct);
        var a2 = status.Single(s => s.Name == "a2");
        Assert.Equal(("queued", expected, (MemoryWait?)null), (a2.State, a2.KernelMemoryHold, a2.MemoryWait));
        Assert.Null(status.Single(s => s.Name == "a1").KernelMemoryHold);
        var statusWire = System.Text.Json.JsonSerializer.SerializeToNode(a2, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.AsObject();
        Assert.Equal(expected.Text, statusWire["kernelMemoryHold"]!["text"]!.GetValue<string>());
        // The member cards, for the engine and for a screen.
        var teamId = (await engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
        var cards = await engine.AgentCardsAsync(teamId, Ct);
        Assert.Equal((WaitStates.Queued, expected), (cards.Single(c => c.Member.Name == "a2").State, cards.Single(c => c.Member.Name == "a2").KernelMemoryHold));
        Assert.Null(cards.Single(c => c.Member.Name == "a1").KernelMemoryHold);
        Assert.Equal(expected, (await engine.AgentCardsForScreenAsync(teamId, Ct)).Single(c => c.Member.Name == "a2").KernelMemoryHold);
        // The run slots (system_status's queued runs, the MCP status line).
        var slots = await engine.RunSlotsAsync(Ct);
        Assert.Equal((1, 1, expected), (slots.Running, slots.Queued, slots.KernelMemoryHold));
        Assert.Equal($"1 run(s) queued, {expected.Text}.", slots.QueuedText);
        Assert.Equal(expected, (await engine.RunSlotsForScreenAsync(Ct)).KernelMemoryHold);
        // The run queue (scheduler.getState).
        var snapshot = await engine.SchedulerSnapshotAsync(Ct);
        Assert.Equal(expected, snapshot.KernelMemoryHold);
        Assert.Equal($"Queued · position 1 of 1 · {expected.Text}", snapshot.Queue[0].Label);
        // The pane's wait line: the terminal banner carries kernelMemoryHold next to memoryWait.
        var banner = await bus.Banner("a2");
        Assert.Equal("queued", banner["state"]!.GetValue<string>());
        Assert.Null(banner["memoryWait"]);
        Assert.Equal(expected.Text, banner["kernelMemoryHold"]!["text"]!.GetValue<string>());
        Assert.Equal((expected.PagedPoolMb, 45, 40), (banner["kernelMemoryHold"]!["pagedPoolMb"]!.GetValue<long>(),
            banner["kernelMemoryHold"]!["percentOfRam"]!.GetValue<int>(), banner["kernelMemoryHold"]!["holdPercent"]!.GetValue<int>()));
        var running = await bus.Banner("a1");
        Assert.Equal(("running", true, null), (running["state"]!.GetValue<string>(), running.ContainsKey("kernelMemoryHold"), running["kernelMemoryHold"]));

        // a1 ends: no run goes, yet nothing starts at hold (the memory budget's one-run rule does not apply).
        bus.GateOf("Alpha/a1").SetResult();
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 0, "a1 ended");
        await Task.Delay(300, Ct);
        Assert.Equal(["Alpha/a1"], bus.AdmittedMembers());
        Assert.Equal(expected, (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").KernelMemoryHold);

        // Run anyway: a2 starts at once, and nothing says held any more.
        bus.Dog.Override();
        await Wait.UntilAsync(() => bus.AdmittedMembers().Contains("Alpha/a2"), "a2 admitted after Run anyway");
        await Wait.UntilAsync(async () => (await engine.RunSlotsAsync(Ct)).KernelMemoryHold is null, "no hold left");
        Assert.Null((await engine.SchedulerSnapshotAsync(Ct)).KernelMemoryHold);
    }

    [Fact]
    public async Task TheDeliverablesRows_CarryTheHold_OnTheQueuedWorkerOnly_AndNotOnceTheGateOpens()
    {
        await using var bus = new HoldBus(limit: 4, startPercent: 10);
        var engine = await bus.StartAsync("a1", "a2");
        var a1Tell = await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 1, "a1 running");

        bus.Source.At(45);
        bus.Dog.Sample();
        var expected = bus.Dog.HoldReason!;
        var a2Tell = await engine.PersonTellAsync("Alpha", "a2", "job", ct: Ct);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").KernelMemoryHold is not null, "a2 held");

        // The queued run's deliverable: its bus.deliverables item, deliverables.list row and queued worker carry the gate's
        // values, in the shape the terminal banner already sends; memoryWait stays null (the hold is what it waits for).
        var (item, row, worker) = await bus.WireOf("a2", a2Tell.Seq);
        var wire = (await bus.Banner("a2"))["kernelMemoryHold"]!.ToJsonString();
        foreach (var (node, key, value) in new[] { (item, "waitingFor", "slot"), (row, "waitingFor", "slot"), (worker, "state", "queued") })
        {
            Assert.Equal(value, node[key]!.GetValue<string>());
            Assert.Equal(wire, node["kernelMemoryHold"]!.ToJsonString());
            var hold = node["kernelMemoryHold"]!;
            Assert.Equal((expected.PagedPoolMb, 45, 40, expected.Text), (hold["pagedPoolMb"]!.GetValue<long>(), hold["percentOfRam"]!.GetValue<int>(),
                hold["holdPercent"]!.GetValue<int>(), hold["text"]!.GetValue<string>()));
            Assert.True(node.ContainsKey("memoryWait"));
            Assert.Null(node["memoryWait"]);
        }
        var page = (await engine.DeliverablesPageAsync(null, null, "open", 50, include: null, retros: false, Ct)).Rows.Single(r => r.Summary.Id == a2Tell.Seq);
        Assert.Equal(expected, page.KernelMemoryHold);
        Assert.Equal(expected, page.Members.Single(m => m.Name == "a2").KernelMemoryHold);

        // The running run's deliverable never carries it: not on its worker, its row or its item (the keys are there, null).
        var running = await bus.WireOf("a1", a1Tell.Seq);
        Assert.Equal(("running", true, null), (running.Worker["state"]!.GetValue<string>(), running.Worker.ContainsKey("kernelMemoryHold"), running.Worker["kernelMemoryHold"]));
        Assert.Equal((true, null), (running.Row.ContainsKey("kernelMemoryHold"), running.Row["kernelMemoryHold"]));
        Assert.Equal((true, null), (running.Item.ContainsKey("kernelMemoryHold"), running.Item["kernelMemoryHold"]));

        // Run anyway: a2 starts and nothing carries the hold any more.
        bus.Dog.Override();
        await Wait.UntilAsync(() => bus.AdmittedMembers().Contains("Alpha/a2"), "a2 admitted after Run anyway");
        await Wait.UntilAsync(async () => (await bus.WireOf("a2", a2Tell.Seq)).Worker["state"]!.GetValue<string>() == "running", "a2 running");
        var after = await bus.WireOf("a2", a2Tell.Seq);
        Assert.Null(after.Item["kernelMemoryHold"]);
        Assert.Null(after.Row["kernelMemoryHold"]);
        Assert.Null(after.Worker["kernelMemoryHold"]);
    }

    [Fact]
    public async Task WithTheGateOpen_ARunQueuedForASlot_CarriesNoHold()
    {
        await using var bus = new HoldBus(limit: 1, startPercent: 30); // warn, not hold
        var engine = await bus.StartAsync("a1", "a2");
        await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref bus.Going) == 1, "a1 running");
        var a2Tell = await engine.PersonTellAsync("Alpha", "a2", "job", ct: Ct);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a2").State == "queued", "a2 queued");
        await Task.Delay(300, Ct);
        Assert.Null(bus.Dog.HoldReason);

        var (item, row, worker) = await bus.WireOf("a2", a2Tell.Seq);
        Assert.Equal(("slot", true, null), (item["waitingFor"]!.GetValue<string>(), item.ContainsKey("kernelMemoryHold"), item["kernelMemoryHold"]));
        Assert.Equal(("slot", true, null), (row["waitingFor"]!.GetValue<string>(), row.ContainsKey("kernelMemoryHold"), row["kernelMemoryHold"]));
        Assert.Equal(("queued", true, null), (worker["state"]!.GetValue<string>(), worker.ContainsKey("kernelMemoryHold"), worker["kernelMemoryHold"]));
        var page = (await engine.DeliverablesPageAsync(null, null, "open", 50, include: null, retros: false, Ct)).Rows.Single(r => r.Summary.Id == a2Tell.Seq);
        Assert.Null(page.KernelMemoryHold);
        Assert.All(page.Members, m => Assert.Null(m.KernelMemoryHold));
    }

    [Fact]
    public void ARowCarriesTheHold_OnlyWhileItWaitsForASlot_FromItsQueuedWorker()
    {
        var hold = new KernelMemoryHold(7372, 45, 40);
        var summary = new DeliverableSummary(1, "t", "Ada", "open", false, [], null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, 1);
        DeliverableRow Row(string? waitingFor, params DeliverableWorker[] members) => new(summary, "Alpha", 1, null, "Waiting", waitingFor, false, null, members);
        var queued = new DeliverableWorker(2, "a2", WaitStates.Queued, KernelMemoryHold: hold);
        Assert.Equal(hold, Row("slot", new DeliverableWorker(1, "a1", "running"), queued).KernelMemoryHold);
        Assert.Null(Row("slot", new DeliverableWorker(1, "a1", "running")).KernelMemoryHold);
        Assert.Null(Row(null, queued).KernelMemoryHold);
        Assert.Null(Row("slot", queued with { KernelMemoryHold = null }).KernelMemoryHold);
    }

    [Fact]
    public async Task ARunQueuedAtHold_StartsWhenThePoolFallsBelowHold()
    {
        await using var bus = new HoldBus(limit: 4, startPercent: 45);
        var engine = await bus.StartAsync("a1");
        await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await Wait.UntilAsync(async () => (await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a1").KernelMemoryHold is not null, "a1 held");
        await Task.Delay(300, Ct);
        Assert.Empty(bus.AdmittedMembers());

        // Warn is not hold: the next sample starts it.
        bus.Source.At(30);
        bus.Dog.Sample();
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 1, "a1 admitted below hold");
        Assert.Null((await engine.TeamStatusAsync("Alpha", Ct)).Single(s => s.Name == "a1").KernelMemoryHold);
    }

    [Fact]
    public async Task AnInteractiveSessionQueuedAtHold_WaitsWithTheReason()
    {
        await using var bus = new HoldBus(limit: 4, startPercent: 45);
        var engine = await bus.StartAsync("s1");
        var ticket = await engine.RequestSessionAsync("Alpha", "s1", _ => Task.CompletedTask, Ct);
        await Wait.UntilAsync(async () => await ticket.KernelMemoryHoldAsync() is not null, "the session held");
        Assert.False(ticket.Admission.IsCompleted);
        Assert.Equal($"{bus.Dog.HoldReason!.Text} (position 1)", (await engine.SchedulerSnapshotAsync(Ct)).Queue[0].Label);
        bus.Dog.Override();
        Assert.True(await ticket.Admission.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        Assert.Null(await ticket.KernelMemoryHoldAsync());
    }

    [Fact]
    public async Task NotApplicable_NeverHolds()
    {
        await using var bus = new HoldBus(limit: 4, startPercent: null);
        Assert.Equal(KernelMemoryState.NotApplicable, bus.Dog.Current.State);
        var engine = await bus.StartAsync("a1", "a2");
        await engine.PersonTellAsync("Alpha", "a1", "job", ct: Ct);
        await engine.PersonTellAsync("Alpha", "a2", "job", ct: Ct);
        await Wait.UntilAsync(() => bus.AdmittedMembers().Count == 2, "both admitted");
        Assert.Null((await engine.RunSlotsAsync(Ct)).KernelMemoryHold);
        Assert.False(bus.Dog.Holds);
    }

    /// <summary>
    /// A bus whose runs go until the test lets them end, gated by a watchdog over a fake source as the core wires it
    /// (KernelHoldGate.Of, and ReadmitOnChange to the engine's KernelHoldChanged).
    /// </summary>
    private sealed class HoldBus : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly KernelMemoryWatchdog Dog;
        public readonly FakeSource Source;
        public readonly Dictionary<string, TaskCompletionSource> Gates = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Cancelled = [];
        public int Going;
        public ScriptedRunner Runner = null!;
        public BusEngine Engine = null!;
        private readonly int _limit;
        private RpcDispatcher? _rpc;

        public HoldBus(int limit, int? startPercent)
        {
            _limit = limit;
            (Dog, Source) = Watchdog(startPercent);
        }

        public TaskCompletionSource GateOf(string who)
        {
            lock (Gates) return Gates.TryGetValue(who, out var g) ? g : Gates[who] = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
            Engine = new BusEngine(Db.OpenStore(), Runner, new BusOptions
            {
                MaxConcurrentAgents = () => _limit,
                KernelHold = KernelHoldGate.Of(Dog),
                // A long poll: a start after a change comes from the change itself, not from the pump's next poll.
                SafetyPoll = TimeSpan.FromSeconds(30),
            });
            KernelHoldGate.ReadmitOnChange(Dog, Engine.KernelHoldChanged);
            await Engine.CreateTeamAsync("Alpha", ct: Ct);
            foreach (var m in members) await Engine.AddMemberAsync("Alpha", m, ct: Ct);
            await Engine.StartAsync(Ct);
            return Engine;
        }

        public List<string> AdmittedMembers() =>
            [.. Runner.AdmittedNames().Where(n => !n.EndsWith("/Manager", StringComparison.Ordinal))];

        /// <summary>The member's terminal banner as the window reads it (terminal.banner over UiRpc).</summary>
        public async Task<JsonObject> Banner(string member)
        {
            var teamId = (await Engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
            var memberId = (await Engine.AgentCardsAsync(teamId, Ct)).Single(c => c.Member.Name == member).Member.Id;
            return (await Call("terminal.banner", new { memberId }))!.AsObject();
        }

        /// <summary>The deliverable's bus.deliverables item and its deliverables.list row with <paramref name="member"/>'s worker on it.</summary>
        public async Task<(JsonObject Item, JsonObject Row, JsonObject Worker)> WireOf(string member, long deliverable)
        {
            var teamId = (await Engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
            var item = (await Call("bus.deliverables", new { teamId }))!.AsArray().Single(w => w!["id"]!.GetValue<long>() == deliverable)!.AsObject();
            var row = (await Call("deliverables.list", new { teamId }))!["deliverables"]!.AsArray().Single(w => w!["id"]!.GetValue<long>() == deliverable)!.AsObject();
            var worker = row["members"]!.AsArray().Single(m => m!["name"]!.GetValue<string>() == member)!.AsObject();
            return (item, row, worker);
        }

        /// <summary>A call over UiRpc, as the window makes it.</summary>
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

        public async ValueTask DisposeAsync()
        {
            lock (Gates) foreach (var g in Gates.Values) g.TrySetResult();
            await Engine.DisposeAsync();
            Db.Dispose();
            Dog.Dispose();
        }
    }
}
