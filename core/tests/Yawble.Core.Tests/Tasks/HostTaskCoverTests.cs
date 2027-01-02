using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// A request for a host run that another run already covers waits on that run instead of running again: the same task,
/// team and values join it ('same'); a queued request whose commit is an ancestor of a newer queued or running run's
/// commit folds into it ('ancestor') and passes when it passes, and runs on its own for its own commit when it does not.
/// runAnyway skips both (only the person or a Manager), and a task's runsAtOnce lets that many of its runs start together.
/// Fakes only: a temp git checkout with its own commits, the test program's stand-in task, a temp database.
/// </summary>
[Trait("Speed", "Slow")]
public class HostTaskCoverTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Ada = "Alpha/Ada", Bob = "Alpha/Bob";

    /// <summary>Script steps of a run that fails and says which test did: such a failure answers an identical request.</summary>
    private const string FailsATest = "print ::yawble failure A.bad\nexit 1";

    /// <summary>The checkout's commits a value can name: <c>A</c> is an ancestor of <c>B</c> (HEAD); <c>Side</c> is neither's.</summary>
    private sealed record Commits(string A, string B, string Side, string Flag);

    /// <summary>
    /// "long" (no parameters) waits for the flag and holds the checkout; "check" and "check2" take a commit and wait for the flag;
    /// "pick" takes a commit and a mode. Each is always allowed.
    /// </summary>
    private static async Task<Commits> SetUpAsync(TaskFixture f, string checkSteps = "")
    {
        var flag = Path.Combine(f.Db.Dir, "go.flag");
        var first = f.G("rev-parse", "HEAD");
        f.Write("scripts/long.task", $"wait-for {flag} 60");
        f.Write("scripts/check.task", $"wait-for {flag} 60\nargs\n{checkSteps}");
        var a = f.Commit("scripts");
        f.Write("other.txt", "b");
        var b = f.Commit("b");
        var side = f.G("-c", "user.name=t", "-c", "user.email=t@example.com", "commit-tree", a + "^{tree}", "-p", first, "-m", "side");
        await f.SaveAsync(f.Def("long", script: "scripts/long.task"));
        await f.SaveAsync(CommitDef(f, "check"));
        await f.SaveAsync(CommitDef(f, "check2"));
        await f.SaveAsync(f.Def("pick", args: l => { l.Add("{commit}"); l.Add("{mode}"); }, script: "scripts/check.task")
            with { Params = [TaskParam.Commit("commit"), TaskParam.Choice("mode", "x", "y")] });
        foreach (var name in new[] { "long", "check", "check2", "pick" }) await AlwaysAsync(f, f.TeamId, name);
        return new Commits(a, b, side, flag);
    }

    private static HostTaskDef CommitDef(TaskFixture f, string name, int runsAtOnce = 1) =>
        f.Def(name, args: l => l.Add("{commit}"), script: "scripts/check.task") with { Params = [TaskParam.Commit("commit")], RunsAtOnce = runsAtOnce };

    private static async Task AlwaysAsync(TaskFixture f, long teamId, string name)
    {
        var cover = await f.Svc.AlwaysCoverAsync(teamId, name, Ct);
        Assert.True((await f.Svc.AlwaysAllowAsync(teamId, name, cover.Key, Ct)).On);
    }

    private static Dictionary<string, string> At(string commit, string? mode = null) =>
        mode is null ? new() { ["commit"] = commit } : new() { ["commit"] = commit, ["mode"] = mode };

    private static Task<TaskRequestResult> Ask(TaskFixture f, string member, string task, Dictionary<string, string> values, bool runAnyway = false, long? team = null) =>
        f.Svc.RequestAsync(team ?? f.TeamId, task, "need it", member, 1, member == Ada ? 7 : 8, Ct, values: values, runAnyway: runAnyway);

    private static async Task<long> StartLongAsync(TaskFixture f)
    {
        var started = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        Assert.Equal(RequestKind.Started, started.Kind);
        return started.RunId!.Value;
    }

    private static TaskRunRow Run(TaskFixture f, long id) => f.Svc.Store.Run(id)!;

    private static async Task<TaskRunRow> Over(TaskFixture f, long id)
    {
        await f.Svc.WaitForRunAsync(id).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return Run(f, id);
    }

    private static TaskWake[] WakesOf(TaskFixture f) { lock (f.Wakes) return [.. f.Wakes]; }

    private static string Short(string sha) => TaskPinning.Short(sha);

    private static async Task<JsonNode> Rpc(TaskFixture f, string method, JsonObject p)
    {
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        using (Actor.Use(Actor.Window)) return (await rpc.DispatchAsync(method, p, Ct))!;
    }

    private static JsonObject RunListed(JsonNode runs, long id) => runs.AsArray().Single(r => r!["id"]!.GetValue<long>() == id)!.AsObject();

    // ------------------------------------------------------------------ the same task and values

    [Fact]
    public async Task ADuplicateOfARunningRun_JoinsIt_NoNewRun_AndBothAskersAreWokenWithItsResult()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        var first = await Ask(f, Ada, "check", At(c.B));
        Assert.Equal(RequestKind.Started, first.Kind);
        var runId = first.RunId!.Value;

        var joined = await Ask(f, Bob, "check", At(Short(c.B))); // a short sha names the same commit: compared as the full sha
        Assert.Equal(RequestKind.Queued, joined.Kind);
        Assert.Equal($"joined run {runId} (same task and values)", joined.Covered);
        Assert.StartsWith($"Joined run {runId} (same task and values) (standing approval): run {joined.RunId} of task check with commit={c.B} waits for it", joined.Text);
        var own = joined.RunId!.Value;
        var row = Run(f, own);
        Assert.Equal("queued", row.State);
        Assert.Equal((runId, CoverRelations.Same, c.B, c.B), (row.CoveredByRunId!.Value, row.CoveredRelation, row.CoveredCommit, row.CoveringCommit));
        Assert.Equal($"queued: joined run {runId} (same task and values)", HostTaskRunText.Outcome(row));
        Assert.Equal([runId], f.Svc.Store.RunningRunIds(f.Svc.Store.Task(f.TeamId, "check")!.Id)); // no second run started

        // The contract the window reads: coveredBy on the run, null on the run that runs.
        var runs = await Rpc(f, "tasks.runs", new JsonObject { ["teamId"] = f.TeamId });
        var covered = RunListed(runs, own)["coveredBy"]!.AsObject();
        Assert.Equal(runId, covered["runId"]!.GetValue<long>());
        Assert.Equal("same", covered["relation"]!.GetValue<string>());
        Assert.Equal(c.B, covered["commit"]!.GetValue<string>());
        Assert.Equal(c.B, covered["coveringCommit"]!.GetValue<string>());
        Assert.Null(RunListed(runs, runId)["coveredBy"]);

        File.WriteAllText(c.Flag, "go");
        var ran = await Over(f, runId);
        var shared = await Over(f, own);
        Assert.Equal(("done", 0), (ran.State, ran.ExitCode));
        Assert.Equal(("done", 0), (shared.State, shared.ExitCode));
        Assert.Equal(ran.LogPath, shared.LogPath); // its result is the run's: no log of its own
        Assert.Equal(runId, shared.CoveredByRunId); // the record keeps what covered it

        var wakes = WakesOf(f).Where(w => !w.Progress).ToList();
        var ada = Assert.Single(wakes, w => w.Member == Ada);
        Assert.Equal(runId, ada.Run!.Id);
        Assert.Contains("exit 0", ada.Text);
        var bob = Assert.Single(wakes, w => w.Member == Bob);
        Assert.Equal(own, bob.Run!.Id);
        Assert.Equal(0, bob.Run.ExitCode);
        Assert.StartsWith($"task check: run {own} with commit={c.B} joined run {runId} (same task and values), which ended: exit 0", bob.Text);
        Assert.Contains("Full log: ", bob.Text);
        Assert.Contains($"arg {c.B}", bob.Tail);
    }

    [Fact]
    public async Task TwoIdenticalRequestsAtOnce_StartOneProcess_AndBothAnswerWithTheSameRun()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);

        var results = await Task.WhenAll(
            Task.Run(() => Ask(f, Ada, "check", At(c.B)), Ct),
            Task.Run(() => Ask(f, Bob, "check", At(c.B)), Ct));

        var started = Assert.Single(results, r => r.Kind == RequestKind.Started);
        var joined = Assert.Single(results, r => r.Kind == RequestKind.Queued);
        var runId = started.RunId!.Value;
        Assert.Equal($"joined run {runId} (same task and values)", joined.Covered);
        Assert.Equal([runId], f.Svc.Store.RunningRunIds(f.Svc.Store.Task(f.TeamId, "check")!.Id)); // one process
        Assert.DoesNotContain(f.Svc.Store.QueuedRuns(), q => q.CoveredByRunId is null); // nothing waits to run again

        File.WriteAllText(c.Flag, "go");
        var ran = await Over(f, runId);
        var shared = await Over(f, joined.RunId!.Value);
        Assert.Equal(runId, shared.CoveredByRunId);
        Assert.Equal(ran.LogPath, shared.LogPath); // the covered request wrote no log of its own
        Assert.Equal(1, f.Svc.Store.RecentRuns(f.TeamId, 50).Count(r => r.CoveredByRunId is null && r.Id is var id && (id == runId || id == joined.RunId)));
    }

    [Fact]
    public async Task AJoinedRequest_KeepsTheInputHashAndTestedCommit_SoALookupFindsBothRows()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        var first = await Ask(f, Ada, "check", At(c.B));
        var joined = await Ask(f, Bob, "check", At(c.B));
        Assert.Equal(RequestKind.Queued, joined.Kind);

        var ranRow = Run(f, first.RunId!.Value);
        var coveredRow = Run(f, joined.RunId!.Value);
        Assert.NotNull(ranRow.InputHash);
        Assert.Equal(ranRow.InputHash, coveredRow.InputHash);
        Assert.Equal(c.B, coveredRow.TestedCommit);
        Assert.Equal(ranRow.TestedCommit, coveredRow.TestedCommit);

        File.WriteAllText(c.Flag, "go");
        await Over(f, first.RunId.Value);
        await Over(f, joined.RunId.Value);
        Assert.Equal(ranRow.InputHash, Run(f, joined.RunId.Value).InputHash);
    }

    [Fact]
    public async Task AnAttachedRow_IsRecordedAsReusedFromTheCoveringRun_DurationZero_WithItsInputHashAndTestedCommit()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        var blocker = await StartLongAsync(f);
        var older = (await Ask(f, Ada, "check", At(c.A))).RunId!.Value; // folds into the newer one ('ancestor')
        var newer = (await Ask(f, Bob, "check", At(c.B))).RunId!.Value;
        var joined = (await Ask(f, "Alpha/Cy", "check", At(c.B))).RunId!.Value; // joins the newer one ('same')
        Assert.Equal(newer, Run(f, older).CoveredByRunId);
        Assert.Equal(newer, Run(f, joined).CoveredByRunId);

        File.WriteAllText(c.Flag, "go");
        await Over(f, blocker);
        var ran = await Over(f, newer);
        Assert.Equal(RunResults.Passed, ran.Result);
        Assert.False(ran.Reused);
        Assert.NotNull(ran.InputHash);
        Assert.NotNull(ran.DurationMs);

        foreach (var id in new[] { older, joined })
        {
            var row = await Over(f, id);
            Assert.True(row.Reused);
            Assert.Equal(newer, row.ReusedFrom);
            Assert.Equal(0, row.DurationMs);
            Assert.Equal(ran.InputHash, row.InputHash);
            Assert.Equal(ran.TestedCommit, row.TestedCommit);
            Assert.Equal(c.B, row.TestedCommit);
            Assert.Equal((ran.Result, ran.ExitCode, ran.LogPath), (row.Result, row.ExitCode, row.LogPath)); // the covering run's result stays
            Assert.Equal(newer, row.CoveredByRunId); // coveredBy is kept as it was

            var json = HostTaskRpc.RunJson(row);
            Assert.True(json["reused"]!.GetValue<bool>());
            Assert.Equal(newer, json["reusedFrom"]!.GetValue<long>());
            Assert.Equal(0, json["durationMs"]!.GetValue<long>());
            Assert.Equal(ran.InputHash, json["inputHash"]!.GetValue<string>());
            Assert.Equal(ran.TestedCommit, json["testedCommit"]!.GetValue<string>());
            Assert.Equal(newer, RunListed(await Rpc(f, "tasks.runs", new JsonObject { ["teamId"] = f.TeamId }), id)["coveredBy"]!["runId"]!.GetValue<long>());
        }

        // test_runs shows the covering run as it is shown, like any reused row.
        var listed = HostTaskRpc.TestRunRows(f.Svc, f.TeamId, new JsonObject { ["program"] = "check" });
        var attached = listed.Single(r => r!["id"]!.GetValue<long>() == joined)!;
        Assert.Equal(f.Svc.ShownRun(f.TeamId, newer), attached["reusedFrom"]!.GetValue<string>());

        // An attached row is never the pass a later lookup answers with, and never counts as a run executed.
        Assert.Equal(newer, f.Svc.Store.PassedRun(f.TeamId, "check", ran.InputHash!)!.Id);
        Assert.Equal(newer, f.Svc.Store.EndedRun(f.TeamId, "check", ran.InputHash!)!.Id);
        Assert.Equal(1, f.Svc.Store.ExecutedRuns(f.TeamId, "check", 1)); // only the newer run ran
        Assert.Equal(ran.DurationMs, Assert.Single(f.Svc.Store.PassedDurations(f.TeamId, "check", 10, 0)));
    }

    [Fact]
    public async Task ACoveredRequestThatRunsOnItsOwn_IsARealRun_NotReused_WithItsOwnDuration()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f, checkSteps: "exit 1");
        var blocker = await StartLongAsync(f);
        var older = (await Ask(f, Ada, "check", At(c.A))).RunId!.Value;
        var newer = (await Ask(f, Bob, "check", At(c.B))).RunId!.Value;
        Assert.Equal(newer, Run(f, older).CoveredByRunId);

        File.WriteAllText(c.Flag, "go");
        await Over(f, blocker);
        Assert.Equal(RunResults.Failed, (await Over(f, newer)).Result);
        var own = await Over(f, older); // requeued: it ran for its own commit
        Assert.False(own.Reused);
        Assert.Null(own.ReusedFrom);
        Assert.Null(own.CoveredByRunId);
        Assert.NotNull(own.DurationMs);
        Assert.Equal(c.A, own.TestedCommit);
        Assert.NotEqual(Run(f, newer).InputHash, own.InputHash);
        Assert.NotEqual(Run(f, newer).LogPath, own.LogPath);
    }

    // ------------------------------------------------------------------ a run that already ended

    /// <summary>The runs of the task that started a process of their own (not a row written for a reused or joined request).</summary>
    private static int Processes(TaskFixture f, string task) =>
        f.Svc.Store.RecentRuns(f.TeamId, 100).Count(r => r.TaskName == task && !r.Reused && r.CoveredByRunId is null);

    [Fact]
    public async Task AnEndedPassedRun_AnswersAnIdenticalRequest_NoProcess_SameRun_AndTheRowIsFilled()
    {
        using var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        var c = await SetUpAsync(f);
        File.WriteAllText(c.Flag, "go");
        var first = await Ask(f, Ada, "check", At(c.B));
        Assert.Equal(RequestKind.Started, first.Kind);
        var ran = await Over(f, first.RunId!.Value);
        Assert.Equal(RunResults.Passed, ran.Result);

        var again = await Ask(f, Bob, "check", At(Short(c.B)));
        Assert.Equal(RequestKind.Reused, again.Kind);
        Assert.Equal(first.RunId, again.RunId);
        Assert.StartsWith($"reused: passed on {Short(c.B)} in run ", again.Text);
        Assert.Equal(1, Processes(f, "check"));

        var row = f.Svc.Store.RecentRuns(f.TeamId, 100).Single(r => r.Reused);
        Assert.Equal(first.RunId, row.ReusedFrom);
        Assert.Equal(first.RunId, row.CoveredByRunId);
        Assert.Equal(CoverRelations.Same, row.CoveredRelation);
        Assert.Equal(ran.InputHash, row.InputHash);
        Assert.NotNull(row.InputHash);
        Assert.Equal(c.B, row.TestedCommit);
        Assert.Equal((RunResults.Passed, 0, ran.LogPath), (row.Result, row.ExitCode, row.LogPath));
        Assert.Contains(f.Svc.Store.RunRecords(new RunRecordFilter(InputHash: ran.InputHash)), r => r.Id == row.Id);
    }

    [Fact]
    public async Task AnEndedFailedRun_AnswersAnIdenticalRequest_NoProcess_WithTheRunAnywayHint()
    {
        using var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        var c = await SetUpAsync(f, checkSteps: FailsATest);
        File.WriteAllText(c.Flag, "go");
        var first = await Ask(f, Ada, "check", At(c.B));
        var ran = await Over(f, first.RunId!.Value);
        Assert.Equal((RunResults.Failed, 1), (ran.Result, ran.ExitCode));

        var again = await Ask(f, Ada, "check", At(c.B));
        Assert.Equal(RequestKind.Reused, again.Kind);
        Assert.Equal(first.RunId, again.RunId);
        Assert.Contains($"run T{f.Svc.ShownRun(f.TeamId, first.RunId.Value).TrimStart('T')} already failed on {Short(c.B)} with these inputs", again.Text);
        Assert.Contains("exit code 1", again.Text);
        Assert.Contains(ran.LogPath!, again.Text);
        Assert.Contains("Ask with runAnyway to run it again", again.Text);
        Assert.Equal(1, Processes(f, "check"));

        var row = f.Svc.Store.RecentRuns(f.TeamId, 100).Single(r => r.Reused);
        Assert.Equal((RunResults.Failed, 1, first.RunId), (row.Result, row.ExitCode, row.CoveredByRunId));
        Assert.Equal(ran.InputHash, row.InputHash);
        Assert.Contains(f.Svc.Store.RunRecords(new RunRecordFilter(InputHash: ran.InputHash, Result: RunResults.Failed)), r => r.Id == row.Id);
    }

    [Fact]
    public async Task AStoppedRun_IsNotReused_ANewRunStarts()
    {
        using var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        var c = await SetUpAsync(f);
        var first = await Ask(f, Ada, "check", At(c.B)); // waits for the flag
        await f.Svc.StopAsync(first.RunId!.Value);
        Assert.Equal(RunResults.Stopped, (await Over(f, first.RunId.Value)).Result);

        File.WriteAllText(c.Flag, "go");
        var again = await Ask(f, Ada, "check", At(c.B));
        Assert.Equal(RequestKind.Started, again.Kind);
        Assert.NotEqual(first.RunId, again.RunId);
        Assert.Equal(RunResults.Passed, (await Over(f, again.RunId!.Value)).Result);
        Assert.Equal(2, Processes(f, "check"));
    }

    [Fact]
    public async Task ATimedOutRun_IsNotReused_ANewRunStarts()
    {
        using var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        var c = await SetUpAsync(f);
        await f.SaveAsync(CommitDef(f, "slow") with { TimeoutSeconds = 10 });
        await AlwaysAsync(f, f.TeamId, "slow");
        f.Svc.SecondLength = TimeSpan.FromMilliseconds(100); // the 10 s limit runs out after one real second
        var first = await Ask(f, Ada, "slow", At(c.B)); // waits for a flag nobody writes
        var ran = await Over(f, first.RunId!.Value);
        Assert.True(ran.TimedOut);

        File.WriteAllText(c.Flag, "go");
        var again = await Ask(f, Ada, "slow", At(c.B));
        Assert.Equal(RequestKind.Started, again.Kind);
        Assert.NotEqual(first.RunId, again.RunId);
        await Over(f, again.RunId!.Value);
        Assert.Equal(2, Processes(f, "slow"));
    }

    [Fact]
    public async Task ADifferentCommitOrValue_IsNotReused_ANewRunStarts()
    {
        using var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        var c = await SetUpAsync(f);
        File.WriteAllText(c.Flag, "go");
        var first = await Ask(f, Ada, "pick", At(c.B, "x"));
        await Over(f, first.RunId!.Value);

        var otherValue = await Ask(f, Ada, "pick", At(c.B, "y"));
        Assert.Equal(RequestKind.Started, otherValue.Kind);
        await Over(f, otherValue.RunId!.Value);
        var otherCommit = await Ask(f, Ada, "pick", At(c.A, "x"));
        Assert.Equal(RequestKind.Started, otherCommit.Kind);
        await Over(f, otherCommit.RunId!.Value);
        Assert.Equal(3, Processes(f, "pick"));
    }

    [Fact]
    public async Task RunAnywayOnAnEndedRun_StartsANewRun_ForAPassAndAFail()
    {
        using var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        var c = await SetUpAsync(f);
        File.WriteAllText(c.Flag, "go");
        var passed = await Ask(f, Ada, "check", At(c.B));
        await Over(f, passed.RunId!.Value);
        var again = await Ask(f, Ada, "check", At(c.B), runAnyway: true);
        Assert.Equal(RequestKind.Started, again.Kind);
        Assert.NotEqual(passed.RunId, again.RunId);
        await Over(f, again.RunId!.Value);
        Assert.Equal(2, Processes(f, "check"));
    }

    [Fact]
    public async Task RunAnywayOnAnEndedFailedRun_StartsANewRun()
    {
        using var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        var c = await SetUpAsync(f, checkSteps: FailsATest);
        File.WriteAllText(c.Flag, "go");
        var failed = await Ask(f, Ada, "check", At(c.B));
        await Over(f, failed.RunId!.Value);
        Assert.Equal(RequestKind.Reused, (await Ask(f, Ada, "check", At(c.B))).Kind);
        var again = await Ask(f, Ada, "check", At(c.B), runAnyway: true);
        Assert.Equal(RequestKind.Started, again.Kind);
        Assert.NotEqual(failed.RunId, again.RunId);
        Assert.Equal(RunResults.Failed, (await Over(f, again.RunId!.Value)).Result);
        Assert.Equal(2, Processes(f, "check"));
    }

    // ------------------------------------------------------------------ an ancestor commit

    [Fact]
    public async Task AQueuedAncestorCommit_FoldsIntoTheNewerRun_AndPassesWhenItPasses()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        var blocker = await StartLongAsync(f);

        var older = await Ask(f, Ada, "check", At(c.A));
        Assert.Equal(RequestKind.Queued, older.Kind);
        Assert.Null(older.Covered);
        var newer = await Ask(f, Bob, "check", At(c.B));
        Assert.Equal(RequestKind.Queued, newer.Kind);
        Assert.Null(newer.Covered); // the newer one runs itself
        var (o, n) = (older.RunId!.Value, newer.RunId!.Value);

        var cover = $"covered by run {n} ({Short(c.A)} is an ancestor of {Short(c.B)})";
        var row = Run(f, o);
        Assert.Equal((n, CoverRelations.Ancestor, c.A, c.B), (row.CoveredByRunId!.Value, row.CoveredRelation, row.CoveredCommit, row.CoveringCommit));
        Assert.Equal(n, row.WaitsForRunId);
        Assert.Contains(WakesOf(f), w => w.Progress && w.Member == Ada && w.Text.StartsWith($"task check: run {o} with commit={c.A} is {cover}", StringComparison.Ordinal));
        Assert.Equal(blocker, Run(f, n).WaitsForRunId); // the newer one waits for the checkout, not behind the folded one

        // A later request for the older commit folds into the newer run at once.
        var again = await Ask(f, Ada, "check", At(c.A));
        Assert.Equal(cover, again.Covered);

        // host_task_status says it while it waits.
        var status = new ConciergeHostTasks(new HostTaskRpc(f.Svc, _ => ["main"]));
        Assert.Contains($"queued: {cover}", status.Status(new JsonObject { ["run"] = o }, _ => null));

        File.WriteAllText(c.Flag, "go");
        await Over(f, blocker);
        var ran = await Over(f, n);
        var folded = await Over(f, o);
        await Over(f, again.RunId!.Value);
        Assert.Equal(0, ran.ExitCode);
        Assert.Equal(("done", 0, n), (folded.State, folded.ExitCode, folded.CoveredByRunId));
        Assert.Equal(c.B, Assert.Single(HostTaskRpc.ValuesNode(ran.ParamValues)!).Value!.GetValue<string>());
        Assert.Equal(c.A, HostTaskRpc.ValuesNode(folded.ParamValues)!["commit"]!.GetValue<string>()); // it keeps its own values
        var done = Assert.Single(WakesOf(f), w => !w.Progress && w.Run?.Id == o);
        Assert.StartsWith($"task check: run {o} with commit={c.A} {cover}, which ended: exit 0", done.Text);
        Assert.Contains($"Covered by run {n} ({Short(c.A)} is an ancestor of {Short(c.B)}): this is run {n}'s result.",
            status.Status(new JsonObject { ["run"] = o }, _ => null));
        Assert.Single(WakesOf(f), w => !w.Progress && w.Member == Bob && w.Run?.Id == n);
    }

    [Fact]
    public async Task WhenTheNewerRunFails_TheFoldedRequestRunsOnItsOwn_ForItsOwnCommit()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f, checkSteps: "exit 1");
        var blocker = await StartLongAsync(f);
        var older = (await Ask(f, Ada, "check", At(c.A))).RunId!.Value;
        var newer = (await Ask(f, Bob, "check", At(c.B))).RunId!.Value;
        Assert.Equal(newer, Run(f, older).CoveredByRunId);
        var duplicate = await Ask(f, "Alpha/Cy", "check", At(c.B));
        Assert.Equal($"joined run {newer} (same task and values)", duplicate.Covered);

        File.WriteAllText(c.Flag, "go");
        await Over(f, blocker);
        Assert.Equal(1, (await Over(f, newer)).ExitCode);
        // The same values share the failure: running them again would fail the same way.
        var shared = await Over(f, duplicate.RunId!.Value);
        Assert.Equal(("done", 1, (long?)newer, (string?)null), (shared.State, shared.ExitCode, shared.CoveredByRunId, shared.CoverNote));
        Assert.Contains(WakesOf(f), w => !w.Progress && w.Member == "Alpha/Cy" && w.Text.Contains($"joined run {newer} (same task and values), which ended: exit 1"));
        var note = $"run {newer} failed, so {Short(c.A)} runs on its own as run {older}";
        Assert.Contains(WakesOf(f), w => w.Progress && w.Member == Ada && w.Text == $"task check: {note}. You will be woken when it starts and with the result.");

        var own = await Over(f, older);
        Assert.Equal("done", own.State);
        Assert.Equal(1, own.ExitCode); // it ran itself: its own log, its own commit
        Assert.Null(own.CoveredByRunId);
        Assert.Equal(note, own.CoverNote);
        Assert.NotNull(own.LogPath);
        Assert.NotEqual(Run(f, newer).LogPath, own.LogPath);
        Assert.Equal(c.A, HostTaskRpc.ValuesNode(own.ParamValues)!["commit"]!.GetValue<string>());
        Assert.Contains($"arg {c.A}", File.ReadAllText(own.LogPath!));
        Assert.DoesNotContain($"arg {c.B}", File.ReadAllText(own.LogPath!));
        Assert.True(string.CompareOrdinal(own.StartedAt, Run(f, newer).EndedAt) >= 0);
        var runs = await Rpc(f, "tasks.runs", new JsonObject { ["teamId"] = f.TeamId });
        Assert.Null(RunListed(runs, older)["coveredBy"]);
        Assert.Equal(note, RunListed(runs, older)["coverNote"]!.GetValue<string>());
        var status = new ConciergeHostTasks(new HostTaskRpc(f.Svc, _ => ["main"])).Status(new JsonObject { ["run"] = older }, _ => null);
        Assert.Contains($"Run {newer} failed, so {Short(c.A)} runs on its own as run {older}.", status);
        Assert.Single(WakesOf(f), w => !w.Progress && w.Member == Ada && w.Run?.Id == older && w.Text.Contains("exit 1"));
    }

    [Fact]
    public async Task WhenTheNewerQueuedRunIsCancelled_TheFoldedRequestRunsOnItsOwn()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        var blocker = await StartLongAsync(f);
        var older = (await Ask(f, Ada, "check", At(c.A))).RunId!.Value;
        var newer = (await Ask(f, Bob, "check", At(c.B))).RunId!.Value;
        Assert.True(f.Svc.Cancel(newer));
        Assert.Contains(WakesOf(f), w => w.Progress && w.Member == Ada && w.Text.Contains($"run {newer} did not run, so {Short(c.A)} runs on its own as run {older}"));
        Assert.Equal(blocker, Run(f, older).WaitsForRunId);
        File.WriteAllText(c.Flag, "go");
        var own = await Over(f, older);
        Assert.Equal(("done", 0), (own.State, own.ExitCode));
        Assert.Equal("not-run", Run(f, newer).State);
    }

    [Fact]
    public async Task NothingFolds_AcrossTeamsTasksOtherValuesOrCommitsThatAreNotAncestors()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        long beta;
        using (var s = f.Db.OpenStore()) beta = s.CreateTeam("Beta");
        await f.Svc.SaveAsync(beta, CommitDef(f, "check"), Ct);
        await AlwaysAsync(f, beta, "check");
        var blocker = await StartLongAsync(f);

        var a = await Ask(f, Ada, "check", At(c.A));
        var otherTeam = await Ask(f, "Beta/Bea", "check", At(c.B), team: beta); // another team, the same checkout
        var otherTask = await Ask(f, Ada, "check2", At(c.B));
        var pickA = await Ask(f, Ada, "pick", At(c.A, "x"));
        var pickB = await Ask(f, Bob, "pick", At(c.B, "y")); // a newer commit, but another mode
        var side = await Ask(f, Bob, "check", At(c.Side)); // neither's ancestor
        foreach (var r in new[] { a, otherTeam, otherTask, pickA, pickB, side })
        {
            Assert.Null(r.Covered);
            Assert.Null(Run(f, r.RunId!.Value).CoveredByRunId);
        }
        // The same mode at the newer commit: pick at A folds into it, and nothing else does.
        var pickB2 = await Ask(f, Bob, "pick", At(c.B, "x"));
        Assert.Null(pickB2.Covered);
        Assert.Equal(pickB2.RunId, Run(f, pickA.RunId!.Value).CoveredByRunId);
        foreach (var r in new[] { a, otherTeam, otherTask, pickB, side }) Assert.Null(Run(f, r.RunId!.Value).CoveredByRunId);

        File.WriteAllText(c.Flag, "go");
        await Over(f, blocker);
        foreach (var r in new[] { a, otherTeam, otherTask, pickA, pickB, pickB2, side }) Assert.Equal(0, (await Over(f, r.RunId!.Value)).ExitCode);
    }

    // ------------------------------------------------------------------ run anyway

    [Fact]
    public async Task RunAnyway_NeitherJoinsNorFolds_AndAMemberMayNotAskForIt()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        var running = (await Ask(f, Ada, "check", At(c.B))).RunId!.Value;

        var same = await f.Svc.RunNowAsync(f.TeamId, "check", Ct, At(c.B), runAnyway: true);
        Assert.Equal(RequestKind.Queued, same.Kind);
        Assert.Null(same.Covered);
        Assert.Equal($"Allowed: waits for run {running} (check) to finish", same.Text);
        var ancestor = await Ask(f, Bob, "check", At(c.A), runAnyway: true);
        Assert.Null(ancestor.Covered);
        Assert.Null(Run(f, ancestor.RunId!.Value).CoveredByRunId);

        // Without it, the person's Run now joins the running one.
        var joined = await f.Svc.RunNowAsync(f.TeamId, "check", Ct, At(c.B));
        Assert.Equal($"Joined run {running} (same task and values): run {joined.RunId} waits for it and gets its result", joined.Text);
        Assert.Equal("queued", HostTaskRpc.Result(joined)["kind"]!.GetValue<string>());

        // The window's tasks.runNow takes runAnyway; anything but a boolean is refused.
        var viaRpc = await Rpc(f, "tasks.runNow", new JsonObject { ["teamId"] = f.TeamId, ["name"] = "check", ["values"] = new JsonObject { ["commit"] = c.B }, ["runAnyway"] = true });
        Assert.Equal($"Allowed: waits for run {ancestor.RunId} (check) to finish", viaRpc["text"]!.GetValue<string>()); // the latest queued one ahead
        var bad = await Assert.ThrowsAsync<Ipc.RpcException>(() => Rpc(f, "tasks.runNow",
            new JsonObject { ["teamId"] = f.TeamId, ["name"] = "check", ["values"] = new JsonObject { ["commit"] = c.B }, ["runAnyway"] = "yes" }));
        Assert.Contains("runAnyway is true or false", bad.Message);

        // task_run: a member is refused in a plain sentence before anything is asked or run; the Manager may.
        using (var s = f.Db.OpenStore())
        {
            var manager = s.AddMember(f.TeamId, "Boss", MemberRole.Manager);
            var member = s.AddMember(f.TeamId, "Dev", MemberRole.Member);
            var root = s.Append(new NewMessage(MessageTypes.Instruction(manager), BatchText.InstructionPayload("go"), MessageTypes.PersonSource));
            var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
            var args = new JsonObject { ["name"] = "check", ["reason"] = "own run", ["values"] = new JsonObject { ["commit"] = c.B }, ["runAnyway"] = true };
            var before = f.Svc.Store.QueuedRuns().Count;
            var refused = await rpc.CallToolAsync(new RunContext(null!, 1, member, [root]), HostTaskRpc.RunTool, args.DeepClone().AsObject(), Ct);
            Assert.Equal("refused: " + HostTaskRpc.MemberMayNotRunAnyway, refused);
            Assert.Equal(before, f.Svc.Store.QueuedRuns().Count);
            var allowed = await rpc.CallToolAsync(new RunContext(null!, 2, manager, [root]), HostTaskRpc.RunTool, args.DeepClone().AsObject(), Ct);
            Assert.StartsWith("Allowed: waits for run", allowed);
            Assert.Contains(rpc.ToolsFor(f.TeamId), t => t["name"]!.GetValue<string>() == HostTaskRpc.RunTool
                && t.ToJsonString().Contains("\"runAnyway\"", StringComparison.Ordinal));
        }

        File.WriteAllText(c.Flag, "go");
        foreach (var id in f.Svc.Store.RecentRuns(f.TeamId, 50).Where(r => r.State is "queued" or "running").Select(r => r.Id).ToList()) await Over(f, id);
        Assert.Equal(0, Run(f, ancestor.RunId.Value).ExitCode);
    }

    // ------------------------------------------------------------------ runs at once

    [Fact]
    public async Task RunsAtOnce_One_KeepsOneAtATime_Two_StartsTwo_AndAThirdWaits()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        // runAnyway gives each its own run, so the count is what is tested.
        var one = await f.Svc.RunNowAsync(f.TeamId, "check", Ct, At(c.A), runAnyway: true);
        var two = await f.Svc.RunNowAsync(f.TeamId, "check", Ct, At(c.B), runAnyway: true);
        Assert.Equal(RequestKind.Started, one.Kind);
        Assert.Equal(RequestKind.Queued, two.Kind); // runsAtOnce 1: today's behaviour
        File.WriteAllText(c.Flag, "go");
        var r1 = await Over(f, one.RunId!.Value);
        var r2 = await Over(f, two.RunId!.Value);
        Assert.True(string.CompareOrdinal(r2.StartedAt, r1.EndedAt) >= 0);
        File.Delete(c.Flag);

        // Set where the task is set: only runsAtOnce changes, so Always allow stays.
        var def = (await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId }))["tasks"]!.AsArray()
            .Single(t => t!["def"]!["name"]!.GetValue<string>() == "check")!["def"]!.DeepClone().AsObject();
        def["runsAtOnce"] = 2;
        await Rpc(f, "tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def });
        var task = f.Svc.Store.Task(f.TeamId, "check")!;
        Assert.Equal(2, task.Def.RunsAtOnce);
        Assert.Equal("always", await f.Svc.ApprovalStateAsync(task, Ct));
        var listed = (await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId }))["tasks"]!.AsArray().Single(t => t!["def"]!["name"]!.GetValue<string>() == "check")!;
        Assert.Equal(2, listed["runsAtOnce"]!.GetValue<int>());
        Assert.Equal(2, listed["def"]!["runsAtOnce"]!.GetValue<int>());

        var a = await f.Svc.RunNowAsync(f.TeamId, "check", Ct, At(c.A), runAnyway: true);
        var b = await f.Svc.RunNowAsync(f.TeamId, "check", Ct, At(c.B), runAnyway: true);
        var third = await f.Svc.RunNowAsync(f.TeamId, "check", Ct, At(c.Side), runAnyway: true);
        var otherTask = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        Assert.Equal(RequestKind.Started, a.Kind);
        Assert.Equal(RequestKind.Started, b.Kind); // two of one task at once, on the same checkout
        Assert.Equal(RequestKind.Queued, third.Kind);
        Assert.Equal(RequestKind.Queued, otherTask.Kind); // another task still waits for the checkout
        Assert.Equal([a.RunId!.Value, b.RunId!.Value], f.Svc.Store.RunningRunIds(task.Id));
        listed = (await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId }))["tasks"]!.AsArray().Single(t => t!["def"]!["name"]!.GetValue<string>() == "check")!;
        Assert.Equal([a.RunId.Value, b.RunId.Value], listed["runningRunIds"]!.AsArray().Select(x => x!.GetValue<long>()));

        File.WriteAllText(c.Flag, "go");
        foreach (var r in new[] { a, b, third, otherTask }) Assert.Equal(0, (await Over(f, r.RunId!.Value)).ExitCode);
        Assert.True(string.CompareOrdinal(Run(f, third.RunId!.Value).StartedAt, Run(f, a.RunId.Value).EndedAt) >= 0
            || string.CompareOrdinal(Run(f, third.RunId.Value).StartedAt, Run(f, b.RunId.Value).EndedAt) >= 0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(17)]
    [InlineData(int.MaxValue)]
    public async Task RunsAtOnce_OutsideOneToSixteen_IsRefused(int value)
    {
        using var f = new TaskFixture();
        await SetUpAsync(f);
        var def = (await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId }))["tasks"]!.AsArray()
            .Single(t => t!["def"]!["name"]!.GetValue<string>() == "check")!["def"]!.DeepClone().AsObject();
        def["runsAtOnce"] = value;
        var e = await Assert.ThrowsAsync<Ipc.RpcException>(() => Rpc(f, "tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def.DeepClone() }));
        Assert.Contains("runs at once is a whole number from 1 to 16", e.Message);
        def["runsAtOnce"] = 2.5;
        e = await Assert.ThrowsAsync<Ipc.RpcException>(() => Rpc(f, "tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def.DeepClone() }));
        Assert.Contains("runs at once is a whole number from 1 to 16", e.Message);
        Assert.Equal(1, f.Svc.Store.Task(f.TeamId, "check")!.Def.RunsAtOnce);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(16)]
    public async Task RunsAtOnce_NineToSixteen_IsSavedAndReadBack(int value)
    {
        using var f = new TaskFixture();
        await SetUpAsync(f);
        var def = (await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId }))["tasks"]!.AsArray()
            .Single(t => t!["def"]!["name"]!.GetValue<string>() == "check")!["def"]!.DeepClone().AsObject();
        def["runsAtOnce"] = value;
        await Rpc(f, "tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def });
        Assert.Equal(value, f.Svc.Store.Task(f.TeamId, "check")!.Def.RunsAtOnce);
        var listed = (await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId }))["tasks"]!.AsArray().Single(t => t!["def"]!["name"]!.GetValue<string>() == "check")!;
        Assert.Equal(value, listed["runsAtOnce"]!.GetValue<int>());
    }

    [Fact]
    public async Task ChangingMoreThanRunsAtOnce_StillAsksAgain()
    {
        using var f = new TaskFixture();
        await SetUpAsync(f);
        var task = f.Svc.Store.Task(f.TeamId, "check")!;
        await f.Svc.SaveAsync(f.TeamId, task.Def with { RunsAtOnce = 3, TimeoutSeconds = 61 }, Ct);
        Assert.Equal("asks", await f.Svc.ApprovalStateAsync(f.Svc.Store.Task(f.TeamId, "check")!, Ct));
    }
}
