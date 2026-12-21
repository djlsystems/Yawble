using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Host runs as activity: a team with a host run running or queued is busy (app.overview, the member cards, the status
/// texts, restart_check); tasks.stop stops a running run (recorded 'stopped', the asker told once) or takes a queued one out;
/// tasks.run is the live view with the failures a log shows; a deliverable's wait on a host run is its own time; and a run
/// cut off by the app stopping reads interrupted and its asker is told once. Fakes only: a temp database, a temp git
/// repository and the test program's own stand-in task (no system program runs).
/// </summary>
[Trait("Speed", "Slow")]
public class HostRunActivityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A bus with team Beta (its Manager), host tasks on the same database, and the window's RPCs. No program starts: runs are rows.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public Clock Clock { get; } = new(DateTimeOffset.UtcNow);
        public BusEngine Engine { get; private set; } = null!;
        public HostTaskService Tasks { get; private set; } = null!;
        public UiRpc Ui { get; private set; } = null!;
        public long TeamId { get; private set; }

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(rig.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
            rig.TeamId = await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            rig.Tasks = new HostTaskService(rig.Db.ConnectionString, new HostGit(Path.Combine(rig.Db.Dir, "empty.gitconfig")),
                (_, _) => null, _ => rig.Db.Dir, _ => Task.CompletedTask, clock: rig.Clock);
            rig.Engine.Integrations = new IntegrationService(rig.Db.ConnectionString, rig.Engine) { HostTasks = new HostTaskRpc(rig.Tasks, _ => ["main"]) };
            var terminals = new TerminalHub(new AppEvents());
            rig.Ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(rig.Db.Dir, rig.Db.Dir, rig.Db.Dir), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            return rig;
        }

        public HostTask TaskNamed(string name) => Tasks.Store.Task(TeamId, name) ?? Tasks.Store.Save(TeamId, HostTaskDef.Make(name, "stand-in"), "person");

        /// <summary>A running run as the service records one.</summary>
        public long Start(string task, string? requestedBy = "Beta/Manager", string? values = null, long deliverable = 0) =>
            Tasks.Store.InsertRun(TaskNamed(task), Db.Dir, null, requestedBy, "abc123", "dh", "fh", "stand-in", null, null, deliverable, 0, values);

        /// <summary>A queued run waiting for <paramref name="waitsFor"/>.</summary>
        public long Queue(string task, long waitsFor, string? requestedBy = "Beta/Manager", long deliverable = 0) =>
            Tasks.Store.InsertQueued(TaskNamed(task), Db.Dir, null, requestedBy, "abc123", "dh", "fh", "stand-in", null, waitsFor, deliverable, 0);

        public async Task<JsonObject> OverviewAsync() => (await Ui.DispatchAsync("app.overview", null, Ct))!.AsObject();

        public ConciergeReadTools Reads() => new(Engine, (m, _, _) => throw new RpcException("unknown_method", m), Db.ConnectionString);

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    // ------------------------------------------------------------------ 1. activity: the overview, the cards, the status texts

    [Fact]
    public async Task AQueuedOnlyTeam_IsBusy_InTheOverviewCountsAndList_WithStateValuesAskerAndWait()
    {
        await using var rig = await Rig.CreateAsync();
        var teams = (await rig.OverviewAsync())["teams"]!.AsArray();
        Assert.Equal(0, teams[0]!["hostRunning"]!.GetValue<int>());
        Assert.Equal(0, teams[0]!["hostQueued"]!.GetValue<int>());

        // Only a queued run: no agent runs, nothing is running, and the team still shows busy.
        var queued = rig.Queue("test-ref", waitsFor: 999, deliverable: 42);
        var overview = await rig.OverviewAsync();
        var team = overview["teams"]![0]!;
        Assert.Equal(0, team["running"]!.GetValue<int>());
        Assert.Equal(0, team["hostRunning"]!.GetValue<int>());
        Assert.Equal(1, team["hostQueued"]!.GetValue<int>());
        var entry = Assert.Single(overview["hostTasks"]!.AsArray())!;
        Assert.Equal("queued", entry["state"]!.GetValue<string>());
        Assert.Equal(queued, WireId.Number(entry["runId"]));
        Assert.Equal(999, entry["waitsFor"]!.GetValue<long>());
        Assert.Equal(42, WireId.Number(entry["deliverable"]));
        Assert.Equal("Beta/Manager", entry["requestedBy"]!.GetValue<string>());
        Assert.Equal("Manager", entry["member"]!.GetValue<string>());

        // A running one with values comes first; the person's own run has no asker and no deliverable.
        var running = rig.Start("build", requestedBy: null, values: """{"commit":"0123456789abcdef0123456789abcdef01234567"}""");
        overview = await rig.OverviewAsync();
        var list = overview["hostTasks"]!.AsArray();
        Assert.Equal([running, queued], list.Select(n => WireId.Number(n!["runId"])).ToArray());
        Assert.Equal("running", list[0]!["state"]!.GetValue<string>());
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", list[0]!["values"]!["commit"]!.GetValue<string>());
        Assert.Null(list[0]!["requestedBy"]);
        Assert.Null(list[0]!["member"]);
        Assert.Null(list[0]!["deliverable"]);
        Assert.Null(list[0]!["waitsFor"]);
        Assert.Equal(1, overview["teams"]![0]!["hostRunning"]!.GetValue<int>());
        Assert.Equal(1, overview["teams"]![0]!["hostQueued"]!.GetValue<int>());
    }

    [Fact]
    public async Task TheMemberWhoseRunGoes_WaitsOnIt_InItsCard_TheStatusTool_AndTheMonitor_NotIdle()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Clock.Now = DateTimeOffset.UtcNow.AddMinutes(-6).AddSeconds(-10); // started 6 minutes ago
        var run = rig.Start("test-ref");

        var card = Assert.Single(await rig.Engine.AgentCardsAsync(rig.TeamId, Ct));
        Assert.Equal("idle", card.State); // the card's state is unchanged; the wait is beside it
        Assert.NotNull(card.WaitingOnHostRun);
        Assert.Equal(run, card.WaitingOnHostRun!.RunId);
        Assert.Equal("test-ref", card.WaitingOnHostRun.Task);
        Assert.Equal("running", card.WaitingOnHostRun.State);
        Assert.EndsWith("Z", card.WaitingOnHostRun.StartedAt);

        var status = Assert.Single(await rig.Engine.TeamStatusAsync("Beta", Ct));
        Assert.Equal(MemberStatus.WaitingOnHostRunState, status.State);
        Assert.Equal($"waiting on host run {run} (test-ref, 6m)", status.WaitingOnHostRun);

        // On the wire: the Monitor's cards carry it.
        var snapshot = (await rig.Ui.DispatchAsync("monitor.snapshot", null, Ct))!.AsArray();
        var member = snapshot[0]!["members"]![0]!;
        Assert.Equal(run, WireId.Number(member["waitingOnHostRun"]!["runId"]));
        Assert.Equal("test-ref", member["waitingOnHostRun"]!["task"]!.GetValue<string>());

        // Another member's run, or the person's own, is no wait of the Manager's; an ended run is none.
        rig.Tasks.Store.FinishRun(run, "done", 0, false, null, 0, false, null, null, null, null);
        rig.Start("other", requestedBy: "Beta/SomeoneElse");
        rig.Start("mine", requestedBy: null);
        Assert.Null(Assert.Single(await rig.Engine.AgentCardsAsync(rig.TeamId, Ct)).WaitingOnHostRun);
        status = Assert.Single(await rig.Engine.TeamStatusAsync("Beta", Ct));
        Assert.Equal("idle", status.State);
        Assert.Null(status.WaitingOnHostRun);
    }

    [Fact]
    public async Task SystemStatus_ListsEachTeamsHostRuns_AndSaysTheTeamIsBusyWithOnlyAHostRun()
    {
        await using var rig = await Rig.CreateAsync();
        var plain = await rig.Reads().CallAsync("system_status", new JsonObject(), Ct);
        Assert.Contains("running: none", plain);
        Assert.DoesNotContain("host run", plain);

        rig.Clock.Now = DateTimeOffset.UtcNow.AddMinutes(-6).AddSeconds(-5);
        var running = rig.Start("test-ref", values: """{"commit":"0123456789abcdef0123456789abcdef01234567"}""");
        var queued = rig.Queue("build", waitsFor: running);
        var text = await rig.Reads().CallAsync("system_status", new JsonObject(), Ct);
        Assert.Contains("Host runs on this computer: 1 host run going, 1 queued", text);
        Assert.Contains("running: no agent (busy: host run)", text);
        var key = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Key; // the wire's form: KEY-T<number>
        Assert.Contains($"run {key}-T{running} test-ref (commit=0123456) running 6m", text);
        Assert.Contains($"run {key}-T{queued} build queued (waits for run {key}-T{running})", text);
        Assert.Contains($"Manager: waiting on host run {running} (test-ref, 6m)", text);
    }

    [Fact]
    public async Task TheHostRunLinesAndCounts_SayRunningAndQueuedInWords()
    {
        using var zone = Yawble.Core.Concierge.ConciergeTime.Use(TimeZoneInfo.Utc);
        var now = new DateTimeOffset(2026, 12, 6, 2, 0, 0, TimeSpan.Zero);
        HostRunNow Run(long id, string state, long? waits = null, string? by = "Beta/Manager") =>
            new(id, 1, "test-ref", state, "2026-12-06T01:54:00.0000000Z", by, 5, waits, null);
        Assert.Equal("1 host run going", ConciergeTools.HostRunsCount([Run(1, "running")]));
        Assert.Equal("2 host runs going, 1 queued", ConciergeTools.HostRunsCount([Run(1, "running"), Run(2, "running"), Run(3, "queued", 1)]));
        Assert.Equal("1 host run queued", ConciergeTools.HostRunsCount([Run(3, "queued", 1)]));
        var lines = BusEngine.HostRunLines([Run(59, "running"), Run(60, "queued", 59), Run(61, "running", by: null)], now);
        Assert.Equal("run 59 test-ref running 6m, started 2026-12-06 01:54 (UTC), asked by Beta/Manager", lines[0]);
        Assert.Equal("run 60 test-ref queued (waits for run 59), since 2026-12-06 01:54 (UTC)", lines[1]);
        Assert.EndsWith("the person's own run", lines[2]);
        Assert.Equal("waiting on host run 59 (test-ref, 1h 05m)", HostTaskRunText.WaitingLine(59, "test-ref", TimeSpan.FromMinutes(65)));
        Assert.Equal("waiting on host run 59 (test-ref, 40s)", HostTaskRunText.WaitingLine(59, "test-ref", TimeSpan.FromSeconds(40)));
        Assert.Equal("waiting on host run 59 (test-ref, 0s)", HostTaskRunText.WaitingLine(59, "test-ref", TimeSpan.FromSeconds(-5)));
    }

    [Fact]
    public async Task ACoveredRequest_SaysJoinedOrCoveredByRun_AndTheRunningLineListsEveryRequester()
    {
        using var zone = Yawble.Core.Concierge.ConciergeTime.Use(TimeZoneInfo.Utc);
        var now = new DateTimeOffset(2026, 12, 6, 2, 0, 0, TimeSpan.Zero);
        HostRunNow Run(long id, string state, string? by, long? coveredBy = null, string? relation = null) =>
            new(id, 1, "test-ref", state, "2026-12-06T01:54:00.0000000Z", by, 5, null, null)
            {
                CoveredByRunId = coveredBy, CoveredRelation = relation, CoveredCommit = coveredBy is null ? null : "1111111111111111111111111111111111111111",
                CoveringCommit = coveredBy is null ? null : "2222222222222222222222222222222222222222",
            };
        var runs = new[] { Run(197, "running", "Beta/Manager"), Run(198, "queued", "Beta/Betty", 197, CoverRelations.Same), Run(199, "queued", "Beta/Ada", 197, CoverRelations.Ancestor) };

        var bare = BusEngine.HostRunLines(runs, now);
        Assert.Equal("run 197 test-ref running 6m, started 2026-12-06 01:54 (UTC), asked by Beta/Manager, Beta/Betty, Beta/Ada", bare[0]);
        Assert.Equal("run 198 test-ref joined run 197 (same task and values), since 2026-12-06 01:54 (UTC)", bare[1]);
        Assert.Equal("run 199 test-ref covered by run 197 (11111111 is an ancestor of 22222222), since 2026-12-06 01:54 (UTC)", bare[2]);
        Assert.DoesNotContain("waits for", string.Join("\n", bare));

        // With the team's key the ids read as the wire and the Programs list name them.
        var keyed = BusEngine.HostRunLines(runs, now, new Dictionary<long, string> { [1] = "BET" });
        Assert.StartsWith("run BET-T197 test-ref running", keyed[0]);
        Assert.Equal("run BET-T198 test-ref joined run BET-T197 (same task and values), since 2026-12-06 01:54 (UTC)", keyed[1]);
        Assert.Contains("covered by run BET-T197 (", keyed[2]);
    }

    [Fact]
    public async Task SystemStatus_SaysJoinedRun_ForACoveredRequest()
    {
        await using var rig = await Rig.CreateAsync();
        var running = rig.Start("test-ref", requestedBy: "Beta/Manager");
        var joined = rig.Queue("test-ref", waitsFor: running, requestedBy: "Beta/Betty");
        Assert.True(rig.Tasks.Store.SetCovered(joined, running, CoverRelations.Same, null, null));
        var text = await rig.Reads().CallAsync("system_status", new JsonObject(), Ct);
        var key = (await rig.Engine.TeamKeysForScreenAsync(Ct)).Single().Key;
        Assert.Contains($"run {key}-T{joined} test-ref joined run {key}-T{running} (same task and values)", text);
        Assert.DoesNotContain("waits for run", text);
        Assert.Contains("asked by Beta/Manager, Beta/Betty", text);
    }

    // ------------------------------------------------------------------ 7. is it safe to restart?

    [Fact]
    public async Task RestartCheck_IsSafeOnlyWithNoHostRunAndNoAgentRun_AndNamesWhatWouldStop()
    {
        await using var rig = await Rig.CreateAsync();
        var quiet = JsonNode.Parse(await rig.Reads().CallAsync(ConciergeReadTools.RestartCheck, new JsonObject(), Ct))!;
        Assert.True(quiet["safe"]!.GetValue<bool>());
        Assert.Empty(quiet["hostRuns"]!.AsArray());
        Assert.Empty(quiet["agentRuns"]!.AsArray());
        Assert.StartsWith("Safe", quiet["says"]!.GetValue<string>());

        var queued = rig.Queue("test-ref", waitsFor: 7); // even a queued run alone is not safe: a restart drops it
        var busy = JsonNode.Parse(await rig.Reads().CallAsync(ConciergeReadTools.RestartCheck, new JsonObject(), Ct))!;
        Assert.False(busy["safe"]!.GetValue<bool>());
        var host = Assert.Single(busy["hostRuns"]!.AsArray())!;
        Assert.Equal(queued, WireId.Number(host["runId"]));
        Assert.Equal("Beta", host["team"]!.GetValue<string>());
        Assert.Equal("test-ref", host["task"]!.GetValue<string>());
        Assert.Equal("queued", host["state"]!.GetValue<string>());
        Assert.Equal("Not safe: restarting now stops 1 host run queued and 0 agent runs.", busy["says"]!.GetValue<string>());

        // The companion may ask it too, at the read level.
        Assert.Equal(Yawble.Core.Companion.CompanionLevel.Read, Yawble.Core.Companion.CompanionTools.LevelOf(ConciergeReadTools.RestartCheck, new JsonObject()));
        Assert.Contains(ConciergeReadTools.Definitions(), d => d["name"]!.GetValue<string>() == ConciergeReadTools.RestartCheck);
    }

    // ------------------------------------------------------------------ 3/4. stop, and the live view (a real run of the stand-in)

    [Fact]
    public async Task TasksStop_StopsARunningRun_RecordsItStopped_TellsTheAskerOnce_AndTheLiveViewShowsItsFailures()
    {
        using var f = new TaskFixture();
        var flag = Path.Combine(f.Db.Dir, "never.flag");
        f.Write(f.ScriptPath, string.Join('\n',
            "print hello",
            "print   Failed Yawble.Core.Tests.SiteBillingPageTests.Totals [12 ms]",
            "print  FAIL  tests/unit/billing.test.ts > billing > totals",
            "print src/Billing.cs(12,5): error CS1002: ; expected",
            "print   Failed Yawble.Core.Tests.SiteBillingPageTests.Totals [12 ms]",
            "print all fine here: 0 failed",
            $"wait-for {flag} 60"));
        f.Commit("a long run that shows failures");
        await f.SaveAsync(f.Def("test-ref"));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);

        // An agent's run the person allows once: it has an asker to tell.
        var asked = await f.Request("test-ref");
        Assert.Equal(RequestKind.Asked, asked.Kind);
        TaskRequestResult started;
        using (Actor.Use(Actor.Window)) started = await f.Svc.ApproveAsync(asked.AskId!.Value, always: false, Ct);
        Assert.Equal(RequestKind.Started, started.Kind);
        var runId = started.RunId!.Value;

        // The live view: running, its log's end, and the failures so far, each once, in order.
        JsonObject view = null!;
        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until)
        {
            using (Actor.Use(Actor.Window)) view = (await rpc.DispatchAsync("tasks.run", new JsonObject { ["runId"] = runId }, Ct))!.AsObject();
            if (view["failures"]!.AsArray().Count >= 3 && view["lines"]!.AsArray().Any(l => l!.GetValue<string>().Contains("all fine"))) break;
            await Task.Delay(50, Ct);
        }
        Assert.Equal("running", view["state"]!.GetValue<string>());
        Assert.Equal("running", view["text"]!.GetValue<string>());
        Assert.Equal("test-ref", view["task"]!.GetValue<string>());
        Assert.Equal("Alpha", view["team"]!.GetValue<string>());
        Assert.Equal("Alpha/Ada", view["requestedBy"]!.GetValue<string>());
        Assert.True(view["elapsedMs"]!.GetValue<long>() >= 0);
        Assert.Null(view["endedAt"]);
        Assert.Contains("hello", view["lines"]!.AsArray().Select(l => l!.GetValue<string>()));
        Assert.Equal(
        [
            "Failed Yawble.Core.Tests.SiteBillingPageTests.Totals [12 ms]",
            "FAIL  tests/unit/billing.test.ts > billing > totals",
            "src/Billing.cs(12,5): error CS1002: ; expected",
        ], view["failures"]!.AsArray().Select(l => l!.GetValue<string>()).ToArray());

        // Stop: the agent and the Concierge may not; the person may.
        using (Actor.Use(new Actor(Actor.Agent, null)))
            Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.stop", new JsonObject { ["runId"] = runId }, Ct))).Code);
        JsonObject stop;
        using (Actor.Use(Actor.Window)) stop = (await rpc.DispatchAsync("tasks.stop", new JsonObject { ["runId"] = runId }, Ct))!.AsObject();
        Assert.True(stop["stopped"]!.GetValue<bool>());
        Assert.StartsWith($"stopped: run {runId} (test-ref)", stop["text"]!.GetValue<string>());
        await f.Svc.WaitForRunAsync(runId);
        var row = f.Svc.Store.Run(runId)!;
        Assert.Equal("stopped", row.State);
        Assert.Equal("person", row.KilledBy);
        Assert.NotNull(row.EndedAt);

        // The asker is woken once, with the stop.
        var wakes = f.Wakes.Where(w => w.Run?.Id == runId).ToList();
        var wake = Assert.Single(wakes);
        Assert.Equal("Alpha/Ada", wake.Member);
        Assert.Contains("stopped by the person", wake.Text);

        // Stopping it again stops nothing and says what it is; an unknown run is a bad parameter.
        using (Actor.Use(Actor.Window))
        {
            var again = (await rpc.DispatchAsync("tasks.stop", new JsonObject { ["runId"] = runId }, Ct))!.AsObject();
            Assert.False(again["stopped"]!.GetValue<bool>());
            Assert.Equal($"run {runId} (test-ref) is not running or queued (it is stopped by the person); nothing was stopped.", again["text"]!.GetValue<string>());
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.stop", new JsonObject { ["runId"] = 999_999 }, Ct))).Code);
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.run", new JsonObject { ["runId"] = 999_999 }, Ct))).Code);
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.stop", new JsonObject(), Ct))).Code);
            view = (await rpc.DispatchAsync("tasks.run", new JsonObject { ["runId"] = runId }, Ct))!.AsObject();
        }
        Assert.Single(f.Wakes, w => w.Run?.Id == runId); // still once
        Assert.Equal("stopped", view["state"]!.GetValue<string>());
        Assert.Equal("stopped by the person", view["text"]!.GetValue<string>());
        Assert.Equal("person", view["killedBy"]!.GetValue<string>());
        Assert.NotNull(view["endedAt"]);
        Assert.Equal(3, view["failures"]!.AsArray().Count); // read from the kept log after the end
    }

    [Fact]
    public async Task TasksStop_OnAQueuedRun_TakesItOutOfTheQueue_AsCancelDoes()
    {
        using var f = new TaskFixture();
        var flag = Path.Combine(f.Db.Dir, "go.flag");
        f.Write(f.ScriptPath, $"wait-for {flag} 60");
        f.Commit("waits");
        await f.SaveAsync(f.Def("long"));
        var first = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        var second = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        Assert.Equal(RequestKind.Queued, second.Kind);

        var (stopped, text) = await f.Svc.StopAsync(second.RunId!.Value);
        Assert.True(stopped);
        Assert.Equal($"cancelled: run {second.RunId} (long) was taken out of the queue and will not run.", text);
        var row = f.Svc.Store.Run(second.RunId.Value)!;
        Assert.Equal("not-run", row.State);
        Assert.Equal(HostTaskService.CancelledByPerson, row.NotRunReason);

        File.WriteAllText(flag, "x");
        await f.Svc.WaitForRunAsync(first.RunId!.Value);
        Assert.Equal("done", f.Svc.Store.Run(first.RunId.Value)!.State); // a run that ended by itself stays done
    }

    [Fact]
    public void TheFailuresOfALog_AreTheLinesAChecksRecognises_InOrder_EachOnce_AndCapped()
    {
        var log = string.Join("\r\n",
            "Build started",
            "\u001b[31m  Failed Ns.Class.MethodA [3 ms]\u001b[0m",
            "Passed Ns.Class.MethodB",
            "  ● billing › totals add up",
            "  ● plain bullet without a test",
            " ✕ jest test name",
            " ✗ another runner",
            "Failed!  - Failed:     2, Passed:   10",
            "MSBUILD : error MSB1009: Project file does not exist.",
            "errors: none",
            "  Failed Ns.Class.MethodA [3 ms]",
            "Test Files  1 failed | 3 passed");
        Assert.Equal(
        [
            "Failed Ns.Class.MethodA [3 ms]",
            "● billing › totals add up",
            "✕ jest test name",
            "✗ another runner",
            "MSBUILD : error MSB1009: Project file does not exist.",
        ], HostTaskRunText.Failures(log));
        Assert.Empty(HostTaskRunText.Failures(""));
        var many = string.Join('\n', Enumerable.Range(1, 500).Select(i => $"  Failed T{i}"));
        Assert.Equal(HostTaskRunText.MaxFailures, HostTaskRunText.Failures(many).Count);
    }

    // ------------------------------------------------------------------ 5. the deliverable's wait on a host run

    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 1, 0, 0, TimeSpan.Zero);

    private static CardTimeline BlockedCard(IReadOnlyList<RunSpan>? runs = null) => TimelineCalculator.Card(new CardTimelineInput(
        1, "Ada", "a card", T0, T0, null, null, false, [new TimelineState(T0, TimeCategories.Blocked, false, "Ada")], [], [], runs ?? [], []), T0.AddMinutes(60));

    [Fact]
    public void TheSpanAHostRunGoes_IsWaitingOnAHostRun_NotBlocked_AndItsLineNamesTheRun()
    {
        var input = new DeliverableTimelineInput(7, T0, [], [BlockedCard()], [], [new HostRunSpan(59, "test-ref", T0.AddMinutes(10), T0.AddMinutes(40))]);
        var time = TimelineCalculator.Deliverable(input, T0.AddMinutes(60)).Time;
        Assert.Equal(60 * 60_000, time.OverallMs);
        Assert.Equal([(TimeCategories.WaitingOnHostRun, 30 * 60_000L), (TimeCategories.Blocked, 30 * 60_000L)], time.Breakdown.Select(b => (b.Category, b.Ms)).ToArray());
        Assert.Equal(new HostRunWaited(59, "test-ref", 30 * 60_000), time.HostRunWait);
        Assert.Equal("waiting on host run 59 (test-ref)", time.HostRunWait!.Text);
        var json = time.ToJson();
        Assert.Equal(59, json["hostRunWait"]!["runId"]!.GetValue<long>());
        Assert.Equal("waiting on host run 59 (test-ref)", json["hostRunWait"]!["text"]!.GetValue<string>());
        Assert.Contains("waiting on host run 59 (test-ref) (30m 00s)", BoardTimeline.Describe(time));
    }

    [Fact]
    public void AnAgentWorking_OutranksTheHostRunWait_AStillGoingRunCountsToNow_AndTheLongestRunIsNamed()
    {
        var card = BlockedCard([new RunSpan("Ada", T0.AddMinutes(20), T0.AddMinutes(20), T0.AddMinutes(30))]);
        var input = new DeliverableTimelineInput(7, T0, [], [card], [],
        [
            new HostRunSpan(58, "build", T0.AddMinutes(5), T0.AddMinutes(15)), // 10 m, 0 under the agent
            new HostRunSpan(59, "test-ref", T0.AddMinutes(15), null),          // still going: to now (60), 10 m under the agent
        ]);
        var time = TimelineCalculator.Deliverable(input, T0.AddMinutes(60)).Time;
        Assert.Equal([(TimeCategories.AgentWorking, 10 * 60_000L), (TimeCategories.WaitingOnHostRun, 45 * 60_000L), (TimeCategories.Blocked, 5 * 60_000L)],
            time.Breakdown.Select(b => (b.Category, b.Ms)).ToArray());
        Assert.Equal(new HostRunWaited(59, "test-ref", 35 * 60_000), time.HostRunWait);

        // No host runs: no bucket and no line.
        var none = TimelineCalculator.Deliverable(new DeliverableTimelineInput(7, T0, [], [BlockedCard()], []), T0.AddMinutes(60)).Time;
        Assert.Null(none.HostRunWait);
        Assert.False(none.ToJson().ContainsKey("hostRunWait"));
        Assert.DoesNotContain(none.Breakdown, b => b.Category == TimeCategories.WaitingOnHostRun);
    }

    [Fact]
    public void TheBoardReadsTheHostRunsAskedInADeliverable_NotThePersonsOwnNorOnesThatNeverStarted()
    {
        using var db = new TempDb();
        long team;
        using (var s = db.OpenStore()) team = s.CreateTeam("Alpha");
        var store = new HostTaskStore(db.ConnectionString, TimeProvider.System);
        var task = store.Save(team, HostTaskDef.Make("test-ref", "stand-in"), "person");
        var asked = store.InsertRun(task, db.Dir, null, "Alpha/Manager", "c", "d", "f", "p", null, null, deliverable: 7, causation: 1);
        store.FinishRun(asked, "done", 0, false, null, 0, false, null, null, null, null);
        var going = store.InsertRun(task, db.Dir, null, "Alpha/Manager", "c", "d", "f", "p", null, null, deliverable: 7, causation: 1);
        store.InsertRun(task, db.Dir, null, null, "c", "d", "f", "p", null, null, deliverable: 7, causation: 0); // the person's own
        var refused = store.InsertRun(task, db.Dir, null, "Alpha/Manager", "c", "d", "f", "p", null, null, deliverable: 7, causation: 1);
        store.FinishRun(refused, "refused", null, false, null, 0, false, null, null, null, null);
        store.InsertRun(task, db.Dir, null, "Alpha/Manager", "c", "d", "f", "p", null, null, deliverable: 8, causation: 1); // another deliverable

        var board = new BoardStore(db.ConnectionString);
        var runs = board.HostRunsOf(7);
        Assert.Equal([asked, going], runs.Select(r => r.RunId).ToArray());
        Assert.NotNull(runs[0].End);
        Assert.Null(runs[1].End);
        Assert.Equal("test-ref", runs[1].Task);
        var many = board.HostRunsOfDeliverables([7, 8, 9]);
        Assert.Equal(2, many[7].Count);
        Assert.Single(many[8]);
        Assert.False(many.ContainsKey(9));
    }

    // ------------------------------------------------------------------ 6. after a crash

    [Fact]
    public async Task ARunCutOffByTheAppStopping_ReadsInterrupted_AndItsAskerIsToldOnce_ThePersonsOwnWakesNobody()
    {
        using var db = new TempDb();
        long team;
        using (var s = db.OpenStore()) team = s.CreateTeam("Alpha");
        var wakes = new List<TaskWake>();
        HostTaskService Service() => new(db.ConnectionString, new HostGit(Path.Combine(db.Dir, "empty.gitconfig")), (_, _) => null, _ => db.Dir,
            w => { lock (wakes) wakes.Add(w); return Task.CompletedTask; });
        var before = Service();
        var task = before.Store.Save(team, HostTaskDef.Make("test-ref", "stand-in"), "person");
        var agents = before.Store.InsertRun(task, db.Dir, null, "Alpha/Manager", "c", "d", "f", "p", null, null, deliverable: 7, causation: 3);
        var persons = before.Store.InsertRun(task, db.Dir, null, null, "c", "d", "f", "p", null, null);

        // The app starts again: both are interrupted; only the agent's asker is told, once.
        var after = Service();
        Assert.Equal(2, after.Recover());
        await after.WakeLeftQueuedAsync();
        await after.WakeLeftQueuedAsync(); // a second call tells nobody again
        var wake = Assert.Single(wakes);
        Assert.Equal("Alpha/Manager", wake.Member);
        Assert.Equal(7, wake.Deliverable);
        Assert.Equal(3, wake.CausationSeq);
        Assert.Equal($"task test-ref: run {agents} was interrupted (the app or computer stopped) while it ran; it did not finish. Ask again if it is still needed.", wake.Text);
        Assert.Equal("interrupted", wake.Run!.State);

        foreach (var id in new[] { agents, persons })
        {
            var row = after.Store.Run(id)!;
            Assert.Equal("interrupted", row.State);
            Assert.Equal("app-exit", row.KilledBy);
            Assert.Equal(HostTaskRunText.Interrupted, row.NotRunReason);
            Assert.Equal("interrupted (the app or computer stopped)", HostTaskRunText.Outcome(row));
            Assert.Equal("interrupted (the app or computer stopped)", after.View(id)["text"]!.GetValue<string>());
        }

        // A third start finds nothing left running: nobody is told again.
        var third = Service();
        Assert.Equal(0, third.Recover());
        await third.WakeLeftQueuedAsync();
        Assert.Single(wakes);
    }

    // ------------------------------------------------------------------ the schema step

    [Fact]
    public void Migration0088_KeepsEveryRunAndItsId_AndAllowsStopped()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, $"yawble-0088-{Guid.NewGuid():N}")).FullName;
        var cs = $"Data Source={Path.Combine(dir, "yawble.db")};Pooling=False";
        try
        {
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                Exec(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
                foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0088") < 0))
                {
                    using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                    var sql = new StreamReader(stream).ReadToEnd();
                    Exec(c, sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
                    Exec(c, "BEGIN;" + sql + ";COMMIT;");
                    Exec(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
                }
                Exec(c, "PRAGMA foreign_keys=ON;");
                Exec(c, "INSERT INTO teams (name, created_at) VALUES ('Alpha', '2026-12-01T00:00:00Z');");
                Exec(c, """
                    INSERT INTO host_task_runs (id, team_id, task_name, repo_path, requested_by, started_at, state, waits_for_run_id, not_run_reason, deliverable, causation_seq, param_values)
                    VALUES (41, 1, 'test-ref', 'C:/r', 'Alpha/Manager', '2026-12-01T00:00:00Z', 'queued', 40, NULL, 7, 3, '{"commit":"abc"}');
                    """);
                Assert.Throws<SqliteException>(() => Exec(c, "UPDATE host_task_runs SET state = 'stopped' WHERE id = 41;"));
            }
            SchemaMigrator.Migrate(cs);
            using (var c = new SqliteConnection(cs))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT id, requested_by, waits_for_run_id, deliverable, causation_seq, param_values FROM host_task_runs;";
                using (var r = cmd.ExecuteReader())
                {
                    Assert.True(r.Read());
                    Assert.Equal(41, r.GetInt64(0));
                    Assert.Equal("Alpha/Manager", r.GetString(1));
                    Assert.Equal(40, r.GetInt64(2));
                    Assert.Equal(7, r.GetInt64(3));
                    Assert.Equal(3, r.GetInt64(4));
                    Assert.Equal("""{"commit":"abc"}""", r.GetString(5));
                }
                Exec(c, "UPDATE host_task_runs SET state = 'stopped', killed_by = 'person' WHERE id = 41;");
                Assert.Throws<SqliteException>(() => Exec(c, "UPDATE host_task_runs SET state = 'bogus' WHERE id = 41;"));
                // Ids go on from where they were.
                Exec(c, "INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, state) VALUES (1, 'x', 'C:/r', '2026-12-01T00:00:00Z', 'running');");
                using var max = c.CreateCommand();
                max.CommandText = "SELECT max(id) FROM host_task_runs;";
                Assert.Equal(42L, (long)max.ExecuteScalar()!);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
