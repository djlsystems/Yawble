using System.Text.Json.Nodes;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>The test_runs read tool: its filters, its team scoping and where it is offered (stand-in programs only).</summary>
[Trait("Speed", "Slow")]
public class TestRunsToolTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonArray Rows(string text) => JsonNode.Parse(text)!.AsArray();

    private static string[] Runs(JsonArray rows) => rows.Select(r => r!["task"]!.GetValue<string>()).ToArray();

    private static async Task<(TaskRunRow Ok, TaskRunRow Bad)> TwoRuns(TaskFixture f)
    {
        f.Write("scripts/fail.task", "exit 3");
        f.Commit("failing script");
        await f.SaveAsync(f.Def());
        await f.SaveAsync(f.Def("bad", script: "scripts/fail.task"));
        var ok = await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "build", Ct));
        var bad = await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "bad", Ct));
        return (ok, bad);
    }

    [Fact]
    public async Task Rows_AreRunJsonPlusTheShownRun_NewestFirst()
    {
        using var f = new TaskFixture();
        var (ok, bad) = await TwoRuns(f);

        var rows = Rows(HostTaskRpc.TestRuns(f.Svc, f.TeamId, new JsonObject()));
        Assert.Equal(["bad", "build"], Runs(rows));
        Assert.Equal(f.Svc.ShownRun(f.TeamId, bad.Id), rows[0]!["run"]!.GetValue<string>());
        Assert.Equal("failed", rows[0]!["result"]!.GetValue<string>());
        Assert.Equal(ok.InputHash, rows[1]!["inputHash"]!.GetValue<string>());
        Assert.Equal(HostTaskRpc.RunJson(ok)["commit"]!.GetValue<string>(), rows[1]!["commit"]!.GetValue<string>());
    }

    [Fact]
    public async Task Filters_NarrowByProgramResultCommitInputHashSinceAndLimit()
    {
        using var f = new TaskFixture();
        var (ok, _) = await TwoRuns(f);
        string Call(object args) => HostTaskRpc.TestRuns(f.Svc, f.TeamId, JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(args))!.AsObject());

        Assert.Equal(["build"], Runs(Rows(Call(new { program = "build" }))));
        Assert.Equal(["bad"], Runs(Rows(Call(new { result = "failed" }))));
        Assert.Equal(["build"], Runs(Rows(Call(new { inputHash = ok.InputHash }))));
        Assert.Equal(2, Rows(Call(new { commit = f.G("rev-parse", "HEAD").Trim()[..7] })).Count);
        Assert.Equal("No run record matches.", Call(new { commit = "0000000" }));
        Assert.Equal(2, Rows(Call(new { since = DateTimeOffset.UtcNow.AddHours(-1).ToString("O") })).Count);
        Assert.Equal("No run record matches.", Call(new { since = DateTimeOffset.UtcNow.AddHours(1).ToString("O") }));
        Assert.Single(Rows(Call(new { limit = 1 })));
    }

    [Fact]
    public async Task TheWindowsRpc_AnswersAnArrayOfRowsForATeam_AndRefusesAnAgent()
    {
        using var f = new TaskFixture();
        var (_, bad) = await TwoRuns(f);
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);

        using (Actor.Use(Actor.Window))
        {
            var rows = (await rpc.DispatchAsync("tasks.testRuns", new JsonObject { ["teamId"] = f.TeamId }, Ct))!.AsArray();
            Assert.Equal(["bad", "build"], Runs(rows));
            Assert.Equal(f.Svc.ShownRun(f.TeamId, bad.Id), rows[0]!["run"]!.GetValue<string>());
            Assert.True(rows[0]!.AsObject().ContainsKey("deliverable"));
            var failed = (await rpc.DispatchAsync("tasks.testRuns", new JsonObject { ["teamId"] = f.TeamId, ["result"] = "failed", ["limit"] = 1 }, Ct))!.AsArray();
            Assert.Equal(["bad"], Runs(failed));
            Assert.Empty((await rpc.DispatchAsync("tasks.testRuns", new JsonObject { ["teamId"] = f.TeamId + 1 }, Ct))!.AsArray());
            var ex = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.testRuns", new JsonObject { ["result"] = "green" }, Ct));
            Assert.Equal("bad_params", ex.Code);
        }
        using (Actor.Use(new Actor(Actor.Agent, null)))
            await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.testRuns", new JsonObject(), Ct));
    }

    [Fact]
    public async Task BadArguments_AreRefused()
    {
        using var f = new TaskFixture();
        await TwoRuns(f);
        Assert.Throws<ArgumentException>(() => HostTaskRpc.TestRuns(f.Svc, f.TeamId, new JsonObject { ["result"] = "green" }));
        Assert.Throws<ArgumentException>(() => HostTaskRpc.TestRuns(f.Svc, f.TeamId, new JsonObject { ["commit"] = "abc" }));
        Assert.Throws<ArgumentException>(() => HostTaskRpc.TestRuns(f.Svc, f.TeamId, new JsonObject { ["since"] = "yesterday-ish" }));
        Assert.Throws<ArgumentException>(() => HostTaskRpc.TestRuns(f.Svc, f.TeamId, new JsonObject { ["command"] = "x" }));
    }

    [Fact]
    public async Task ATeamReadsOnlyItsOwnRuns_AndTheConciergeCanNameATeamOrReadAll()
    {
        using var f = new TaskFixture();
        await TwoRuns(f);

        Assert.Equal("No run record matches.", HostTaskRpc.TestRuns(f.Svc, f.TeamId + 1, new JsonObject()));
        var concierge = new ConciergeHostTasks(new HostTaskRpc(f.Svc, _ => ["main"]));
        Assert.Equal(2, Rows(concierge.TestRuns(new JsonObject(), _ => null)).Count);
        Assert.Equal(2, Rows(concierge.TestRuns(new JsonObject { ["team"] = "Alpha" }, n => n == "Alpha" ? f.TeamId : null)).Count);
        Assert.Equal("No run record matches.", concierge.TestRuns(new JsonObject { ["team"] = "Beta" }, n => n == "Beta" ? f.TeamId + 1 : null));
        Assert.Throws<ArgumentException>(() => concierge.TestRuns(new JsonObject { ["team"] = "Nobody" }, _ => null));
    }

    [Fact]
    public async Task TheToolIsOfferedToEveryTeam_AndToTheConciergeAndCompanions()
    {
        using var f = new TaskFixture();
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        Assert.Contains("test_runs", rpc.ToolsFor(f.TeamId).Select(t => t["name"]!.GetValue<string>()));
        Assert.True(HostTaskRpc.IsTool("test_runs"));

        string[] Params(JsonObject def) => def["inputSchema"]!["properties"]!.AsObject().Select(p => p.Key).ToArray();
        var member = rpc.ToolsFor(f.TeamId).Single(t => t["name"]!.GetValue<string>() == "test_runs");
        Assert.Equal(["program", "deliverable", "commit", "inputHash", "since", "result", "limit"], Params(member));
        Assert.Equal(["team", "program", "deliverable", "commit", "inputHash", "since", "result", "limit"], Params(HostTaskRpc.TestRunsDefinition(withTeam: true)));

        Assert.Contains("test_runs", ConciergeHostTasks.Names);
        Assert.Contains(ConciergeHostTasks.Tools(), t => t["name"]!.GetValue<string>() == "test_runs");
        foreach (var level in new[] { CompanionLevel.Read, CompanionLevel.Act, CompanionLevel.Destructive })
            Assert.Contains(CompanionTools.Definitions(level).OfType<JsonObject>(), t => t["name"]!.GetValue<string>() == "test_runs");
        await Task.CompletedTask;
    }

    [Fact]
    public void TheRoleTexts_SayToCheckTestRunsFirst_AndToSayReusedOrRan()
    {
        foreach (var name in new[] { "member.md", "manager.md" })
        {
            using var s = typeof(HostTaskRpc).Assembly.GetManifestResourceStream("Yawble.Core.Roles." + name)!;
            var text = new StreamReader(s).ReadToEnd().Replace("\r", "").Replace("\n", " ");
            Assert.Contains("`test_runs`", text);
            Assert.Contains("reused", text);
            Assert.Contains("ran", text);
        }
    }
}
