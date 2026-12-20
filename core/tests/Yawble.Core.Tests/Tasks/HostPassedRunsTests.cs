using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>A program that names programs it may skip (reusePassedOf): the field itself, and the file of earlier passes a run of it is given (stand-in programs only).</summary>
[Trait("Speed", "Slow")]
public class HostPassedRunsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string ReleaseScript = "scripts/release.task";

    private static TaskFixture Reusing()
    {
        var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = true;
        f.Write(ReleaseScript, "print passed=[${YAWBLE_PASSED_RUNS}]");
        f.Write("scripts/fail.task", "exit 3");
        f.Commit("release and failing scripts");
        return f;
    }

    private static HostTaskDef Release(TaskFixture f, params string[] skips) => f.Def("release", script: ReleaseScript) with { ReusePassedOf = skips };

    /// <summary>Runs <paramref name="name"/> and returns the file its YAWBLE_PASSED_RUNS named (null when the variable was empty) and its text.</summary>
    private static async Task<(string? Path, string? Text)> RunRelease(TaskFixture f, string name = "release")
    {
        var r = await f.Svc.RunNowAsync(f.TeamId, name, Ct);
        var run = await f.Finish(r);
        var log = File.ReadAllText(run.LogPath!);
        var start = log.IndexOf("passed=[", StringComparison.Ordinal) + "passed=[".Length;
        var path = log[start..log.IndexOf(']', start)].Trim();
        return path.Length == 0 ? (null, null) : (path, File.ReadAllText(path));
    }

    [Fact]
    public async Task ARunGetsTheMatchingPass_InAUtf8JsonFile_NamedByYawblePassedRuns()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def("suite"));
        await f.SaveAsync(Release(f, "suite"));
        var suite = await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "suite", Ct));
        Assert.Equal(RunResults.Passed, suite.Result);

        var (path, text) = await RunRelease(f);

        Assert.NotNull(path);
        Assert.True(Path.IsPathFullyQualified(path));
        Assert.False(File.ReadAllBytes(path).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        var rows = JsonNode.Parse(text!)!.AsArray();
        var row = Assert.Single(rows)!;
        Assert.Equal(["program", "commit", "run", "inputHash", "result"], row.AsObject().Select(kv => kv.Key));
        Assert.Equal("suite", row["program"]!.GetValue<string>());
        Assert.Equal(f.G("rev-parse", "HEAD").Trim(), row["commit"]!.GetValue<string>());
        Assert.StartsWith("T", row["run"]!.GetValue<string>().Split('-')[^1]);
        var shownRun = f.Svc.ShownRun(f.TeamId, suite.Id);
        Assert.Equal(shownRun.Contains('T') ? shownRun : "T" + shownRun, row["run"]!.GetValue<string>());
        Assert.Equal(suite.InputHash, row["inputHash"]!.GetValue<string>());
        Assert.Equal("passed", row["result"]!.GetValue<string>());
    }

    [Fact]
    public async Task AChangedInput_AfterThePass_GivesNoMatch_AndANoneEntry()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def("suite"));
        await f.SaveAsync(Release(f, "suite"));
        await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "suite", Ct));
        f.Write("other.txt", "changed after the pass");
        f.Commit("a change");

        var (_, text) = await RunRelease(f);

        var row = Assert.Single(JsonNode.Parse(text!)!.AsArray())!;
        Assert.Equal("none", row["result"]!.GetValue<string>());
        Assert.Equal("inputs differ", row["why"]!.GetValue<string>());
        Assert.Equal("suite", row["program"]!.GetValue<string>());
    }

    [Fact]
    public async Task AChangeOutsideTheSuitesInputs_DoesNotBreakTheMatch()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def("suite") with { Inputs = ["scripts/run.task"] });
        await f.SaveAsync(Release(f, "suite"));
        await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "suite", Ct));
        f.Write("other.txt", "outside the suite's inputs");
        f.Commit("an unrelated change");

        var (_, text) = await RunRelease(f);

        Assert.Single(JsonNode.Parse(text!)!.AsArray());
    }

    [Fact]
    public async Task NoPassAtAll_AFailedPass_OrAnUnknownProgram_GiveNoneEntries_AndTheRunStillStarts()
    {
        using var f = Reusing();
        await f.SaveAsync(f.Def("bad", script: "scripts/fail.task"));
        await f.SaveAsync(Release(f, "suite", "bad", "never-saved"));
        await f.SaveAsync(f.Def("suite"));
        await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "bad", Ct));

        var (path, text) = await RunRelease(f);

        Assert.NotNull(path);
        var rows = JsonNode.Parse(text!)!.AsArray();
        Assert.Equal(["suite", "bad"], rows.Select(r => r!["program"]!.GetValue<string>())); // never-saved is left out
        Assert.All(rows, r => Assert.Equal("none", r!["result"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AProgramWithoutTheField_GetsNoVariable()
    {
        using var f = Reusing();
        await f.SaveAsync(Release(f));

        var (path, _) = await RunRelease(f);

        Assert.Null(path);
    }

    [Fact]
    public async Task TheField_RoundTripsThroughTheStore_AndTheDefinitionJson_AndProgramRequest()
    {
        using var f = Reusing();
        await f.SaveAsync(Release(f, "suite", "e2e"));
        Assert.Equal(["suite", "e2e"], f.Svc.Store.Task(f.TeamId, "release")!.Def.ReusePassedOf);

        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var json = new JsonObject
        {
            ["name"] = "rel2", ["program"] = Release(f).Program, ["args"] = new JsonArray(Release(f).Args.Select(a => (JsonNode?)a).ToArray()),
            ["reusePassedOf"] = new JsonArray("suite"),
        };
        using (Actor.Use(Actor.Window))
        {
            await rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = json.DeepClone() }, Ct);
            var listed = (await rpc.DispatchAsync("tasks.list", new JsonObject { ["teamId"] = f.TeamId }, Ct))!["tasks"]!.AsArray()
                .Single(t => t!["def"]!["name"]!.GetValue<string>() == "rel2")!["def"]!;
            Assert.Equal(["suite"], listed["reusePassedOf"]!.AsArray().Select(n => n!.GetValue<string>()));

            json["reusePassedOf"] = new JsonArray("Bad Name");
            await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = json.DeepClone() }, Ct));
            json["reusePassedOf"] = "suite";
            await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = json.DeepClone() }, Ct));
        }

        var args = new JsonObject { ["program"] = "pwsh", ["reason"] = "test", ["args"] = new JsonArray("-File", "x.ps1"), ["reusePassedOf"] = new JsonArray("suite") };
        Assert.Equal(["suite"], HostTaskRpc.ReadRequest(args, "program_request").ReusePassedOf);
    }

    [Fact]
    public void TheField_IsValidatedLikeProgramNames()
    {
        HostTaskRules.ValidateReusePassedOf([], "release");
        HostTaskRules.ValidateReusePassedOf(["suite", "e2e.full", "a_b-c"], "release");
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateReusePassedOf(["Suite"], "release"));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateReusePassedOf([""], "release"));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateReusePassedOf(["a b"], "release"));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateReusePassedOf([new string('a', 41)], "release"));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateReusePassedOf(["release"], "release"));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateReusePassedOf(["suite", "suite"], "release"));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateReusePassedOf([.. Enumerable.Range(0, HostTaskRules.MaxReusePassedOf + 1).Select(i => "p" + i)], "release"));
    }
}
