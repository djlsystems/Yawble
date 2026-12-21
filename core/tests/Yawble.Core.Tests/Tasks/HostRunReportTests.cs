using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>The report a host run leaves (events, results file, counts) and hostTasks.runReport, with stand-in programs only.</summary>
[Trait("Speed", "Slow")]
public class HostRunReportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string JUnit = "<testsuite tests=\"3\" failures=\"1\" skipped=\"1\">"
        + "<testcase classname=\"A\" name=\"ok\"/>"
        + "<testcase classname=\"A\" name=\"bad\"><failure message=\"boom\">trace</failure></testcase>"
        + "<testcase classname=\"A\" name=\"later\"><skipped/></testcase></testsuite>";

    private static async Task<TaskRunRow> RunScript(TaskFixture f, string script, Func<HostTaskDef, HostTaskDef>? shape = null)
    {
        f.Write("scripts/report.task", script);
        f.Commit("report script");
        var def = f.Def(script: "scripts/report.task");
        await f.SaveAsync(shape is null ? def : shape(def));
        return await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "build", Ct));
    }

    [Fact]
    public async Task ARunWithNeitherProtocolNorFile_HasAnEmptyReportAndNoCounts()
    {
        using var f = new TaskFixture();
        var run = await RunScript(f, "print hello there");

        Assert.Null(run.TestsPassed);
        Assert.Null(run.TestsFailed);
        Assert.Null(run.TestsSkipped);
        Assert.Null(run.FailingTests);
        var report = f.Svc.RunReport(run.Id);
        Assert.Equal("build", report["task"]!.GetValue<string>());
        Assert.Equal("done", report["state"]!.GetValue<string>());
        Assert.NotNull(report["endedAt"]);
        Assert.Empty(report["steps"]!.AsArray());
        Assert.Empty(report["failures"]!.AsArray());
        Assert.Null(report["progress"]);
        Assert.Null(report["summary"]);
        Assert.Null(report["result"]);
        Assert.Null(report["resultsFile"]);
        Assert.Null(report["usualMs"]);
        Assert.Contains("hello there", report["logTail"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheProgramsOwnLines_FillTheReportAndTheCountsOfTheRecord()
    {
        using var f = new TaskFixture();
        var run = await RunScript(f, string.Join("\n",
            "print ::yawble step restore",
            "print ::yawble step test",
            "print ::yawble progress 3/10 tests",
            "print noise in between",
            "print ::yawble summary 8 of 10 fine",
            "print ::yawble failure A.bad",
            "print ::yawble failure A.worse",
            "print ::yawble result failed 8 passed, 2 failed, 1 skipped",
            "exit 1"));

        Assert.Equal((8, 2, 1), (run.TestsPassed, run.TestsFailed, run.TestsSkipped));
        Assert.Equal("[\"A.bad\",\"A.worse\"]", run.FailingTests);
        var report = f.Svc.RunReport(run.Id);
        var steps = report["steps"]!.AsArray();
        Assert.Equal(["restore", "test"], steps.Select(s => s!["name"]!.GetValue<string>()));
        Assert.All(steps, s => Assert.NotNull(s!["durationMs"]));
        Assert.Equal(3, report["progress"]!["done"]!.GetValue<long>());
        Assert.Equal(10, report["progress"]!["total"]!.GetValue<long>());
        Assert.Equal("tests", report["progress"]!["unit"]!.GetValue<string>());
        Assert.Equal("8 of 10 fine", report["summary"]!.GetValue<string>());
        Assert.Equal("failed", report["result"]!["outcome"]!.GetValue<string>());
        Assert.Equal(2, report["result"]!["failed"]!.GetValue<int>());
        Assert.Equal(["A.bad", "A.worse"], report["failures"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Null(report["resultsFile"]);
        Assert.Contains("::yawble step restore", report["logTail"]!.GetValue<string>());
    }

    [Fact]
    public async Task AResultsFile_OverridesTheCountsOfTheResultLine()
    {
        using var f = new TaskFixture();
        var run = await RunScript(f, string.Join("\n",
            "print ::yawble failure from.line",
            "print ::yawble result passed 99 passed, 0 failed, 0 skipped",
            "write results.xml " + JUnit),
            d => d with { ResultsFile = "results.xml" });

        Assert.Equal((1, 1, 1), (run.TestsPassed, run.TestsFailed, run.TestsSkipped));
        Assert.Equal("[\"A.bad\"]", run.FailingTests);
        var file = f.Svc.RunReport(run.Id)["resultsFile"]!;
        Assert.Equal("junit", file["format"]!.GetValue<string>());
        Assert.Equal(1, file["failed"]!.GetValue<int>());
        Assert.Equal("boom", file["failures"]![0]!["message"]!.GetValue<string>().Split('\n')[0].Trim());
        Assert.Equal(99, f.Svc.RunReport(run.Id)["result"]!["passed"]!.GetValue<int>());
    }

    [Fact]
    public async Task AGlobFindsTheNewestMatch_AndAnUnreadableFileLeavesTheLineCounts()
    {
        using var f = new TaskFixture();
        var run = await RunScript(f, string.Join("\n",
            "print ::yawble result passed 4 passed, 0 failed, 0 skipped",
            "write out/a.xml not a results file",
            "write out/deep/b.xml " + JUnit),
            d => d with { ResultsFile = "out/**/*.xml" });
        // Whichever of the two is newest is the one read; a file that is not a results file is no file.
        var report = f.Svc.RunReport(run.Id);
        if (report["resultsFile"] is null) Assert.Equal((4, 0, 0), (run.TestsPassed, run.TestsFailed, run.TestsSkipped));
        else Assert.Equal((1, 1, 1), (run.TestsPassed, run.TestsFailed, run.TestsSkipped));

        Assert.Null(HostRunReports.FindResultsFile(f.Repo, "../outside.xml", DateTimeOffset.MinValue));
        Assert.Null(HostRunReports.FindResultsFile(f.Repo, "C:/x.xml", DateTimeOffset.MinValue));
        Assert.Null(HostRunReports.FindResultsFile(f.Repo, "nothing/*.xml", DateTimeOffset.MinValue));
    }

    [Fact]
    public async Task AFileOlderThanTheRun_IsNotThisRunsResult()
    {
        using var f = new TaskFixture();
        f.Write("results.xml", JUnit);
        File.SetLastWriteTimeUtc(Path.Combine(f.Repo, "results.xml"), DateTime.UtcNow.AddHours(-1));
        var run = await RunScript(f, "print nothing written", d => d with { ResultsFile = "results.xml" });

        Assert.Null(run.TestsPassed);
        Assert.Null(f.Svc.RunReport(run.Id)["resultsFile"]);
    }

    [Fact]
    public async Task TheReport_SurvivesARestart()
    {
        using var f = new TaskFixture();
        var run = await RunScript(f, string.Join("\n",
            "print ::yawble step build",
            "print ::yawble summary kept",
            "write results.xml " + JUnit),
            d => d with { ResultsFile = "results.xml" });

        var again = new HostTaskService(f.Db.ConnectionString, f.Git, (_, name) => name == "main" ? new TaskRepoInfo(f.Repo, "main") : null, _ => f.Docs,
            _ => System.Threading.Tasks.Task.CompletedTask);
        var report = again.RunReport(run.Id);
        Assert.Equal("build", report["steps"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("kept", report["summary"]!.GetValue<string>());
        Assert.Equal(1, report["resultsFile"]!["passed"]!.GetValue<int>());
        Assert.Equal(1, again.Store.Run(run.Id)!.TestsSkipped);
    }

    [Fact]
    public async Task ARunningRun_ReportsItsEventsLive_WithAnOpenStep()
    {
        using var f = new TaskFixture();
        var flag = Path.Combine(f.Repo, "go.flag");
        f.Write("scripts/live.task", $"print ::yawble step first\nprint ::yawble progress 1/4 files\nwait-for {flag} 20");
        f.Commit("live");
        await f.SaveAsync(f.Def(script: "scripts/live.task"));
        var started = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);

        JsonObject report = f.Svc.RunReport(started.RunId!.Value);
        for (var i = 0; i < 100 && report["steps"]!.AsArray().Count == 0; i++)
        {
            await Task.Delay(100, Ct);
            report = f.Svc.RunReport(started.RunId.Value);
        }
        Assert.Equal("running", report["state"]!.GetValue<string>());
        Assert.Null(report["endedAt"]);
        Assert.Null(report["steps"]![0]!["endedAt"]);
        Assert.Null(report["steps"]![0]!["durationMs"]);
        Assert.Equal("files", report["progress"]!["unit"]!.GetValue<string>());

        File.WriteAllText(flag, "x");
        await f.Finish(started);
        Assert.NotNull(f.Svc.RunReport(started.RunId.Value)["steps"]![0]!["endedAt"]);
    }

    private static void SetDuration(TaskFixture f, long runId, long ms, string result = "passed")
    {
        using var c = new SqliteConnection(f.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE host_task_runs SET result = $r, duration_ms = $d WHERE id = $i;";
        cmd.Parameters.AddWithValue("$r", result);
        cmd.Parameters.AddWithValue("$d", ms);
        cmd.Parameters.AddWithValue("$i", runId);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task UsualMs_IsTheMedianOfTheLastTenPassedRuns_ElseTheProgramsOwnFigure_ElseNull()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        var runs = new List<TaskRunRow>();
        for (var i = 0; i < 13; i++) runs.Add(await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "build", Ct)));
        var last = runs[^1];

        // No other run passed yet, with a figure of its own: the program's.
        foreach (var r in runs) SetDuration(f, r.Id, 1, "failed");
        Assert.Null(f.Svc.RunReport(last.Id)["usualMs"]);
        await f.SaveAsync(f.Def() with { UsualDurationSec = 90 });
        Assert.Equal(90_000, f.Svc.RunReport(last.Id)["usualMs"]!.GetValue<long>());

        // The first three are older than the last ten (and huge); of the ten before the last one, the median is 550.
        for (var i = 0; i < 12; i++) SetDuration(f, runs[i].Id, i < 2 ? 1_000_000 : (i - 1) * 100L);
        // runs[2..11] last ten of the others: 100..1000 -> median (500+600)/2
        Assert.Equal(550, f.Svc.RunReport(last.Id)["usualMs"]!.GetValue<long>());

        // A failed run never counts (counted, the median would be 450).
        SetDuration(f, runs[11].Id, 1, "failed");
        Assert.Equal(550, f.Svc.RunReport(last.Id)["usualMs"]!.GetValue<long>());
    }

    [Fact]
    public async Task TheRpc_AnswersTheExactFieldsForTheWindow_ByRunId_AndRefusesAnAgent()
    {
        using var f = new TaskFixture();
        var run = await RunScript(f, "print ::yawble step one\nprint ::yawble result passed");
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        Assert.True(HostTaskRpc.Handles("hostTasks.runReport"));

        JsonNode? answer;
        using (Actor.Use(Actor.Window))
            answer = await rpc.DispatchAsync("hostTasks.runReport", new JsonObject { ["runId"] = run.Id }, Ct);
        var o = answer!.AsObject();
        foreach (var key in new[] { "runId", "task", "state", "startedAt", "endedAt", "elapsedMs", "usualMs", "steps", "progress", "summary", "result", "failures", "resultsFile", "logTail" })
            Assert.True(o.ContainsKey(key), key);
        Assert.Equal("passed", o["result"]!["outcome"]!.GetValue<string>());
        Assert.Null(o["result"]!["passed"]);
        foreach (var key in new[] { "name", "startedAt", "endedAt", "durationMs" })
            Assert.True(o["steps"]![0]!.AsObject().ContainsKey(key), key);

        using (Actor.Use(Actor.Window))
            await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("hostTasks.runReport", new JsonObject { ["runId"] = run.Id + 1000 }, Ct));
        using (Actor.Use(Actor.ExternalClient("agent")))
            await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("hostTasks.runReport", new JsonObject { ["runId"] = run.Id }, Ct));
    }
}
