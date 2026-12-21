using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>A request answered by reuse leaves its own row, and a program's cap on executed runs per deliverable asks the person (stand-in programs only).</summary>
[Trait("Speed", "Slow")]
public class HostRunCapTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TaskFixture Fixture(int? cap, bool reuse = false)
    {
        var f = new TaskFixture();
        f.Svc.ReuseEarlierPasses = reuse;
        return f;
    }

    private static async Task<TaskRunRow> RunAllowed(TaskFixture f, string name = "build", long deliverable = 1)
    {
        var ask = await f.Request(name, deliverable: deliverable);
        Assert.Equal(RequestKind.Asked, ask.Kind);
        return await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
    }

    private static async Task<TaskRunRow> RunAgain(TaskFixture f, long deliverable = 1, bool runAnyway = false)
    {
        var r = await f.Svc.RequestAsync(f.TeamId, "build", "again", "Alpha/Ada", deliverable, 7, Ct, runAnyway: runAnyway);
        Assert.Equal(RequestKind.Started, r.Kind);
        return await f.Finish(r);
    }

    private static Task<TaskRequestResult> Over(TaskFixture f, long deliverable = 1, bool runAnyway = false, bool mayAsk = true) =>
        f.Svc.RequestAsync(f.TeamId, "build", "again", "Alpha/Ada", deliverable, 7, Ct, mayAsk: mayAsk, runAnyway: runAnyway);

    // ------------------------------------------------------------------ the reused row

    [Fact]
    public async Task AReusedRequest_LeavesItsOwnRow_ThatPassedRunNeverReturns_AndTheAnswerNamesTheOriginal()
    {
        using var f = Fixture(null, reuse: true);
        await f.SaveAsync(f.Def());
        var first = await RunAllowed(f);

        var again = await f.Svc.RequestAsync(f.TeamId, "build", "same inputs", "Alpha/Bea", 5, 9, Ct);

        Assert.Equal(RequestKind.Reused, again.Kind);
        Assert.Equal(first.Id, again.RunId);
        Assert.StartsWith("reused: passed on ", again.Text);
        var row = f.Svc.Store.RecentRuns(f.TeamId, 1)[0];
        Assert.NotEqual(first.Id, row.Id);
        Assert.True(row.Reused);
        Assert.Equal(first.Id, row.ReusedFrom);
        Assert.Equal(RunResults.Passed, row.Result);
        Assert.Equal("done", row.State);
        Assert.Equal(0, row.DurationMs);
        Assert.Equal(first.InputHash, row.InputHash);
        Assert.Equal(first.TestedCommit, row.TestedCommit);
        Assert.Equal("Alpha/Bea", row.RequestedBy);
        Assert.Equal(5, row.Deliverable);
        Assert.Equal(first.LogPath, row.LogPath); // its result is the original's: no log of its own
        Assert.Equal(first.Id, row.CoveredByRunId);
        Assert.Equal(first.Id, f.Svc.Store.PassedRun(f.TeamId, "build", first.InputHash!)!.Id);

        var json = HostTaskRpc.RunJson(row);
        Assert.True(json["reused"]!.GetValue<bool>());
        Assert.Equal(first.Id, json["reusedFrom"]!.GetValue<long>());
        Assert.False(HostTaskRpc.RunJson(first)["reused"]!.GetValue<bool>());
        Assert.Null(HostTaskRpc.RunJson(first)["reusedFrom"]);

        var listed = HostTaskRpc.TestRunRows(f.Svc, f.TeamId, new JsonObject { ["program"] = "build" });
        Assert.Equal([true, false], listed.Select(r => r!["reused"]!.GetValue<bool>()));
        Assert.Equal(f.Svc.ShownRun(f.TeamId, first.Id), listed[0]!["reusedFrom"]!.GetValue<string>());
    }

    [Fact]
    public async Task ASecondReuse_StillNamesTheOriginalExecutedRun_NotTheFirstReusedRow()
    {
        using var f = Fixture(null, reuse: true);
        await f.SaveAsync(f.Def());
        var first = await RunAllowed(f);
        await f.Request();

        var third = await f.Request();

        Assert.Equal(first.Id, third.RunId);
        Assert.Equal(2, f.Svc.Store.RecentRuns(f.TeamId, 10).Count(r => r.Reused && r.ReusedFrom == first.Id));
    }

    // ------------------------------------------------------------------ the cap

    [Fact]
    public async Task UnderTheCap_RunsStart_AtTheCap_TheNextOneAsksThePerson_AndRunAnywayDoesNotBypass()
    {
        using var f = Fixture(2);
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 2 });
        await RunAllowed(f);
        Assert.Equal(1, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
        await RunAgain(f);
        Assert.Equal(2, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));

        var over = await Over(f);
        Assert.Equal(RequestKind.Asked, over.Kind);
        Assert.Contains("already ran 2 times in this deliverable and its cap is 2 runs per deliverable", over.Text);
        Assert.Contains("only their yes starts another run", over.Text);
        var ask = f.Svc.Store.Ask(over.AskId!.Value)!;
        Assert.Equal("pending", ask.State);
        Assert.Contains("cap is 2", ask.Reason);
        Assert.Equal(2, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));

        var anyway = await Over(f, runAnyway: true);
        Assert.Equal(RequestKind.AlreadyWaiting, anyway.Kind);
        Assert.Equal(over.AskId, anyway.AskId);
        Assert.Equal(2, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
    }

    [Fact]
    public async Task RunAnyway_FromAnAgent_DoesNotBypassTheCap_WhenNothingWaitsYet()
    {
        using var f = Fixture(1);
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 1 });
        await RunAllowed(f);

        var anyway = await Over(f, runAnyway: true);

        Assert.Equal(RequestKind.Asked, anyway.Kind);
        Assert.Contains("cap is 1 run per deliverable", anyway.Text);
        Assert.Equal(1, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
    }

    [Fact]
    public async Task ThePersonsYes_StartsARealRun_AndTheNextRequestAsksAgain()
    {
        using var f = Fixture(1);
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 1 });
        await RunAllowed(f);
        var over = await Over(f);

        var yes = await f.Svc.ApproveAsync(over.AskId!.Value, always: false, Ct);
        Assert.Equal(RequestKind.Started, yes.Kind);
        var run = await f.Finish(yes);

        Assert.Equal(RunResults.Passed, run.Result);
        Assert.Equal(2, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
        Assert.Equal(RequestKind.Asked, (await Over(f)).Kind);
    }

    [Fact]
    public async Task ThePersonsNo_RunsNothing_AndTheAskIsClosed()
    {
        using var f = Fixture(1);
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 1 });
        await RunAllowed(f);
        var over = await Over(f);
        var before = f.Svc.Store.RecentRuns(f.TeamId, 50).Count;

        await f.Svc.DeclineAsync(over.AskId!.Value, null, Ct);

        Assert.Equal("declined", f.Svc.Store.Ask(over.AskId.Value)!.State);
        Assert.Equal(before, f.Svc.Store.RecentRuns(f.TeamId, 50).Count);
        Assert.Equal(1, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
    }

    [Fact]
    public async Task ARunWithNoDeliverable_IsNeverCapped_AndAnotherDeliverableCountsOnItsOwn()
    {
        using var f = Fixture(1);
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 1 });
        await RunAllowed(f);

        await RunAgain(f, deliverable: 0);
        await RunAgain(f, deliverable: 0);
        await RunAgain(f, deliverable: 2);

        Assert.Equal(1, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
        Assert.Equal(1, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 2));
        Assert.Equal(RequestKind.Asked, (await Over(f, deliverable: 2)).Kind);
    }

    [Fact]
    public async Task ReusedRows_RefusedAndNotRunRequests_AreNotCounted()
    {
        using var f = Fixture(1, reuse: true);
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 2 });
        var first = await RunAllowed(f);
        Assert.Equal(RequestKind.Reused, (await f.Request()).Kind);
        Assert.Equal(RequestKind.Reused, (await f.Request()).Kind);
        var task = f.Svc.Store.Task(f.TeamId, "build")!;
        var refused = f.Svc.Store.InsertRun(task, f.Repo, null, null, first.CommitSha!, "d", "f", "prog", null, null, deliverable: 1);
        f.Svc.Store.FinishRun(refused, "refused", null, false, null, 0, false, null, null, null, null, notRunReason: "moved");

        Assert.Equal(1, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
        var second = await f.Svc.RequestAsync(f.TeamId, "build", "again", "Alpha/Ada", 1, 7, Ct, runAnyway: true);
        Assert.Equal(RequestKind.Started, second.Kind);
        await f.Finish(second);
        Assert.Equal(2, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
    }

    [Fact]
    public async Task AMemberWhoMayNotAsk_IsRefusedAtTheCap_NamingIt()
    {
        using var f = Fixture(1);
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 1 });
        await RunAllowed(f);

        var over = await Over(f, mayAsk: false);

        Assert.Equal(RequestKind.Refused, over.Kind);
        Assert.Contains("cap is 1 run per deliverable", over.Text);
        Assert.Null(f.Svc.Store.PendingAsk(f.Svc.Store.Task(f.TeamId, "build")!.Id));
    }

    [Fact]
    public async Task AProgramWithoutACap_IsNeverAsked()
    {
        using var f = Fixture(null);
        await f.SaveAsync(f.Def());
        await RunAllowed(f);
        for (var i = 0; i < 3; i++) await RunAgain(f);
        Assert.Equal(4, f.Svc.Store.ExecutedRuns(f.TeamId, "build", 1));
    }

    // ------------------------------------------------------------------ the field

    [Fact]
    public async Task TheCap_RoundTripsThroughTheStore_TheDefinitionJson_AndProgramRequest_AndIsNotPinned()
    {
        using var f = Fixture(3);
        var saved = await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 3 });
        Assert.Equal(3, f.Svc.Store.Task(f.TeamId, "build")!.Def.MaxRunsPerDeliverable);
        var ask = await f.Request();
        await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        await f.SaveAsync(f.Def() with { MaxRunsPerDeliverable = 5 });
        Assert.Equal(RequestKind.Started, (await f.Request()).Kind);
        await f.SaveAsync(f.Def());
        Assert.Null(f.Svc.Store.Task(f.TeamId, "build")!.Def.MaxRunsPerDeliverable);
        Assert.Equal(saved.Id, f.Svc.Store.Task(f.TeamId, "build")!.Id);

        var args = new JsonObject { ["program"] = "pwsh", ["reason"] = "test", ["args"] = new JsonArray("-File", "x.ps1"), ["maxRunsPerDeliverable"] = 4 };
        Assert.Equal(4, HostTaskRpc.ReadRequest(args, "program_request").MaxRunsPerDeliverable);
        args["maxRunsPerDeliverable"] = "four";
        Assert.Throws<ArgumentException>(() => HostTaskRpc.ReadRequest(args, "program_request"));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(0, false)]
    [InlineData(101, false)]
    [InlineData(-1, false)]
    [InlineData(int.MaxValue, false)]
    public async Task TheCapIsAWholeNumberFrom1To100(int cap, bool valid)
    {
        using var f = Fixture(null);
        var def = f.Def() with { MaxRunsPerDeliverable = cap };
        if (valid) await f.SaveAsync(def);
        else
        {
            var e = await Assert.ThrowsAsync<ArgumentException>(() => f.SaveAsync(def));
            Assert.Contains("1 to 100", e.Message);
        }
    }

    [Fact]
    public async Task TheCapInTheSaveAndListJson_IsReadAndRefusedLikeTheOthers()
    {
        using var f = Fixture(null);
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var d = f.Def();
        JsonObject Json(JsonNode? cap) => new()
        {
            ["name"] = "capped", ["program"] = d.Program, ["args"] = new JsonArray(d.Args.Select(a => (JsonNode?)a).ToArray()), ["maxRunsPerDeliverable"] = cap,
        };
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
        {
            await rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = Json(7) }, Ct);
            var listed = (await rpc.DispatchAsync("tasks.list", new JsonObject { ["teamId"] = f.TeamId }, Ct))!["tasks"]!.AsArray()
                .Single(t => t!["def"]!["name"]!.GetValue<string>() == "capped")!["def"]!;
            Assert.Equal(7, listed["maxRunsPerDeliverable"]!.GetValue<int>());
            foreach (JsonNode? bad in new JsonNode?[] { 0, 101, -3, "five", 3000000000L, true })
                await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = Json(bad) }, Ct));
        }
    }
}

