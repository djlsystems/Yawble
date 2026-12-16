using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// app.overview's hostTasks rows say what covers a request, as tasks.runs does: a request that joined a running run with
/// the same task and values has coveredBy {relation 'same'}, a queued request whose commit is an ancestor of a newer run's
/// has coveredBy {relation 'ancestor'}, and an ordinary running or queued run has coveredBy null. coverNote is passed as
/// the run records it. Fakes only: a temp git checkout with its own commits, the stand-in task, a temp database.
/// </summary>
[Trait("Speed", "Slow")]
public class HostTaskCoverOverviewTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Ada = "Alpha/Ada", Bob = "Alpha/Bob";

    private sealed record Commits(string A, string B, string Flag);

    /// <summary>The window's app.overview over the fixture's database and host task service.</summary>
    private sealed class Overview : IAsyncDisposable
    {
        private readonly BusEngine _engine;
        private readonly UiRpc _ui;

        public Overview(TaskFixture f)
        {
            _engine = new BusEngine(f.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
            _engine.Integrations = new IntegrationService(f.Db.ConnectionString, _engine) { HostTasks = new HostTaskRpc(f.Svc, _ => ["main"]) };
            var terminals = new TerminalHub(new AppEvents());
            _ui = new UiRpc(_engine, new PolicyStore(f.Db.ConnectionString), new MemberLayouts(f.Db.Dir, f.Db.Dir, f.Db.Dir), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _engine), terminals, 16_384);
        }

        public async Task<JsonObject> RowAsync(long runId)
        {
            var overview = (await _ui.DispatchAsync("app.overview", null, Ct))!;
            return overview["hostTasks"]!.AsArray().Single(n => WireId.Number(n!["runId"]) == runId)!.AsObject();
        }

        public ValueTask DisposeAsync() => _engine.DisposeAsync();
    }

    /// <summary>"long" (no parameters) and "check" (a commit) wait for the flag; <c>A</c> is an ancestor of <c>B</c> (HEAD).</summary>
    private static async Task<Commits> SetUpAsync(TaskFixture f)
    {
        var flag = Path.Combine(f.Db.Dir, "go.flag");
        f.Write("scripts/long.task", $"wait-for {flag} 60");
        f.Write("scripts/check.task", $"wait-for {flag} 60\nargs\n");
        var a = f.Commit("scripts");
        f.Write("other.txt", "b");
        var b = f.Commit("b");
        await f.SaveAsync(f.Def("long", script: "scripts/long.task"));
        await f.SaveAsync(f.Def("check", args: l => l.Add("{commit}"), script: "scripts/check.task") with { Params = [TaskParam.Commit("commit")] });
        foreach (var name in new[] { "long", "check" })
        {
            var cover = await f.Svc.AlwaysCoverAsync(f.TeamId, name, Ct);
            Assert.True((await f.Svc.AlwaysAllowAsync(f.TeamId, name, cover.Key, Ct)).On);
        }
        return new Commits(a, b, flag);
    }

    private static Task<TaskRequestResult> Ask(TaskFixture f, string member, string commit) =>
        f.Svc.RequestAsync(f.TeamId, "check", "need it", member, 1, member == Ada ? 7 : 8, Ct, values: new Dictionary<string, string> { ["commit"] = commit });

    private static async Task FinishAllAsync(TaskFixture f, Commits c)
    {
        File.WriteAllText(c.Flag, "go");
        foreach (var id in f.Svc.Store.RecentRuns(f.TeamId, 50).Where(r => r.State is "queued" or "running").Select(r => r.Id).ToList())
            await f.Svc.WaitForRunAsync(id).WaitAsync(TimeSpan.FromSeconds(60), Ct);
    }

    private static void AssertCover(JsonObject row, long runId, string relation, string commit, string coveringCommit)
    {
        var by = row["coveredBy"]!.AsObject();
        Assert.Equal(["runId", "relation", "commit", "coveringCommit"], by.Select(p => p.Key).ToArray());
        Assert.Equal(runId, WireId.Number(by["runId"]));
        Assert.Equal(relation, by["relation"]!.GetValue<string>());
        Assert.Equal(commit, by["commit"]!.GetValue<string>());
        Assert.Equal(coveringCommit, by["coveringCommit"]!.GetValue<string>());
    }

    [Fact]
    public async Task AJoinedRequest_HasCoveredBySame_AndTheRunItJoinedHasNull()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        await using var overview = new Overview(f);
        var running = (await Ask(f, Ada, c.B)).RunId!.Value;
        var joined = await Ask(f, Bob, c.B);
        Assert.Equal(RequestKind.Queued, joined.Kind);

        var row = await overview.RowAsync(joined.RunId!.Value);
        Assert.Equal("queued", row["state"]!.GetValue<string>());
        AssertCover(row, running, CoverRelations.Same, c.B, c.B);
        Assert.Null(row["coverNote"]);
        var ran = await overview.RowAsync(running);
        Assert.Equal("running", ran["state"]!.GetValue<string>());
        Assert.True(ran.ContainsKey("coveredBy") && ran.ContainsKey("coverNote"));
        Assert.Null(ran["coveredBy"]);
        Assert.Null(ran["coverNote"]);

        // The same shape tasks.runs gives the same run.
        JsonNode? runs;
        using (Actor.Use(Actor.Window))
            runs = await new HostTaskRpc(f.Svc, _ => ["main"]).DispatchAsync("tasks.runs", new JsonObject { ["teamId"] = f.TeamId }, Ct);
        var listed = runs!.AsArray().Single(r => WireId.Number(r!["id"]) == joined.RunId.Value)!;
        var listedBy = listed["coveredBy"]!.AsObject();
        var rowBy = row["coveredBy"]!.AsObject();
        Assert.Equal(listedBy.Select(p => p.Key), rowBy.Select(p => p.Key));
        Assert.Equal(WireId.Number(listedBy["runId"]), WireId.Number(rowBy["runId"]));
        foreach (var key in new[] { "relation", "commit", "coveringCommit" })
            Assert.Equal(listedBy[key]!.ToJsonString(), rowBy[key]!.ToJsonString());

        await FinishAllAsync(f, c);
    }

    [Fact]
    public async Task AFoldedRequest_HasCoveredByAncestor_AndAnOrdinaryQueuedRunHasNull()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        await using var overview = new Overview(f);
        var blocker = (await f.Svc.RunNowAsync(f.TeamId, "long", Ct)).RunId!.Value;
        var older = (await Ask(f, Ada, c.A)).RunId!.Value;
        var newer = (await Ask(f, Bob, c.B)).RunId!.Value;

        var folded = await overview.RowAsync(older);
        Assert.Equal("queued", folded["state"]!.GetValue<string>());
        AssertCover(folded, newer, CoverRelations.Ancestor, c.A, c.B);
        Assert.Null(folded["coverNote"]);

        var queued = await overview.RowAsync(newer); // queued for the checkout, not covered
        Assert.Equal("queued", queued["state"]!.GetValue<string>());
        Assert.Equal(blocker, queued["waitsFor"]!.GetValue<long>());
        Assert.Null(queued["coveredBy"]);
        Assert.Null(queued["coverNote"]);
        Assert.Null((await overview.RowAsync(blocker))["coveredBy"]);

        await FinishAllAsync(f, c);
    }

    [Fact]
    public async Task ARunWithACoverNote_CarriesIt_WithCoveredByNull()
    {
        using var f = new TaskFixture();
        var c = await SetUpAsync(f);
        await using var overview = new Overview(f);
        await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        var own = (await Ask(f, Ada, c.A)).RunId!.Value;
        const string note = "run 12 failed, so 1a2b3c4 runs on its own as run 10";
        // As the service records it once the covering run failed: no longer covered, with why it runs on its own.
        using (var db = new SqliteConnection(f.Db.ConnectionString))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE host_task_runs SET cover_note = $n WHERE id = $i;";
            cmd.Parameters.AddWithValue("$n", note);
            cmd.Parameters.AddWithValue("$i", own);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        var row = await overview.RowAsync(own);
        Assert.Null(row["coveredBy"]);
        Assert.Equal(note, row["coverNote"]!.GetValue<string>());

        await FinishAllAsync(f, c);
    }
}
