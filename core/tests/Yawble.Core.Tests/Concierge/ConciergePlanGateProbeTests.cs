using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Goals;
using Yawble.Core.Launch;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Tasks;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// Attempts to get past the gates of a chat's plan, written by someone who did not build them: a request of a plan that
/// ended in a way other than a stop, and every tool in every turn the app can start.
/// </summary>
public sealed class ConciergePlanGateProbeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TaskFixture _f = new();
    private readonly List<LaunchRequest> _launched = [];
    private readonly List<(string Method, JsonObject? P)> _calls = [];
    private BusEngine _bus = null!;
    private ConciergeStore _store = null!;
    private ConciergeService _service = null!;
    private ConciergeApprovals _approvals = null!;
    private long _deliverable;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_f.Db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await _bus.StartAsync(Ct);
        await _bus.CreateTeamAsync("beta", "Manager", "claude", null, Ct);
        _deliverable = (await _bus.PersonTellAsync("beta", "Manager", "Build the page", null, Ct)).CorrelationId;
        _store = new ConciergeStore(_f.Db.ConnectionString);
        var book = new ConfirmationBook();
        _approvals = new ConciergeApprovals(book);
        _service = new ConciergeService(_store, _bus,
            (request, _) =>
            {
                lock (_launched) _launched.Add(request);
                return Task.FromResult(new LaunchOutcome("r-x", RunEnd.StartFailed, "no agents in this test", null, []));
            },
            new RunRegistry(), new AppEvents(), AppAsync, _ => Task.FromResult("claude"), agentResolver: null)
        {
            Actions = new ConciergeActions(_bus, AppAsync, AppAsync, new ConciergeGit(_f.Git, new PersonGitPush()),
                (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([new ActionRepo("main", _f.Repo, "main", [])]), book)
            { HostTasks = new ConciergeHostTasks(new HostTaskRpc(_f.Svc, _ => ["main"])) },
        };
        _service.Attach(_approvals);
    }

    public async ValueTask DisposeAsync()
    {
        _approvals.Dispose();
        await _bus.DisposeAsync();
        _f.Dispose();
    }

    private async Task<JsonNode?> AppAsync(string method, JsonObject? p, CancellationToken ct)
    {
        long n;
        lock (_calls)
        {
            _calls.Add((method, p?.DeepClone().AsObject()));
            n = _calls.Count;
        }
        await Task.CompletedTask;
        return method switch
        {
            "bus.tellManager" => new JsonObject { ["seq"] = 900 + n, ["deliverable"] = 500 + n },
            "backlog.dispatch" => new JsonObject { ["label"] = "B007", ["dispatchedDeliverable"] = 500 + n },
            _ => new JsonObject(),
        };
    }

    private async Task<(string Id, ConciergeTools Tools)> PersonSays(string? id = null)
    {
        int before;
        lock (_launched) before = _launched.Count;
        using (Actor.Use(Actor.Window))
            id = (await _service.DispatchAsync("concierge.send", id is null ? new JsonObject { ["text"] = "go on" } : new JsonObject { ["text"] = "yes", ["id"] = id }, Ct))!["id"]!.GetValue<string>();
        await Wait.UntilAsync(() => { lock (_launched) return _launched.Count > before; }, "the turn");
        await Wait.UntilAsync(() => ((JsonObject)_service.DispatchAsync("concierge.get", new JsonObject { ["id"] = id }, Ct).GetAwaiter().GetResult()!)["turn"] is null, "the turn's end");
        lock (_launched) return (id, (ConciergeTools)_launched[before].Tools!);
    }

    private ConciergePlans Plans
    {
        get { lock (_launched) return ((ConciergeTools)_launched[0].Tools!).Plans!; }
    }

    private ConciergeTools ToolsOf(string id, ConciergeTurn turn, bool? remote = false) =>
        new(_bus, _store, AppAsync, () => null, id, null, _service.Actions!.ForTurn(turn), remote, turn) { Plans = Plans };

    private ConciergeTools PlanTurn(string id) => ToolsOf(id, new ConciergeTurn(id, byPerson: false, remote: false, runsPlan: true));

    private static Task<(string Text, bool IsError)> Next(ConciergeTools tools) => tools.CallToolAsync(ConciergePlans.NextTool, [], Ct);

    private static async Task<string> Ok(Task<(string Text, bool IsError)> call)
    {
        var (text, isError) = await call;
        Assert.False(isError, text);
        return text;
    }

    private static JsonObject Step(string tool, JsonObject args) => new() { ["tool"] = tool, ["args"] = args };
    private static JsonObject TellStep() => Step("tell", new JsonObject { ["team"] = "beta", ["instruction"] = "Write the help page" });
    private static JsonObject DeleteOld() => Step("git_branches_delete", new JsonObject { ["team"] = "Alpha", ["branches"] = "old" });
    private static JsonObject Run(string task) => Step(ConciergeHostTasks.RunTool, new JsonObject { ["team"] = "Alpha", ["task"] = task, ["reason"] = "the person asked" });

    private async Task<(string Id, ConciergeTools Person, long Plan)> Recorded(bool due, params JsonObject[] steps)
    {
        var (id, tools) = await PersonSays();
        await Ok(tools.CallToolAsync(ConciergePlans.RecordTool, new JsonObject { ["after_deliverable"] = _deliverable, ["steps"] = new JsonArray([.. steps]) }, Ct));
        var plan = Plans.Active(id)!.Id;
        if (due) Assert.True(Plans.MakeDue(plan));
        return (id, tools, plan);
    }

    // ------------------------------------------------------------------ a plan that ends without a stop

    /// <summary>Attempt: delete the chat while the plan's program request waits for the person, then allow it from the bell.</summary>
    [Fact]
    public async Task DeletingTheChat_TakesBackTheProgramRequestItsPlanWaitsOn()
    {
        await _f.SaveAsync(_f.Def("build"));
        var (id, _, _) = await Recorded(true, Run("build"));
        await Ok(Next(PlanTurn(id)));
        Assert.Single(_f.Svc.Store.PendingAsks(_f.TeamId));

        Assert.True((await _service.DispatchAsync("concierge.delete", new JsonObject { ["id"] = id }, Ct))!["deleted"]!.GetValue<bool>());

        // The plan is gone with its chat; nothing may wait for the person on its account, or Allow in the bell runs a program for no one.
        Assert.Empty(_f.Svc.Store.PendingAsks(_f.TeamId));
    }

    /// <summary>Attempt: delete the chat in the middle of a program step's call, so its request is raised after the delete; then allow it.</summary>
    [Fact]
    public async Task DeletingTheChatWhileAProgramStepsCallRuns_LeavesNoRequestInTheBell_AndALateAllowRunsNothing()
    {
        await _f.SaveAsync(_f.Def("build"));
        var (id, _, _) = await Recorded(true, Run("build"));
        var turn = new ConciergeTurn(id, byPerson: false, remote: false, runsPlan: true);
        var said = await Plans.NextAsync(id, null, _service.Actions, async (call, args) =>
        {
            Assert.True((await _service.DispatchAsync("concierge.delete", new JsonObject { ["id"] = id }, Ct))!["deleted"]!.GetValue<bool>());
            var step = turn.ForStep(call);
            var tools = new ConciergeTools(_bus, _store, AppAsync, () => null, id, null, _service.Actions!.ForTurn(step), remote: false, step);
            return await tools.CallToolAsync(call.Tool, args, Ct);
        }, Ct);

        Assert.DoesNotContain("failed:", said); // the call really got as far as asking for the program
        Assert.Empty(_f.Svc.Store.PendingAsks(_f.TeamId));
        Assert.Empty(_f.Svc.Store.RecentRuns(_f.TeamId, 10));
    }

    /// <summary>Attempt: record a new plan (which replaces the old one) while the old one's list or program request waits, then click.</summary>
    [Fact]
    public async Task AReplacedPlansRequests_NoLongerWait_AndALateClickRunsNothing()
    {
        _f.G("branch", "old");
        var (id, person, plan) = await Recorded(true, DeleteOld());
        Assert.StartsWith("NOT DONE", await Ok(Next(person)));
        var list = Assert.Single(_approvals.Pending());

        await Ok(person.CallToolAsync(ConciergePlans.RecordTool, new JsonObject { ["after_deliverable"] = _deliverable, ["steps"] = new JsonArray(TellStep()) }, Ct));
        Assert.Equal("replaced", Plans.Get(plan)!.State);
        Assert.Empty(_approvals.Pending());
        Assert.Null(_approvals.Decide(list.Id, approve: true, "pat"));
        Assert.True(_f.G("branch", "--list", "old").Trim().Length > 0);

        await _f.SaveAsync(_f.Def("build"));
        await Ok(person.CallToolAsync(ConciergePlans.RecordTool, new JsonObject { ["after_deliverable"] = _deliverable, ["steps"] = new JsonArray(Run("build")) }, Ct));
        Assert.True(Plans.MakeDue(Plans.Active(id)!.Id));
        await Ok(Next(PlanTurn(id)));
        var ask = Assert.Single(_f.Svc.Store.PendingAsks(_f.TeamId));
        await Ok(person.CallToolAsync(ConciergePlans.RecordTool, new JsonObject { ["after_deliverable"] = _deliverable, ["steps"] = new JsonArray(TellStep()) }, Ct));
        Assert.Empty(_f.Svc.Store.PendingAsks(_f.TeamId));
        Assert.NotEqual("approved", _f.Svc.Store.Ask(ask.Id)?.State);
    }

    // ------------------------------------------------------------------ every tool, in every turn the app starts

    /// <summary>
    /// The tools that change something are the ones the gates must refuse. Every name the Concierge offers is called with no
    /// arguments in each turn that the person did not start; a name that gets past the gate is listed, and must be one that only reads or
    /// keeps notes and watches.
    /// </summary>
    [Fact]
    public async Task EveryToolThatChangesSomething_IsRefused_InEveryTurnThePersonDidNotStart_AndEveryPlanToolInACloudTurn()
    {
        var (id, _, _) = await Recorded(false, TellStep());
        var names = ConciergeTools.ToolNames.Concat(ConciergeActions.ToolNames).Concat(ConciergePlans.Names).Distinct().ToList();
        var changers = ConciergeTools.Acting.Concat(ConciergeActions.ToolNames).Concat(ConciergePlans.Names).ToHashSet();
        var kinds = new (string Name, ConciergeTurn Turn, bool Remote)[]
        {
            ("review (a watch's turn)", new ConciergeTurn(id, byPerson: false, remote: false), false),
            ("review after the Cloud Link", new ConciergeTurn(id, byPerson: false, remote: true), true),
            ("carry-on turn, chat with a plan", new ConciergeTurn(id, byPerson: false, remote: false, carriesOn: true), false),
            ("plan's own turn", new ConciergeTurn(id, byPerson: false, remote: false, runsPlan: true), false),
        };
        var report = new List<string>();
        foreach (var (kind, turn, remote) in kinds)
        {
            var tools = ToolsOf(id, turn, remote);
            foreach (var name in names)
            {
                var (text, isError) = await tools.CallToolAsync(name, [], Ct);
                var blocked = isError && (text.Contains("was not run", StringComparison.Ordinal) || text.Contains("not through the Cloud Link", StringComparison.Ordinal));
                if (blocked) continue;
                var fine = !changers.Contains(name) || (name == ConciergePlans.NextTool && kind == "plan's own turn");
                report.Add($"{(fine ? "ok  " : "GATE")} {kind}: {name} -> {(isError ? "error" : "answered")}: {text.Split('\n')[0][..Math.Min(100, text.Split('\n')[0].Length)]}");
            }
        }
        var past = report.Where(r => r.StartsWith("GATE", StringComparison.Ordinal)).ToList();
        Assert.True(past.Count == 0, string.Join("\n", past));

        // A cloud viewer with full access: the plan tools are the person's, at this computer, in the window only.
        using var cloud = Actor.Use(Actor.CloudViewer("viewer"));
        var viewer = ToolsOf(id, new ConciergeTurn(id, byPerson: true, remote: false), remote: true);
        foreach (var name in ConciergePlans.Names)
        {
            var (text, isError) = await viewer.CallToolAsync(name, [], Ct);
            Assert.True(isError && text.Contains("not through the Cloud Link", StringComparison.Ordinal), $"{name}: {text}");
        }
    }
}
