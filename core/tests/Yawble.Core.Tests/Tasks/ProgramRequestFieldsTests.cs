using System.Text.Json.Nodes;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// program_request takes the program's descriptive fields (usualDurationSec, resultsFile, printsProgress, exitCodes) and the
/// reuse fields: read from the call, validated, and carried onto the saved definition. The team tool, the Concierge's and the
/// companion's share one definition and one reader.
/// </summary>
[Trait("Speed", "Slow")]
public class ProgramRequestFieldsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Call(Action<JsonObject>? more = null)
    {
        var args = new JsonObject { ["program"] = "pwsh", ["reason"] = "test", ["args"] = new JsonArray("-File", "x.ps1") };
        more?.Invoke(args);
        return args;
    }

    [Fact]
    public void TheReader_TakesTheFields_AndLeavesAbsentOnesNull()
    {
        var none = HostTaskRpc.ReadRequest(Call(), "program_request");
        Assert.Null(none.UsualDurationSec);
        Assert.Null(none.ResultsFile);
        Assert.Null(none.PrintsProgress);
        Assert.Null(none.ExitCodes);

        var set = HostTaskRpc.ReadRequest(Call(a =>
        {
            a["usualDurationSec"] = 120; a["resultsFile"] = " out/results.trx "; a["printsProgress"] = true; a["exitCodes"] = "0 passed, 1 tests failed";
        }), "program_request");
        Assert.Equal(120, set.UsualDurationSec);
        Assert.Equal("out/results.trx", set.ResultsFile);
        Assert.True(set.PrintsProgress);
        Assert.Equal("0 passed, 1 tests failed", set.ExitCodes);
    }

    [Theory]
    [InlineData("usualDurationSec", "\"soon\"")]
    [InlineData("usualDurationSec", "1.5")]
    [InlineData("resultsFile", "5")]
    [InlineData("printsProgress", "\"yes\"")]
    [InlineData("exitCodes", "3")]
    public void TheReader_RefusesTheWrongType(string field, string json)
    {
        var args = Call(a => a[field] = JsonNode.Parse(json));
        Assert.Throws<ArgumentException>(() => HostTaskRpc.ReadRequest(args, "program_request"));
    }

    [Fact]
    public void TheToolDefinition_ListsTheFields_ForTheTeam_TheConcierge_AndTheCompanion()
    {
        string[] fields = ["inputs", "maxRunsPerDeliverable", "usualDurationSec", "resultsFile", "printsProgress", "exitCodes"];
        var team = HostTaskRpc.RequestToolDefinition("program_request", forConcierge: false);
        var concierge = HostTaskRpc.RequestToolDefinition("program_request", forConcierge: true);
        var companion = Assert.Single(CompanionTools.Definitions(CompanionLevel.Act).OfType<JsonObject>(), t => t["name"]!.GetValue<string>() == ConciergeHostTasks.RequestTool);
        foreach (var tool in new[] { team, concierge, companion })
        {
            var properties = (JsonObject)tool["inputSchema"]!["properties"]!;
            foreach (var field in fields)
            {
                Assert.True(properties.ContainsKey(field), field);
                Assert.False(string.IsNullOrWhiteSpace(properties[field]!["description"]?.GetValue<string>()), field);
            }
            Assert.Equal("integer", properties["usualDurationSec"]!["type"]!.GetValue<string>());
            Assert.Equal("boolean", properties["printsProgress"]!["type"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task TheTeamRequest_CarriesTheFieldsOntoTheSavedDefinition()
    {
        using var f = new TaskFixture();
        var request = new ProgramRequest(StandInTask.ProgramName, [StandInTask.ScriptArgument, "scripts/run.task"], null, null, "Build it.")
        {
            Name = "build", Inputs = ["core/**"], MaxRunsPerDeliverable = 3,
            UsualDurationSec = 90, ResultsFile = "out/r.trx", PrintsProgress = true, ExitCodes = "0 ok",
        };
        Assert.Equal(RequestKind.Asked, (await f.Svc.RequestProgramAsync(f.TeamId, request, "Alpha/Manager", "manager", 1, 7, Ct)).Kind);
        var def = Assert.Single(f.Svc.Store.Tasks(f.TeamId)).Def;
        Assert.Equal(90, def.UsualDurationSec);
        Assert.Equal("out/r.trx", def.ResultsFile);
        Assert.True(def.PrintsProgress);
        Assert.Equal("0 ok", def.ExitCodes);
        Assert.Equal(["core/**"], def.Inputs);
        Assert.Equal(3, def.MaxRunsPerDeliverable);
    }

    [Fact]
    public async Task TheTeamRequest_WithoutTheFields_LeavesThemNull()
    {
        using var f = new TaskFixture();
        var request = new ProgramRequest(StandInTask.ProgramName, [StandInTask.ScriptArgument, "scripts/run.task"], null, null, "Build it.");
        await f.Svc.RequestProgramAsync(f.TeamId, request, "Alpha/Manager", "manager", 1, 7, Ct);
        var def = Assert.Single(f.Svc.Store.Tasks(f.TeamId)).Def;
        Assert.Null(def.UsualDurationSec);
        Assert.Null(def.ResultsFile);
        Assert.Null(def.PrintsProgress);
        Assert.Null(def.ExitCodes);
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(86401, null, null)]
    [InlineData(null, "../secrets.txt", null)]
    [InlineData(null, "/etc/passwd", null)]
    [InlineData(null, "C:/x", null)]
    [InlineData(null, "   ", null)]
    [InlineData(null, null, "a\0b")]
    public async Task TheTeamRequest_RefusesAnInvalidField_AndLeavesNothing(int? seconds, string? file, string? codes)
    {
        using var f = new TaskFixture();
        var request = new ProgramRequest(StandInTask.ProgramName, [StandInTask.ScriptArgument, "scripts/run.task"], null, null, "Build it.")
        {
            UsualDurationSec = seconds, ResultsFile = file, ExitCodes = codes,
        };
        await Assert.ThrowsAsync<ArgumentException>(() => f.Svc.RequestProgramAsync(f.TeamId, request, "Alpha/Manager", "manager", 1, 7, Ct));
        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));
    }
}
