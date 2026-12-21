extern alias yawble;

using System.Text.Json.Nodes;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Companion;
using Xunit;
using Y = yawble::Yawble.Companion;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// The test-runs verb and the host_task_passed_runs tool behind it, on a temp repository and stand-in programs: the answer is the
/// one the app writes into YAWBLE_PASSED_RUNS (same method, same hash), a "none" entry says why, and the verb prints only the array.
/// </summary>
[Trait("Speed", "Slow")]
public class HostPassedRunsCliTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _home = Directory.CreateTempSubdirectory("yawble-passed-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static TaskFixture Fixture()
    {
        var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        f.Write("scripts/release.task", "print passed=[${YAWBLE_PASSED_RUNS}]");
        f.Write("scripts/fail.task", "exit 3");
        f.Commit("release and failing scripts");
        return f;
    }

    private static string Head(TaskFixture f) => f.G("rev-parse", "HEAD").Trim();

    private static async Task<JsonArray> AskAsync(TaskFixture f, string program, string commit)
    {
        var tool = new ConciergeHostTasks(new HostTaskRpc(f.Svc, _ => ["main"]));
        var text = await tool.PassedRunsAsync(f.TeamId, new JsonObject { ["team"] = "Alpha", ["program"] = program, ["commit"] = commit }, Ct);
        Assert.DoesNotContain('\n', text); // compact: one line a script reads
        return JsonNode.Parse(text)!.AsArray();
    }

    private static string Tag(TaskFixture f, TaskRunRow run)
    {
        var shown = f.Svc.ShownRun(f.TeamId, run.Id);
        return shown.Contains('T') ? shown : "T" + shown;
    }

    private static async Task<TaskRunRow> RunAsync(TaskFixture f, string name) => await f.Finish(await f.Svc.RunNowAsync(f.TeamId, name, Ct));

    [Fact]
    public async Task APassOnTheSameInputs_IsFound_WithTheShapeTheFileHas()
    {
        using var f = Fixture();
        await f.SaveAsync(f.Def("suite"));
        var suite = await RunAsync(f, "suite");

        var rows = await AskAsync(f, "suite", "HEAD");

        var row = Assert.Single(rows)!;
        Assert.Equal(["program", "commit", "run", "inputHash", "result"], row.AsObject().Select(kv => kv.Key));
        Assert.Equal("suite", row["program"]!.GetValue<string>());
        Assert.Equal(Head(f), row["commit"]!.GetValue<string>());
        Assert.Equal(Tag(f, suite), row["run"]!.GetValue<string>());
        Assert.Equal("passed", row["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task OnlyAFailedRun_GivesNone_WithWhyAndLast()
    {
        using var f = Fixture();
        await f.SaveAsync(f.Def("bad", script: "scripts/fail.task"));
        var bad = await RunAsync(f, "bad");
        Assert.Equal(RunResults.Failed, bad.Result);

        var row = Assert.Single(await AskAsync(f, "bad", "HEAD"))!;

        Assert.Equal(["program", "commit", "inputHash", "result", "why", "last"], row.AsObject().Select(kv => kv.Key));
        Assert.Equal("none", row["result"]!.GetValue<string>());
        Assert.Equal("last run failed", row["why"]!.GetValue<string>());
        Assert.Equal(Head(f), row["commit"]!.GetValue<string>()); // a ref is answered as the full sha
        Assert.Equal(bad.InputHash, row["inputHash"]!.GetValue<string>());
        var last = row["last"]!.AsObject();
        Assert.Equal(["run", "commit", "inputHash", "result"], last.Select(kv => kv.Key));
        Assert.Equal(Tag(f, bad), last["run"]!.GetValue<string>());
        Assert.Equal("failed", last["result"]!.GetValue<string>());
        Assert.Equal(bad.InputHash, last["inputHash"]!.GetValue<string>());
    }

    [Fact]
    public async Task NoRunAtAll_AndARunOnOtherInputs_GiveTheirOwnWhy()
    {
        using var f = Fixture();
        await f.SaveAsync(f.Def("suite"));

        var none = Assert.Single(await AskAsync(f, "suite", Head(f)))!;
        Assert.Equal("none", none["result"]!.GetValue<string>());
        Assert.Equal("no run recorded", none["why"]!.GetValue<string>());
        Assert.Null(none["last"]);
        Assert.False(string.IsNullOrEmpty(none["inputHash"]!.GetValue<string>()));

        var suite = await RunAsync(f, "suite");
        f.Write("other.txt", "changed after the pass");
        f.Commit("a change");
        var differ = Assert.Single(await AskAsync(f, "suite", "HEAD"))!;
        Assert.Equal("none", differ["result"]!.GetValue<string>());
        Assert.Equal("inputs differ", differ["why"]!.GetValue<string>());
        Assert.Equal(Tag(f, suite), differ["last"]!["run"]!.GetValue<string>());
        Assert.Equal("passed", differ["last"]!["result"]!.GetValue<string>());
        Assert.NotEqual(suite.InputHash, differ["inputHash"]!.GetValue<string>());
    }

    [Fact]
    public async Task AReusedRow_IsNotANewPass_ItsOriginalIs()
    {
        using var f = Fixture();
        var task = await f.SaveAsync(f.Def("suite"));
        var original = await RunAsync(f, "suite");
        var reusedId = f.Svc.Store.InsertReused(task, original, "someone", null, null, null);
        Assert.NotEqual(original.Id, reusedId);

        var row = Assert.Single(await AskAsync(f, "suite", "HEAD"))!;

        Assert.Equal("passed", row["result"]!.GetValue<string>());
        Assert.Equal(Tag(f, original), row["run"]!.GetValue<string>());
    }

    [Fact]
    public async Task OnlyTheNamedPrograms_AreAnswered_InTheOrderAsked()
    {
        using var f = Fixture();
        await f.SaveAsync(f.Def("suite"));
        await f.SaveAsync(f.Def("e2e"));
        await RunAsync(f, "suite");
        await RunAsync(f, "e2e");

        Assert.Equal(["suite"], (await AskAsync(f, "suite", "HEAD")).Select(r => r!["program"]!.GetValue<string>()));
        Assert.Equal(["e2e", "suite"], (await AskAsync(f, "e2e,suite", "HEAD")).Select(r => r!["program"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AnUnknownProgram_OrCommit_IsRefusedInOneLine()
    {
        using var f = Fixture();
        await f.SaveAsync(f.Def("suite"));

        var program = await Assert.ThrowsAsync<ArgumentException>(() => AskAsync(f, "nope", "HEAD"));
        Assert.Contains("unknown program 'nope'", program.Message);
        Assert.DoesNotContain('\n', program.Message);
        var commit = await Assert.ThrowsAsync<ArgumentException>(() => AskAsync(f, "suite", "0123456789abcdef0123456789abcdef01234567"));
        Assert.Contains("unknown commit", commit.Message);
        Assert.DoesNotContain('\n', commit.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => AskAsync(f, "suite", "no-such-ref"));
        await Assert.ThrowsAsync<ArgumentException>(() => AskAsync(f, "", "HEAD"));
    }

    [Fact]
    public async Task TheHash_IsTheOneAHostRunRecords_AndTheOneInTheFile()
    {
        using var f = Fixture();
        await f.SaveAsync(f.Def("suite"));
        await f.SaveAsync(f.Def("release", script: "scripts/release.task") with { ReusePassedOf = ["suite"] });
        var suite = await RunAsync(f, "suite");

        var viaTool = Assert.Single(await AskAsync(f, "suite", Head(f)))!;
        var release = await RunAsync(f, "release");
        var log = File.ReadAllText(release.LogPath!);
        var start = log.IndexOf("passed=[", StringComparison.Ordinal) + "passed=[".Length;
        var viaFile = Assert.Single(JsonNode.Parse(File.ReadAllText(log[start..log.IndexOf(']', start)].Trim()))!.AsArray())!;

        Assert.Equal(suite.InputHash, viaTool["inputHash"]!.GetValue<string>());
        Assert.Equal(suite.InputHash, viaFile["inputHash"]!.GetValue<string>());
        Assert.Equal(viaFile.ToJsonString(), viaTool.ToJsonString());

        // the same for a program with no pass: the "none" entry's hash is what a run there would record
        f.Write("other.txt", "changed");
        f.Commit("a change");
        var none = Assert.Single(await AskAsync(f, "suite", "HEAD"))!;
        var again = await RunAsync(f, "suite");
        Assert.Equal(again.InputHash, none["inputHash"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheFile_GetsNoneEntries_ForProgramsWithoutAPass()
    {
        using var f = Fixture();
        await f.SaveAsync(f.Def("bad", script: "scripts/fail.task"));
        await f.SaveAsync(f.Def("suite"));
        await f.SaveAsync(f.Def("release", script: "scripts/release.task") with { ReusePassedOf = ["bad", "suite", "never-saved"] });
        var bad = await RunAsync(f, "bad");

        var release = await RunAsync(f, "release");
        var log = File.ReadAllText(release.LogPath!);
        var start = log.IndexOf("passed=[", StringComparison.Ordinal) + "passed=[".Length;
        var rows = JsonNode.Parse(File.ReadAllText(log[start..log.IndexOf(']', start)].Trim()))!.AsArray();

        Assert.Equal(["bad", "suite"], rows.Select(r => r!["program"]!.GetValue<string>())); // an unknown program is left out
        Assert.All(rows, r => Assert.Equal("none", r!["result"]!.GetValue<string>()));
        Assert.Equal("last run failed", rows[0]!["why"]!.GetValue<string>());
        Assert.Equal(Tag(f, bad), rows[0]!["last"]!["run"]!.GetValue<string>());
        Assert.Equal(release.TestedCommit, rows[0]!["commit"]!.GetValue<string>());
        Assert.Equal("no run recorded", rows[1]!["why"]!.GetValue<string>());
        Assert.Null(rows[1]!["last"]);
    }

    [Fact]
    public void TheToolIsOffered_ToTheConcierge_AndToAReadOnlyCompanion()
    {
        Assert.Contains(ConciergeHostTasks.PassedRunsTool, ConciergeHostTasks.Names);
        Assert.Equal(CompanionLevel.Read, CompanionTools.LevelOf(ConciergeHostTasks.PassedRunsTool, new JsonObject()));
        var def = Assert.Single(ConciergeHostTasks.Tools(), d => d["name"]!.GetValue<string>() == ConciergeHostTasks.PassedRunsTool);
        Assert.Equal(["team", "program", "commit"], def["inputSchema"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains(CompanionTools.Definitions(CompanionLevel.Read).OfType<JsonObject>(), d => d["name"]!.GetValue<string>() == ConciergeHostTasks.PassedRunsTool);
    }

    // ------------------------------------------------------------------ the verb

    [Fact]
    public void TheVerb_MapsToTheTool_AndRefusesIncompleteUsage()
    {
        Assert.True(Y.Commands.TryMap(["test-runs", "--team", "alpha", "--program", "suite,e2e", "--commit", "abc1234", "--passed", "--json"], out var tool, out var args, out var error), error);
        Assert.Equal("host_task_passed_runs", tool);
        Assert.Equal("alpha", args["team"]!.GetValue<string>());
        Assert.Equal("suite,e2e", args["program"]!.GetValue<string>());
        Assert.Equal("abc1234", args["commit"]!.GetValue<string>());
        Assert.Equal(3, args.Count);

        foreach (var bad in new[]
                 {
                     "test-runs", "test-runs --team alpha --program suite --commit abc --json", "test-runs --program suite --commit abc --passed",
                     "test-runs --team alpha --commit abc --passed", "test-runs --team alpha --program suite --passed", "test-runs --team alpha --program suite --commit abc --passed extra",
                     "test-runs --team alpha --program a --program b --commit abc --passed",
                 })
        {
            Assert.False(Y.Commands.TryMap(bad.Split(' '), out _, out _, out var why), bad);
            Assert.False(string.IsNullOrWhiteSpace(why), bad);
        }
    }

    private async Task<(int Exit, string Out, string Err)> VerbAsync(FakeConnector fake, params string[] args)
    {
        new Y.KeyFiles(_home).Save("cc", "key" + new string('k', 40));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Y.Cli.RunAsync(args, n => n == ControlDiscovery.HomeVariable ? _home : null, new StringReader(""), TextWriter.Synchronized(stdout), TextWriter.Synchronized(stderr), fake, Ct)
            .WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task TheVerb_PrintsOnlyTheArray_EvenWithJson()
    {
        const string array = """[{"program":"suite","commit":"abc","run":"T1","inputHash":"h","result":"passed"}]""";
        var fake = new FakeConnector { Handle = (m, _, _) => m == CompanionProtocol.Call ? FakeConnector.Result(array) : null };

        var run = await VerbAsync(fake, "test-runs", "--team", "alpha", "--program", "suite", "--commit", "abc1234", "--passed", "--json");

        Assert.Equal(Y.ExitCodes.Ok, run.Exit);
        Assert.Equal(array, run.Out.TrimEnd());
        Assert.Equal("", run.Err);
        Assert.Equal("host_task_passed_runs", fake.Calls[^1].P!["tool"]!.GetValue<string>());
        Assert.Equal("suite", fake.Calls[^1].P!["args"]!["program"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheVerb_ExitsNonZero_WithOneLineOnStderr_WhenItCouldNotAnswer()
    {
        var refused = new FakeConnector { Handle = (m, _, _) => m == CompanionProtocol.Call ? FakeConnector.Result("unknown program 'nope'", isError: true) : null };
        var run = await VerbAsync(refused, "test-runs", "--team", "alpha", "--program", "nope", "--commit", "abc1234", "--passed", "--json");
        Assert.NotEqual(Y.ExitCodes.Ok, run.Exit);
        Assert.Equal("", run.Out);
        Assert.Equal("unknown program 'nope'", run.Err.TrimEnd());

        var down = await VerbAsync(new FakeConnector { NotRunning = true }, "test-runs", "--team", "alpha", "--program", "suite", "--commit", "abc1234", "--passed");
        Assert.Equal(Y.ExitCodes.NotRunning, down.Exit);
        Assert.Equal("", down.Out);
        Assert.Single(down.Err.TrimEnd().Split('\n'));
    }
}
