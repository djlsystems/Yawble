using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>The descriptive program fields (usual duration, results file, prints progress, exit codes): validated, saved, read back, never pinned.</summary>
[Trait("Speed", "Slow")]
public class HostProgramFieldsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostTaskDef Valid(TaskFixture f) => f.Def() with
    {
        UsualDurationSec = 90, ResultsFile = "out/results/**/*.trx", PrintsProgress = true, ExitCodes = "0 passed, 1 tests failed, 5 no tests ran",
    };

    [Fact]
    public async Task TheFields_RoundTripThroughTheStore_AndOldDefinitionsLoadWithoutThem()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        var plain = f.Svc.Store.Task(f.TeamId, "build")!.Def;
        Assert.Null(plain.UsualDurationSec);
        Assert.Null(plain.ResultsFile);
        Assert.Null(plain.PrintsProgress);
        Assert.Null(plain.ExitCodes);

        await f.SaveAsync(Valid(f));
        var d = f.Svc.Store.Task(f.TeamId, "build")!.Def;
        Assert.Equal(90, d.UsualDurationSec);
        Assert.Equal("out/results/**/*.trx", d.ResultsFile);
        Assert.True(d.PrintsProgress);
        Assert.Equal("0 passed, 1 tests failed, 5 no tests ran", d.ExitCodes);

        await f.SaveAsync(f.Def() with { PrintsProgress = false });
        Assert.False(f.Svc.Store.Task(f.TeamId, "build")!.Def.PrintsProgress);
        await f.SaveAsync(f.Def());
        Assert.Null(f.Svc.Store.Task(f.TeamId, "build")!.Def.PrintsProgress);
        Assert.Null(f.Svc.Store.Task(f.TeamId, "build")!.Def.ExitCodes);
    }

    [Fact]
    public async Task TheFields_AreNotPinned_ChangingThemKeepsTheStandingApproval()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        var ask = await f.Request();
        await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        await f.SaveAsync(Valid(f));
        Assert.Equal(RequestKind.Started, (await f.Request()).Kind);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(86400, true)]
    [InlineData(0, false)]
    [InlineData(86401, false)]
    [InlineData(-1, false)]
    [InlineData(int.MaxValue, false)]
    public void UsualDuration_IsAWholeNumberFrom1To86400(int sec, bool valid)
    {
        var d = HostTaskDef.Make("build", "pwsh") with { UsualDurationSec = sec };
        if (valid) HostTaskRules.ValidateProgramFields(d);
        else Assert.Contains("1 to 86400", Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateProgramFields(d)).Message);
    }

    [Theory]
    [InlineData("out/results.trx", true)]
    [InlineData("**/*.trx", true)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("C:/x/results.trx", false)]
    [InlineData("a/../b.trx", false)]
    [InlineData("../b.trx", false)]
    [InlineData("a\\b.trx", false)]
    [InlineData("a\nb", false)]
    public void ResultsFile_IsRelativeAndInsideTheRepository(string file, bool valid)
    {
        var d = HostTaskDef.Make("build", "pwsh") with { ResultsFile = file };
        if (valid) HostTaskRules.ValidateProgramFields(d);
        else Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateProgramFields(d));
    }

    [Fact]
    public void ResultsFileAndExitCodes_HaveALengthLimit()
    {
        HostTaskRules.ValidateProgramFields(HostTaskDef.Make("build", "pwsh") with { ResultsFile = new string('a', 200), ExitCodes = new string('x', 500) });
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateProgramFields(HostTaskDef.Make("build", "pwsh") with { ResultsFile = new string('a', 201) }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateProgramFields(HostTaskDef.Make("build", "pwsh") with { ExitCodes = new string('x', 501) }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateProgramFields(HostTaskDef.Make("build", "pwsh") with { ExitCodes = "a\0b" }));
    }

    [Fact]
    public async Task TheFieldsInTheSaveAndListJson_AreReadAndRefusedLikeTheOthers()
    {
        using var f = new TaskFixture();
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var d = f.Def();
        JsonObject Json(string key, JsonNode? value) => new()
        {
            ["name"] = "described", ["program"] = d.Program, ["args"] = new JsonArray(d.Args.Select(a => (JsonNode?)a).ToArray()), [key] = value,
        };
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
        {
            var def = Json("usualDurationSec", 120);
            def["resultsFile"] = "r/*.trx";
            def["printsProgress"] = true;
            def["exitCodes"] = "0 ok";
            await rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def }, Ct);
            var listed = (await rpc.DispatchAsync("tasks.list", new JsonObject { ["teamId"] = f.TeamId }, Ct))!["tasks"]!.AsArray()
                .Single(t => t!["def"]!["name"]!.GetValue<string>() == "described")!["def"]!;
            Assert.Equal(120, listed["usualDurationSec"]!.GetValue<int>());
            Assert.Equal("r/*.trx", listed["resultsFile"]!.GetValue<string>());
            Assert.True(listed["printsProgress"]!.GetValue<bool>());
            Assert.Equal("0 ok", listed["exitCodes"]!.GetValue<string>());

            foreach (var (key, bad) in new (string, JsonNode?)[]
            {
                ("usualDurationSec", 0), ("usualDurationSec", 86401), ("usualDurationSec", "soon"), ("usualDurationSec", 3000000000L),
                ("resultsFile", "../x"), ("resultsFile", "/abs"), ("resultsFile", 5),
                ("printsProgress", "yes"), ("exitCodes", 3), ("exitCodes", new string('x', 501)),
            })
                await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = Json(key, bad) }, Ct));
        }
    }
}
