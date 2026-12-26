using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Launch;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Teams;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>A plan's git_branch_realign step: it asks, and the member's branch stays where it is until the person's click.</summary>
public sealed class ConciergePlanRealignTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Needs member clones and an origin (git's local transport).</summary>
    [Fact]
    public async Task ARealignStep_RaisesItsRequest_AndMovesNothingBeforeTheClick()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var (picked, _) = TeamReposTests.PersonsRepoWithOrigin(f);
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", picked, Ct);
        var clone = await f.PrepareAsync(ada, Ct);
        var trunk = AgentGit.Host(picked, "rev-parse", "trunk");
        File.WriteAllText(Path.Combine(clone.ClonePath, "ada.txt"), "ada");
        AgentGit.Ok(clone, "add", "ada.txt");
        AgentGit.Ok(clone, "-c", "user.name=a", "-c", "user.email=a@x", "commit", "-q", "-m", "ada");
        var work = AgentGit.Ok(clone, "rev-parse", "HEAD");
        await f.FetchedAsync(ada, Ct);
        await f.Repos.PublishAsync(ada, Ct);
        AgentGit.Ok(clone, "reset", "-q", "--hard", trunk);
        string Branch() => AgentGit.Host(picked, "rev-parse", "refs/heads/members/alpha/ada");

        await using var bus = new BusEngine(f.Db.OpenStore(), new ScriptedRunner { Default = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return RunResult.Ok; } },
            new BusOptions { IdleOffer = false, Repos = f.Repos });
        await bus.StartAsync(Ct);
        var deliverable = (await bus.PersonTellAsync("Alpha", "Manager", "Tidy up", null, Ct)).CorrelationId;
        var store = new ConciergeStore(f.Db.ConnectionString);
        var book = new ConfirmationBook();
        using var approvals = new ConciergeApprovals(book);
        static Task<JsonNode?> App(string method, JsonObject? p, CancellationToken ct) => Task.FromResult<JsonNode?>(new JsonObject());
        var step = new JsonObject { ["tool"] = "git_branch_realign", ["args"] = new JsonObject { ["team"] = "Alpha", ["repo"] = "main", ["member"] = "Ada" } };
        var turns = 0;
        var said = new List<string>();
        var service = new ConciergeService(store, bus, async (r, ct) =>
        {
            var tools = (ConciergeTools)r.Tools!;
            said.Add((turns++ == 0
                ? await tools.CallToolAsync(ConciergePlans.RecordTool, new JsonObject { ["after_deliverable"] = deliverable, ["steps"] = new JsonArray(step) }, ct)
                : await tools.CallToolAsync(ConciergePlans.NextTool, [], ct)).Text);
            return new LaunchOutcome("r-x", RunEnd.StartFailed, "no agents in this test", null, []);
        }, new RunRegistry(), new AppEvents(), App, _ => Task.FromResult("claude"), agentResolver: null, followUpAfter: TimeSpan.Zero)
        {
            // The realign itself goes through the window's route.
            Actions = new ConciergeActions(bus, ConciergeBranchRestartTests.Routes(bus, f.Db.ConnectionString), App, new ConciergeGit(new HostGit(Path.Combine(f.Db.Dir, "empty.gitconfig")), f.Repos.Pusher!),
                (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([new ActionRepo("main", picked, "trunk", [])]), book),
        };
        service.Attach(approvals);
        string id;
        using (Actor.Use(Actor.Window)) id = (await service.DispatchAsync("concierge.send", new JsonObject { ["text"] = "go on" }, Ct))!["id"]!.GetValue<string>();
        await Wait.UntilAsync(() => !service.AnyTurnGoing, "the first turn's end");
        Assert.StartsWith("ok: recorded plan", said[0]);

        using (var writer = f.Db.OpenStore())
        {
            writer.Append(new NewMessage(MessageTypes.DeliverableCompleted, JsonSerializer.Serialize(new { delivered = "tidy" }), "Alpha/Manager", deliverable));
            writer.Append(new NewMessage(MessageTypes.Completed, JsonSerializer.Serialize(new { runId = 9 }), "Alpha/Manager", deliverable));
        }
        await service.TickAsync(Ct);
        await Wait.UntilAsync(() => !service.AnyTurnGoing, "the plan's turn's end");
        var plans = new ConciergePlans(store, bus);
        var request = Assert.Single(approvals.Pending());
        var asked = plans.Active(id)!;
        Assert.Equal(("git_branch_realign", "asked", request.Id), (request.Tool, asked.Steps[0].State, asked.Steps[0].Request));
        Assert.Equal(work, Branch()); // nothing moved by asking

        approvals.Decide(request.Id, approve: true, "pat");
        await Wait.UntilAsync(() => plans.Get(asked.Id)!.State != "active", "the step's end");
        Assert.Equal("done", plans.Get(asked.Id)!.State);
        Assert.Equal(trunk, Branch());
    }
}
