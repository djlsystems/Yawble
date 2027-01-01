using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Scripts;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script's hostTask(name).run(): the real calls over the real host-task service, in a temporary checkout. The task's
/// program is the tests' own stand-in (this test program run with a script of steps): no system program is started.
/// The team is Alpha; the script's member is Releaser; Alpha/Ada stands for an agent of the team.
/// </summary>
[Trait("Speed", "Slow")]
public sealed class ScriptHostTaskTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TaskFixture _f = new();
    private readonly ScriptStore _store;
    private readonly ScriptUse _script;
    private readonly HostTaskScriptRuns _runs;
    private readonly ScriptCalls _calls;
    private readonly FakeWaits _waits = new();

    public ScriptHostTaskTests()
    {
        _store = new ScriptStore(_f.Db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_f.Db);
        _script = ScriptTestKit.Enabled(_store, _f.TeamId, "releaser", "Release cutter", "", ScriptTestKit.Member(_f.Db, _f.TeamId, "Releaser"));
        _runs = new HostTaskScriptRuns(_f.Svc, _store) { PollEvery = TimeSpan.FromMilliseconds(20) };
        _calls = new ScriptCalls(new NoTells(), _store, null, _ => null, () => true, _ => []) { HostTasks = Task.FromResult<IScriptHostTasks?>(_runs) };
    }

    public void Dispose() => _f.Dispose();

    private ScriptRunContext Run(bool test = false)
    {
        var id = _store.StartRun(_script.Id, test ? "test" : "trigger:4", null, "c", test, false);
        return new ScriptRunContext(id, _store.Use(_script.Id)!, null, [], test);
    }

    private Task<JsonNode?> Call(ScriptRunContext run, JsonObject args, CancellationToken? ct = null) => _calls.CallAsync(run, "hostTask.run", args, _waits, ct ?? Ct);

    private static JsonObject Task_(string name = "build", string? reason = null)
    {
        var args = new JsonObject { ["name"] = name };
        if (reason is not null) args["reason"] = reason;
        return args;
    }

    /// <summary>The person's Always for the task, given the way it is given: on a request of the team's agent.</summary>
    private async Task StandingApproval()
    {
        var first = await _f.Request();
        await _f.Finish(await _f.Svc.ApproveAsync(first.AskId!.Value, always: true, Ct));
        lock (_f.Wakes) _f.Wakes.Clear();
    }

    private async Task<TaskAskRow> WaitingAsk()
    {
        TaskAskRow? ask = null;
        await Wait.UntilAsync(() => (ask = _f.Svc.Store.PendingAsks().FirstOrDefault(a => a.Member == "Alpha/Releaser")) is not null, "the script's request to wait for the person");
        return ask!;
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_AnApprovedTaskIsGivenItsThirtySecondsToAppear(int hours)
    {
        await _f.SaveAsync(_f.Def());
        var clock = new SteppedTimeProvider();
        var runs = new HostTaskScriptRuns(_f.Svc, _store) { PollEvery = TimeSpan.FromMilliseconds(20), Clock = clock };
        var calls = new ScriptCalls(new NoTells(), _store, null, _ => null, () => true, _ => []) { HostTasks = Task.FromResult<IScriptHostTasks?>(runs) };
        var call = calls.CallAsync(Run(), "hostTask.run", Task_(), _waits, Ct);
        var ask = await WaitingAsk();
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection(_f.Db.ConnectionString))
        {
            // Approved, and its run is not recorded yet (here it never is).
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE integration_asks SET state = 'approved' WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", ask.Id);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        await clock.PolledAfterAsync(2);
        clock.Advance(TimeSpan.FromSeconds(15));
        clock.JumpWall(TimeSpan.FromHours(hours));
        await Task.WhenAny(call, clock.PolledAfterAsync(3));
        Assert.False(call.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(15));
        var refused = await Assert.ThrowsAsync<ScriptRefusal>(() => call.WaitAsync(TimeSpan.FromSeconds(8), Ct));
        Assert.Contains("but it did not start", refused.Message);
    }

    [Fact]
    public async Task UnderAStandingApproval_TheTaskStartsAtOnce_AndTheCallReturnsItsOutcome()
    {
        await _f.SaveAsync(_f.Def() with { CheckAfter = "The build folder has the installer." });
        await StandingApproval();
        var run = Run();

        var outcome = (await Call(run, Task_()))!;

        Assert.Equal(("build", true, 0, false), (outcome["task"]!.GetValue<string>(), outcome["ok"]!.GetValue<bool>(), outcome["exitCode"]!.GetValue<int>(), outcome["timedOut"]!.GetValue<bool>()));
        Assert.Null(outcome["stoppedBy"]);
        Assert.Equal("hello", outcome["output"]!.GetValue<string>().Trim());
        Assert.Equal("The build folder has the installer.", outcome["checkAfter"]!.GetValue<string>());
        Assert.True(File.Exists(outcome["log"]!.GetValue<string>()));
        Assert.Equal((false, false, false), (outcome["outputCut"]!.GetValue<bool>(), outcome["checkoutMoved"]!.GetValue<bool>(), outcome["checkoutDirty"]!.GetValue<bool>()));
        Assert.NotNull(outcome["seconds"]);
        // Recorded as the script's member's run, like an agent's; nobody was asked.
        var recorded = _f.Svc.Store.Run(outcome["run"]!.GetValue<long>())!;
        Assert.Equal(("Alpha/Releaser", "done", _f.G("rev-parse", "HEAD")), (recorded.RequestedBy, recorded.State, recorded.CommitSha));
        Assert.Equal(recorded.CommitSha, outcome["commit"]!.GetValue<string>());
        Assert.Empty(_f.Svc.Store.PendingAsks());
        // The time the task ran is waiting, not the script's own work.
        Assert.Equal((1, 0), (_waits.Total, _waits.Open));
        // The outcome is the call's: the script's member is known as one nobody wakes.
        Assert.True(_runs.IsScript("Alpha/Releaser"));
        Assert.True(_runs.IsScript("alpha/releaser"));
        Assert.False(_runs.IsScript("Alpha/Ada"));
    }

    [Fact]
    public async Task WithoutAnApproval_TheCallWaitsForThePersonsYes_ThenRunsTheTask_AndAFailedTaskIsAnOutcomeNotAnError()
    {
        _f.Write(_f.ScriptPath, "print compiling\nerror the signing key is missing\nexit 3");
        _f.Commit("a build that fails");
        await _f.SaveAsync(_f.Def());
        var run = Run();

        var call = Call(run, Task_(reason: "release 1.4"));
        var ask = await WaitingAsk();

        Assert.False(call.IsCompleted);
        Assert.Equal(("build", "Alpha/Releaser", $"release 1.4 (the script Release cutter, script run {run.RunId})"), (ask.TaskName, ask.Member, ask.Reason));
        await Wait.UntilAsync(() => _store.Run(run.RunId)!.Log.Length > 0, "the run's log to say it waits");
        Assert.Equal($"[yawble] the host task build waits for the person's approval in Needs you (request {ask.Id})\n", _store.Run(run.RunId)!.Log);
        Assert.Equal(1, _waits.Open); // waiting on the person
        Assert.Empty(_f.Svc.Store.RecentRuns(_f.TeamId, 10)); // nothing runs before the yes

        await _f.Svc.ApproveAsync(ask.Id, always: false, Ct);
        var outcome = (await call)!;

        Assert.Equal((false, 3, false), (outcome["ok"]!.GetValue<bool>(), outcome["exitCode"]!.GetValue<int>(), outcome["timedOut"]!.GetValue<bool>()));
        Assert.Contains("compiling", outcome["output"]!.GetValue<string>());
        Assert.Contains("the signing key is missing", outcome["output"]!.GetValue<string>());
        Assert.Equal(ask.Id, _f.Svc.Store.Run(outcome["run"]!.GetValue<long>())!.AskId);
        Assert.Equal(0, _waits.Open);

        // Run once is no standing approval: the next run asks again, and without a reason the request says who asks.
        var again = Run();
        var second = Call(again, Task_());
        var next = await WaitingAsk();
        Assert.Equal($"The script Release cutter runs it (script run {again.RunId}).", next.Reason);
        await _f.Svc.DeclineAsync(next.Id, "not today", Ct);
        Assert.Equal($"the person declined the host task build (request {next.Id}): not today; nothing ran", (await Assert.ThrowsAsync<ScriptRefusal>(() => second)).Message);
        // After a decline the task is not asked for again for a while, as for an agent.
        var soon = await Assert.ThrowsAsync<ScriptRefusal>(() => Call(Run(), Task_()));
        Assert.StartsWith("the host task build: the person declined this task a moment ago: not today.", soon.Message);
        Assert.Empty(_f.Svc.Store.PendingAsks());
    }

    [Fact]
    public async Task WhatAnAgentIsRefused_AScriptIsRefused_WithTheSameReason_AndItCanGiveNothingButAReason()
    {
        await _f.SaveAsync(_f.Def());
        async Task<string> Refused(JsonObject args) => (await Assert.ThrowsAsync<ScriptRefusal>(() => Call(Run(), args))).Message;

        Assert.Equal("there is no host task named 'deploy'. Tasks: build.", await Refused(Task_("deploy")));
        Assert.Equal("hostTask(name) needs the host task's name", await Refused([]));
        Assert.Equal("a host task takes only a reason, not 'args': the person defined its program, its arguments and its environment",
            await Refused(new JsonObject { ["name"] = "build", ["args"] = new JsonArray("--evil") }));
        Assert.Equal("a host task takes only a reason, not 'env': the person defined its program, its arguments and its environment",
            await Refused(new JsonObject { ["name"] = "build", ["env"] = new JsonObject { ["X"] = "1" } }));
        Assert.Equal("a host task's reason is one line of text", await Refused(new JsonObject { ["name"] = "build", ["reason"] = 5 }));

        // A checkout that is not clean: nothing is asked, as for an agent.
        _f.Write("stray.txt", "x");
        var dirty = await Refused(Task_());
        Assert.StartsWith("the host task build: the checkout ", dirty);
        Assert.Contains("uncommitted or untracked files", dirty);
        File.Delete(Path.Combine(_f.Repo, "stray.txt"));
        Assert.Empty(_f.Svc.Store.PendingAsks());

        // A request of the team's agent already waits: the script's is not a second one.
        var agents = await _f.Request();
        Assert.Equal($"the host task build already waits for the person's answer to an earlier request (request {agents.AskId}); it was not asked for again", await Refused(Task_()));
        Assert.Equal("Alpha/Ada", Assert.Single(_f.Svc.Store.PendingAsks()).Member);
        Assert.Equal(0, _waits.Open);

        // With no host tasks on the computer the call says so.
        var none = new ScriptCalls(new NoTells(), _store, null, _ => null, () => true, _ => []);
        Assert.Equal("host tasks are not available on this computer", (await Assert.ThrowsAsync<ScriptRefusal>(() => none.CallAsync(Run(), "hostTask.run", Task_(), _waits, Ct))).Message);
    }

    [Fact]
    public async Task ARunThatEndsWhileItsRequestWaits_WithdrawsIt_SoThePersonIsNotAskedForARunNothingWaitsFor()
    {
        await _f.SaveAsync(_f.Def());
        using var runEnds = new CancellationTokenSource();
        var call = Call(Run(), Task_(), runEnds.Token);
        var ask = await WaitingAsk();

        runEnds.Cancel(); // stopped, timed out, failed: the run is over

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        var closed = _f.Svc.Store.Ask(ask.Id)!;
        Assert.Equal(("declined", $"stale: withdrawn, {HostTaskScriptRuns.RunEnded}"), (closed.State, closed.Note));
        Assert.Empty(_f.Svc.Store.PendingAsks());
        Assert.Equal(0, _waits.Open);
        // It cannot be approved any more, nothing ran, and nobody was woken about it.
        await Assert.ThrowsAsync<ArgumentException>(() => _f.Svc.ApproveAsync(ask.Id, always: false, Ct));
        Assert.Empty(_f.Svc.Store.RecentRuns(_f.TeamId, 10));
        lock (_f.Wakes) Assert.Empty(_f.Wakes);
        // A withdrawal is no decline: the next run asks at once.
        var next = Call(Run(), Task_());
        var again = await WaitingAsk();
        Assert.NotEqual(ask.Id, again.Id);
        await _f.Svc.ApproveAsync(again.Id, always: false, Ct);
        Assert.True((await next)!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ARequestThatWentStaleWhileItWaited_IsFollowedToTheFreshOne_AndItsApprovalRunsTheTask()
    {
        await _f.SaveAsync(_f.Def());
        var run = Run();
        var call = Call(run, Task_());
        var first = await WaitingAsk();

        // The task's own script changes on the base branch before the person decides.
        _f.Write(_f.ScriptPath, "print hello again");
        _f.Commit("the build changed");
        var answered = await _f.Svc.ApproveAsync(first.Id, always: false, Ct);
        Assert.Equal(RequestKind.Asked, answered.Kind); // nothing ran: a fresh request shows the change

        var fresh = await WaitingAsk();
        Assert.Equal(answered.AskId, fresh.Id);
        await Wait.UntilAsync(() => _store.Run(run.RunId)!.Log.Contains($"a new request shows what changed (request {fresh.Id})"), "the run's log to say so");
        Assert.False(call.IsCompleted);

        await _f.Svc.ApproveAsync(fresh.Id, always: false, Ct);
        var outcome = (await call)!;
        Assert.Equal((true, "hello again"), (outcome["ok"]!.GetValue<bool>(), outcome["output"]!.GetValue<string>().Trim()));
    }

    [Fact]
    public async Task ATestRun_StartsNothing_ItLogsWhatItWouldRun_AndReturnsNull()
    {
        await _f.SaveAsync(_f.Def());
        await StandingApproval(); // even a task that would start at once
        var test = Run(test: true);

        Assert.Null(await Call(test, Task_(reason: "release 1.4")));

        Assert.Equal("[test run] would run the host task build\n", _store.Run(test.RunId)!.Log);
        Assert.Single(_f.Svc.Store.RecentRuns(_f.TeamId, 10)); // the approval's own run, no other
        Assert.Empty(_f.Svc.Store.PendingAsks());
        Assert.Equal(0, _waits.Total);
        // A name that is no task of the team is refused in a Test run too, so a typing mistake shows there.
        Assert.Equal("there is no host task named 'biuld' for Alpha. Host tasks: build.", (await Assert.ThrowsAsync<ScriptRefusal>(() => Call(Run(test: true), Task_("biuld")))).Message);
        Assert.Equal("a host task takes only a reason, not 'args': the person defined its program, its arguments and its environment",
            (await Assert.ThrowsAsync<ScriptRefusal>(() => Call(Run(test: true), new JsonObject { ["name"] = "build", ["args"] = new JsonArray() }))).Message);
    }

    [Fact]
    public async Task AtTheAppsStart_RequestsOfScriptRunsThatAreGone_AreWithdrawn_AnAgentsStay()
    {
        await _f.SaveAsync(_f.Def());
        await _f.SaveAsync(_f.Def("deploy"));
        var agents = await _f.Request("deploy");
        // A script run asked and the app closed: its request is still in the database, with no run behind it.
        var left = await _f.Svc.RequestAsync(_f.TeamId, "build", "from a run that is gone", "Alpha/Releaser", 0, 0, Ct);
        Assert.Equal(RequestKind.Asked, left.Kind);

        Assert.Equal(1, _runs.WithdrawLeftOver());

        Assert.Equal(agents.AskId, Assert.Single(_f.Svc.Store.PendingAsks()).Id);
        Assert.Equal($"stale: withdrawn, {HostTaskScriptRuns.AppRestarted}", _f.Svc.Store.Ask(left.AskId!.Value)!.Note);
        Assert.Equal(0, _runs.WithdrawLeftOver());
        // The run that starts again from the top asks again.
        var call = Call(Run(), Task_());
        var ask = await WaitingAsk();
        await _f.Svc.ApproveAsync(ask.Id, always: false, Ct);
        Assert.True((await call)!["ok"]!.GetValue<bool>());
    }

    private sealed class NoTells : IScriptTellBus
    {
        public Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ScriptTellTeam>>([]);
        public Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct) => throw new InvalidOperationException("no tells here");
        public Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct) => Task.FromResult<ScriptTellOutcome?>(null);
    }
}
