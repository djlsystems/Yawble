using System.Text.Json.Nodes;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>The record every ended host run leaves, and the reuse of a run that passed on identical inputs (stand-in programs only).</summary>
[Trait("Speed", "Slow")]
public class HostRunRecordTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<TaskRunRow> RunOnce(TaskFixture f, string name)
    {
        var r = await f.Svc.RunNowAsync(f.TeamId, name, Ct);
        return await f.Finish(r);
    }

    /// <summary>The first request is allowed always, so the next ones start (or are reused) without asking.</summary>
    private static async Task<TaskRunRow> RunAllowed(TaskFixture f, string name)
    {
        var ask = await f.Request(name);
        Assert.Equal(RequestKind.Asked, ask.Kind);
        return await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
    }

    /// <summary>The shared fixture turns reuse off for the approval tests; these tests are about it.</summary>
    private static TaskFixture Reusing()
    {
        var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        return f;
    }

    private static string Head(TaskFixture f) => f.G("rev-parse", "HEAD").Trim();

    [Fact]
    public async Task APassedRun_LeavesARecord_WithItsInputHashCommitAndDuration()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def());
        var run = await RunOnce(f, "build");

        Assert.Equal(RunResults.Passed, run.Result);
        Assert.Matches("^[0-9a-f]{64}$", run.InputHash);
        Assert.Equal(Head(f), run.TestedCommit);
        Assert.NotNull(run.DurationMs);
        Assert.Null(run.TestsPassed);
        Assert.Null(run.FailingTests);
        Assert.Equal(run.Id, f.Svc.Store.PassedRun(f.TeamId, "build", run.InputHash!)!.Id);
        Assert.Equal(RunResults.Passed, HostTaskRpc.RunJson(run)["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task AFailedRun_IsRecordedFailed_AndNeverFoundAsAPass()
    {
        using var f = Reusing();
        f.Write("scripts/fail.task", "exit 3");
        f.Commit("failing script");
        await f.SaveAsync(f.Def("bad", script: "scripts/fail.task"));
        var run = await RunOnce(f, "bad");

        Assert.Equal(3, run.ExitCode);
        Assert.Equal(RunResults.Failed, run.Result);
        Assert.NotNull(run.InputHash);
        Assert.Null(f.Svc.Store.PassedRun(f.TeamId, "bad", run.InputHash!));
    }

    [Fact]
    public async Task AStoppedRun_IsRecordedStopped_AndNeverFoundAsAPass()
    {
        using var f = Reusing();
        f.Write("scripts/long.task", "wait 30");
        f.Commit("waits");
        await f.SaveAsync(f.Def("long", script: "scripts/long.task"));
        var started = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        var (stopped, _) = await f.Svc.StopAsync(started.RunId!.Value);
        Assert.True(stopped);
        var run = await f.Finish(started);

        Assert.Equal("stopped", run.State);
        Assert.Equal(RunResults.Stopped, run.Result);
        Assert.Null(f.Svc.Store.PassedRun(f.TeamId, "long", run.InputHash!));
    }

    [Fact]
    public async Task ARunRefusedBeforeItStarted_HasNoResult()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def());
        var id = f.Svc.Store.InsertRun(f.Svc.Store.Task(f.TeamId, "build")!, f.Repo, null, null, Head(f), "d", "f", "prog", null, null);
        f.Svc.Store.FinishRun(id, "refused", null, false, null, 0, false, null, null, null, null, notRunReason: "moved");

        var row = f.Svc.Store.Run(id)!;
        Assert.Null(row.Result);
        Assert.Null(row.DurationMs);
        Assert.DoesNotContain(f.Svc.Store.RunRecords(new RunRecordFilter()), r => r.Id == id);
    }

    [Fact]
    public async Task AnotherRequestForAPassedProgram_IsAnsweredByTheEarlierRun_AndStartsNothing()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def());
        var first = await RunAllowed(f, "build");
        var runsBefore = f.Svc.Store.RecentRuns(f.TeamId, 50).Count;

        var again = await f.Request();
        Assert.Equal(RequestKind.Reused, again.Kind);
        Assert.StartsWith($"reused: passed on {TaskPinning.Short(Head(f))} in run ", again.Text);
        Assert.Contains(", inputs identical", again.Text);
        Assert.Equal(first.Id, again.RunId);
        var rows = f.Svc.Store.RecentRuns(f.TeamId, 50);
        Assert.Equal(runsBefore + 1, rows.Count);
        Assert.True(rows[0].Reused);
        Assert.Equal(first.Id, rows[0].ReusedFrom);
        Assert.Null(f.Svc.Store.PendingAsk(first.TaskId!.Value));
    }

    [Fact]
    public async Task RunAnyway_StartsARealRun_EvenWhenAPassedRunMatches()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def());
        var first = await RunAllowed(f, "build");

        var anyway = await f.Svc.RequestAsync(f.TeamId, "build", "again", "Alpha/Ada", 1, 7, Ct, runAnyway: true);
        Assert.Equal(RequestKind.Started, anyway.Kind);
        var second = await f.Finish(anyway);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.InputHash, second.InputHash);
        Assert.Equal(RunResults.Passed, second.Result);
    }

    [Fact]
    public async Task AFailedRecord_AnswersTheRequest_AndOnlyRunAnywayRunsAgain()
    {
        using var f = Reusing();
        f.Write("scripts/fail.task", "print ::yawble failure A.bad\nexit 3");
        f.Commit("failing script");
        await f.SaveAsync(f.Def("bad", script: "scripts/fail.task"));
        var first = await RunAllowed(f, "bad");
        Assert.Equal(RunResults.Failed, first.Result);

        var again = await f.Request("bad");
        Assert.Equal(RequestKind.Reused, again.Kind);
        Assert.Equal(first.Id, again.RunId);
        Assert.Contains("already failed on", again.Text);
        Assert.Contains("runAnyway", again.Text);

        var anyway = await f.Svc.RequestAsync(f.TeamId, "bad", "again", "Alpha/Ada", 1, 7, Ct, runAnyway: true);
        Assert.Equal(RequestKind.Started, anyway.Kind);
        Assert.NotEqual(first.Id, anyway.RunId);
        await f.Finish(anyway);
    }

    /// <summary>A program "t" that runs <paramref name="script"/>, and its first run, allowed always.</summary>
    private static async Task<TaskRunRow> FirstRunOf(TaskFixture f, string script)
    {
        f.Write("scripts/t.task", script);
        f.Commit("script");
        await f.SaveAsync(f.Def("t", script: "scripts/t.task"));
        return await RunAllowed(f, "t");
    }

    [Theory]
    [InlineData("exit 1")] // no counts at all: a fetch or a server that was not there
    [InlineData("print ::yawble result failed\nexit 1")]
    [InlineData("print ::yawble result failed 0 passed, 0 failed, 0 skipped\nexit 1")]
    [InlineData("print ::yawble result failed 0 passed, 0 failed, 3 skipped\nexit 1")]
    public async Task AFailureThatTestedNothing_IsNotReused_TheSameRequestRuns(string script)
    {
        using var f = Reusing();
        var first = await FirstRunOf(f, script);
        Assert.Equal(RunResults.Failed, first.Result);

        var again = await f.Request("t");
        Assert.Equal(RequestKind.Started, again.Kind);
        var second = await f.Finish(again);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.InputHash, second.InputHash);
    }

    [Theory]
    [InlineData("print ::yawble failure A.bad\nprint ::yawble result failed 8 passed, 1 failed, 0 skipped\nexit 1", "already failed on")]
    [InlineData("print ::yawble result failed 0 passed, 2 failed\nexit 1", "already failed on")]
    [InlineData("print ::yawble failure A.bad\nexit 1", "already failed on")] // failing names only, no counts
    [InlineData("exit 0", "reused: passed on")] // a pass needs no counts
    public async Task AFailureThatReportedTests_AndAPassWithoutCounts_AreReused(string script, string text)
    {
        using var f = Reusing();
        var first = await FirstRunOf(f, script);

        var again = await f.Request("t");
        Assert.Equal(RequestKind.Reused, again.Kind);
        Assert.Equal(first.Id, again.RunId);
        Assert.Contains(text, again.Text);
    }

    [Fact]
    public async Task AnOlderPass_ThenAFailureThatTestedNothing_TheSameRequestRuns()
    {
        using var f = Reusing();
        // The exit code comes from a variable the program is given, which is not part of the inputs: "0" passes, "01" fails.
        var variable = "REUSE_CODE_" + Guid.NewGuid().ToString("N");
        f.Write("scripts/t.task", "exit 0${" + variable + "}");
        f.Commit("script");
        await f.SaveAsync(f.Def("t", script: "scripts/t.task", env: [variable]));
        var passed = await RunAllowed(f, "t");
        Assert.Equal(RunResults.Passed, passed.Result);
        try
        {
            Environment.SetEnvironmentVariable(variable, "1");
            var anyway = await f.Svc.RequestAsync(f.TeamId, "t", "again", "Alpha/Ada", 1, 7, Ct, runAnyway: true);
            var failed = await f.Finish(anyway);
            Assert.Equal((RunResults.Failed, passed.InputHash), (failed.Result, failed.InputHash));

            var again = await f.Request("t");
            Assert.Equal(RequestKind.Started, again.Kind); // not answered by the older pass either
            await f.Finish(again);
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    /// <summary>An identical request reads the record as soon as it has a result, so its counts must be there by then.</summary>
    [Fact]
    public async Task ARunHasItsCounts_AsSoonAsItHasAResult()
    {
        using var f = Reusing();
        var seen = new List<(int?, string?)>();
        f.Svc.Store.RunsChanged += () =>
        {
            foreach (var r in f.Svc.Store.RunRecords(new RunRecordFilter(Program: "t"))) seen.Add((r.TestsFailed, r.FailingTests));
        };
        await FirstRunOf(f, "print ::yawble failure A.bad\nprint ::yawble result failed 8 passed, 1 failed\nexit 1");

        Assert.NotEmpty(seen);
        Assert.All(seen, s => Assert.Equal((1, "[\"A.bad\"]"), (s.Item1, s.Item2)));
    }

    [Fact]
    public async Task AChangeInsideTheInputs_RunsAgain_AChangeOutsideThemIsReused()
    {
        using var f = Reusing();
        f.Write("watched/a.txt", "one");
        f.Commit("watched file");
        await f.SaveAsync(f.Def() with { Inputs = ["watched/**", "!**/*.md"] });
        var first = await RunAllowed(f, "build");

        f.Write("other.txt", "changed outside the inputs");
        f.Write("watched/notes.md", "excluded");
        f.Commit("outside");
        var reused = await f.Request();
        Assert.Equal(RequestKind.Reused, reused.Kind);
        Assert.Equal(first.Id, reused.RunId);

        f.Write("watched/a.txt", "two");
        f.Commit("inside");
        var runs = await f.Request();
        Assert.Equal(RequestKind.Started, runs.Kind);
        var second = await f.Finish(runs);
        Assert.NotEqual(first.InputHash, second.InputHash);
        Assert.Equal(Head(f), second.TestedCommit);
    }

    [Fact]
    public async Task ReuseNeedsTheSameTeam_AndACallerThatNeedsTheRunCanTurnItOff()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def());
        var first = await RunAllowed(f, "build");

        Assert.Null(f.Svc.Store.PassedRun(f.TeamId + 1, "build", first.InputHash!));
        var needed = await f.Svc.RequestAsync(f.TeamId, "build", "need the output", "Alpha/Ada", 1, 7, Ct, reuse: false);
        Assert.Equal(RequestKind.Started, needed.Kind);
        await f.Finish(needed);
    }

    [Fact]
    public async Task RunRecords_FilterByProgramTeamDeliverableCommitInputHashResultAndSince()
    {
        using var f = Reusing();
        f.Write("scripts/fail.task", "exit 3");
        f.Commit("failing script");
        await f.SaveAsync(f.Def());
        await f.SaveAsync(f.Def("bad", script: "scripts/fail.task"));
        var ok = await RunAllowed(f, "build");
        var bad = await RunOnce(f, "bad");
        var store = f.Svc.Store;

        Assert.Equal([bad.Id, ok.Id], store.RunRecords(new RunRecordFilter(TeamId: f.TeamId)).Select(r => r.Id));
        Assert.Equal([ok.Id], store.RunRecords(new RunRecordFilter(Program: "build")).Select(r => r.Id));
        Assert.Equal([bad.Id], store.RunRecords(new RunRecordFilter(Result: RunResults.Failed)).Select(r => r.Id));
        Assert.Equal([ok.Id], store.RunRecords(new RunRecordFilter(InputHash: ok.InputHash)).Select(r => r.Id));
        Assert.Equal(2, store.RunRecords(new RunRecordFilter(Commit: Head(f)[..7])).Count);
        Assert.Empty(store.RunRecords(new RunRecordFilter(Commit: "0000000")));
        Assert.Equal([ok.Id], store.RunRecords(new RunRecordFilter(Deliverable: 1)).Select(r => r.Id));
        Assert.Empty(store.RunRecords(new RunRecordFilter(TeamId: f.TeamId + 1)));
        Assert.Equal(2, store.RunRecords(new RunRecordFilter(Since: DateTimeOffset.UtcNow.AddHours(-1))).Count);
        Assert.Empty(store.RunRecords(new RunRecordFilter(Since: DateTimeOffset.UtcNow.AddHours(1))));
    }

    [Fact]
    public async Task TestResultsFilledInLater_ShowOnTheRecordAndTheWire()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def());
        var run = await RunOnce(f, "build");
        f.Svc.Store.SetTestResults(run.Id, 10, 2, ["A.One", "B.Two"]);

        var row = f.Svc.Store.Run(run.Id)!;
        Assert.Equal((10, 2), (row.TestsPassed, row.TestsFailed));
        var wire = HostTaskRpc.RunJson(row);
        Assert.Equal(["A.One", "B.Two"], wire["failingTests"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(10, wire["testsPassed"]!.GetValue<int>());
    }

    [Fact]
    public void ProgramRequest_CarriesInputs_AndRefusesABadGlob()
    {
        var args = new JsonObject
        {
            ["program"] = "dotnet", ["reason"] = "test", ["args"] = new JsonArray("test"), ["inputs"] = new JsonArray("core/src/**", "!**/*.md"),
        };
        Assert.Equal(["core/src/**", "!**/*.md"], HostTaskRpc.ReadRequest(args, "program_request").Inputs);
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateInputs(["../up/**"]));
    }
}
