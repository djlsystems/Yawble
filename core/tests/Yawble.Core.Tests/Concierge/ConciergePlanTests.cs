using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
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
/// A plan the person agreed to: recorded only in the turn of their own message at this computer, whole or not at all, with
/// every argument known and the team kept by id; shown by concierge.get and concierge.plan; stopped from the tool and
/// from the call; ended with one line in the chat. No agent runs: the launcher only keeps the turn's tools.
/// </summary>
public sealed class ConciergePlanTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TaskFixture _f = new();
    private readonly List<LaunchRequest> _launched = [];
    private readonly List<JsonObject> _pushes = [];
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
        _service = Service();
    }

    public async ValueTask DisposeAsync()
    {
        _approvals.Dispose();
        await _bus.DisposeAsync();
        _f.Dispose();
    }

    private static Task<JsonNode?> Nothing(string method, JsonObject? p, CancellationToken ct) => Task.FromResult<JsonNode?>(new JsonObject());

    private ConciergeActions Actions(ConciergeTurn? turn = null) => new(_bus, Nothing, Nothing, new ConciergeGit(_f.Git, new PersonGitPush()),
        (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([new ActionRepo("main", _f.Repo, "main", []), new ActionRepo("Site", _f.Repo, "main", [])]),
        new ConfirmationBook(), turn: turn) { HostTasks = new ConciergeHostTasks(new HostTaskRpc(_f.Svc, _ => ["main"])) };

    private ConciergeService Service()
    {
        var events = new AppEvents();
        events.Subscribe(m => { lock (_pushes) _pushes.Add(m); return Task.CompletedTask; });
        var service = new ConciergeService(_store, _bus,
            (request, _) =>
            {
                lock (_launched) _launched.Add(request);
                return Task.FromResult(new LaunchOutcome("r-x", RunEnd.StartFailed, "no agents in this test", null, []));
            },
            new RunRegistry(), events, Nothing, _ => Task.FromResult("claude"), agentResolver: null) { Actions = Actions() };
        _approvals = new ConciergeApprovals(new ConfirmationBook());
        service.Attach(_approvals);
        return service;
    }

    /// <summary>The person writes in a chat (a new one without an id); gives the chat and the tools of the turn that started.</summary>
    private async Task<(string Id, ConciergeTools Tools)> PersonSays(string text = "when beta is done, go on", Actor? from = null, string? id = null)
    {
        int before;
        lock (_launched) before = _launched.Count;
        JsonNode? sent;
        using (Actor.Use(from ?? Actor.Window))
            sent = await _service.DispatchAsync("concierge.send", id is null ? new JsonObject { ["text"] = text } : new JsonObject { ["text"] = text, ["id"] = id }, Ct);
        id = sent!["id"]!.GetValue<string>();
        await Wait.UntilAsync(() => { lock (_launched) return _launched.Count > before; }, "the turn");
        await Wait.UntilAsync(() => Get(id)["turn"] is null, "the turn's end");
        lock (_launched) return (id, (ConciergeTools)_launched[before].Tools!);
    }

    private JsonNode Get(string id) => _service.DispatchAsync("concierge.get", new JsonObject { ["id"] = id }, Ct).GetAwaiter().GetResult()!;

    private static JsonObject Step(string tool, JsonObject args) => new() { ["tool"] = tool, ["args"] = args };
    private static JsonObject TellStep(string instruction = "Write the help page") => Step("tell", new JsonObject { ["team"] = "beta", ["instruction"] = instruction });
    private JsonObject Plan(params JsonObject[] steps) => new() { ["after_deliverable"] = _deliverable, ["steps"] = new JsonArray([.. steps]) };

    private static Task<(string Text, bool IsError)> Record(ConciergeTools tools, JsonObject plan) => tools.CallToolAsync(ConciergePlans.RecordTool, plan, Ct);

    private async Task<(string Id, ConciergeTools Tools, JsonObject Plan)> Recorded(params JsonObject[] steps)
    {
        var (id, tools) = await PersonSays();
        var (text, isError) = await Record(tools, Plan(steps.Length == 0 ? [TellStep()] : steps));
        Assert.False(isError, text);
        return (id, tools, Get(id)["plan"]!.AsObject());
    }

    /// <summary>A plan with this one step is refused with these words, and nothing is kept.</summary>
    private async Task Refused(JsonObject step, params string[] says)
    {
        var (id, tools) = await PersonSays();
        var (text, isError) = await Record(tools, Plan(TellStep(), step));
        Assert.True(isError, text);
        Assert.StartsWith("refused: step 2 cannot be recorded: ", text);
        foreach (var words in says) Assert.Contains(words, text);
        Assert.Null(Get(id)["plan"]);
        Assert.Equal(0, Count("SELECT count(*) FROM concierge_plans WHERE conversation_id = $id;", id));
    }

    private long Count(string sql, string? id = null)
    {
        using var c = Db.Open(_f.Db.ConnectionString);
        return c.ScalarLong(sql, ("$id", id));
    }

    private void Exec(string sql)
    {
        using var c = Db.Open(_f.Db.ConnectionString);
        c.Exec(sql);
    }

    private JsonObject[] Pushed(string name)
    {
        lock (_pushes) return [.. _pushes.Where(p => p["event"]!.GetValue<string>() == name).Select(p => p["data"]!.AsObject())];
    }

    private List<ConciergeMessageRow> Updates(string id) => [.. _store.Messages(id).Where(m => m.Role == "update")];

    // ------------------------------------------------------------------ what a plan looks like

    [Fact]
    public async Task ATwoStepPlan_IsExactlyThisJson_InTheChatAndInTheEvent()
    {
        var (id, _, plan) = await Recorded(
            TellStep("Write the help page\nand link it"),
            Step("git_branches_delete", new JsonObject { ["team"] = "beta", ["branches"] = "old-b, old-a", ["remote"] = true }));

        var message = _store.Messages(id).Single(m => m.Role == "user");
        var row = new ConciergePlans(_store, _bus).Active(id)!;
        Assert.Equal((message.Id, message.At), (row.MessageId, row.AgreedAt));
        Assert.Equal(TimeSpan.FromHours(48), DateTimeOffset.Parse(row.ExpiresAt) - DateTimeOffset.Parse(row.CreatedAt));
        var expected = new JsonObject
        {
            ["id"] = row.Id,
            ["agreedAt"] = message.At,
            ["expiresAt"] = row.ExpiresAt,
            ["held"] = null,
            ["waitingFor"] = $"beta to finish deliverable {_deliverable}",
            ["steps"] = new JsonArray(
                new JsonObject
                {
                    ["n"] = 1, ["tool"] = "tell", ["team"] = "beta", ["text"] = "Tell its Manager: Write the help page",
                    ["detail"] = "Write the help page\nand link it", ["needs"] = null, ["state"] = "next",
                },
                new JsonObject
                {
                    ["n"] = 2, ["tool"] = "git_branches_delete", ["team"] = "beta", ["text"] = "Delete 2 branches in main and on origin: old-a, old-b",
                    ["detail"] = "Delete 2 branches in main and on origin: old-a, old-b", ["needs"] = "click", ["state"] = "later",
                }),
        };
        Assert.Equal(expected.ToJsonString(), plan.ToJsonString());
        var push = Assert.Single(Pushed("concierge.plan"));
        Assert.Equal(new JsonObject { ["conversationId"] = id, ["plan"] = expected.DeepClone() }.ToJsonString(), push.ToJsonString());
    }

    [Fact]
    public async Task AChatWithoutAPlan_SaysNull()
    {
        var (id, _) = await PersonSays();
        Assert.True(Get(id).AsObject().ContainsKey("plan"));
        Assert.Null(Get(id)["plan"]);
    }

    [Fact]
    public async Task ArgumentsAreKeptInOneForm_WhateverFormTheyCameIn()
    {
        async Task<string> Args(JsonObject step)
        {
            var (id, _, _) = await Recorded(step);
            return new ConciergePlans(_store, _bus).Active(id)!.Steps.Single().Args;
        }
        var text = await Args(Step("git_branches_delete", new JsonObject { ["remote"] = "true", ["branches"] = "b a,b", ["team"] = "BETA" }));
        var list = await Args(Step("git_branches_delete", new JsonObject { ["team"] = "beta", ["repo"] = "MAIN", ["branches"] = new JsonArray("a", "b"), ["remote"] = true }));
        Assert.Equal("""{"repo":"main","branches":["a","b"],"remote":true}""", text);
        Assert.Equal(text, list);
        Assert.Equal("""{"repo":"Site"}""", await Args(Step("git_prune", new JsonObject { ["team"] = "beta", ["repo"] = "site" })));
        Assert.Equal("""{"repo":"main","member":"Manager"}""", await Args(Step("git_branch_realign", new JsonObject { ["team"] = "beta", ["member"] = "manager" })));
        Assert.Equal("""{"instruction":"x"}""", await Args(Step("tell", new JsonObject { ["team"] = "beta", ["instruction"] = "x", ["follow_up"] = false })));
        Assert.Equal("{}", await Args(Step("team_pause", new JsonObject { ["team"] = "beta" })));
    }

    [Fact]
    public async Task ARenamedTeam_IsStillTheSameTeam()
    {
        var (id, _, _) = await Recorded(Step("team_resume", new JsonObject { ["team"] = "Alpha" }));
        await _bus.RenameTeamAsync(_f.TeamId, "Gamma", Ct);
        Assert.Equal("Gamma", Get(id)["plan"]!["steps"]![0]!["team"]!.GetValue<string>());
        var step = new ConciergePlans(_store, _bus).Active(id)!.Steps.Single();
        Assert.Equal((_f.TeamId, "Gamma"), (step.TeamId, step.Team));
    }

    [Fact]
    public async Task ALongLine_IsCutAt200_AndTheDetailIsWhole()
    {
        var instruction = new string('a', 8000);
        var (_, _, plan) = await Recorded(TellStep(instruction));
        var step = plan["steps"]![0]!;
        Assert.Equal(200, step["text"]!.GetValue<string>().Length);
        Assert.EndsWith("…", step["text"]!.GetValue<string>());
        Assert.Equal(instruction, step["detail"]!.GetValue<string>());
        await Refused(TellStep(instruction + "a"), "8001 characters");
    }

    // ------------------------------------------------------------------ who may record

    [Fact]
    public async Task ACloudViewer_AlsoWithFullAccess_RecordsNoPlan_AndStopsNoneWithTheTool()
    {
        var (id, _, _) = await Recorded();
        foreach (var viewer in new[] { Actor.CloudViewer("pat"), Actor.CloudViewer("pat", "read") })
        {
            var (_, tools) = await PersonSays(from: viewer, id: id);
            foreach (var (tool, args) in new[] { (ConciergePlans.RecordTool, Plan(TellStep())), (ConciergePlans.StopTool, new JsonObject()) })
            {
                var (text, isError) = await tools.CallToolAsync(tool, args, Ct);
                Assert.True(isError);
                Assert.Contains("not through the Cloud Link", text);
            }
        }
        Assert.Equal(1, Count("SELECT count(*) FROM concierge_plans WHERE state = 'active';"));
        Assert.Equal(1, Count("SELECT count(*) FROM concierge_plans;"));
    }

    [Fact]
    public async Task TheCompanion_AReviewAndAnApprovedCall_RecordNoPlan()
    {
        var (id, _) = await PersonSays();
        var message = _store.Messages(id).First(m => m.Role == "user").Id;
        var plans = new ConciergePlans(_store, _bus);
        ConciergeTools Tools(ConciergeTurn turn, string? chat, Actor? actor = null, bool companion = false, long? said = null) =>
            new(_bus, _store, Nothing, () => null, chat, null, Actions(turn), remote: false, turn, actor, companion) { Plans = plans, PersonMessageId = said };
        var person = new ConciergeTurn(id, byPerson: true, remote: false);
        ConciergeTools[] refused =
        [
            Tools(person, id, Actor.ExternalClient("cc"), said: message),
            Tools(person, id, companion: true, said: message),
            Tools(person, null, said: message),
            Tools(new ConciergeTurn(id, byPerson: false, remote: false), id, said: message),
            Tools(new ConciergeTurn(id, byPerson: false, remote: false, carriesOn: true), id, said: message),
            Tools(new ConciergeTurn(id, byPerson: true, remote: false) { Approved = ("git_prune", "k") }, id, said: message),
            Tools(person, id), // no message of the person known
        ];
        foreach (var tools in refused)
        {
            var (text, isError) = await Record(tools, Plan(TellStep()));
            Assert.True(isError, text);
            Assert.StartsWith("refused: plan_record", text);
            Assert.True((await tools.CallToolAsync(ConciergePlans.StopTool, [], Ct)).IsError);
        }
        Assert.Equal(0, Count("SELECT count(*) FROM concierge_plans;"));

        var (ok, failed) = await Record(Tools(person, id, said: message), Plan(TellStep()));
        Assert.False(failed, ok);
    }

    [Fact]
    public async Task TheAgentIsOfferedThePlanTools_AndCanCallThem()
    {
        var (id, tools) = await PersonSays();
        string[] Listed(bool withActions) => [.. ConciergeTools.Definitions(withActions).Select(t => t!["name"]!.GetValue<string>()).Where(ConciergePlans.Names.Contains)];
        Assert.True(ConciergePlans.Offered);
        Assert.Equal(["plan_record", "plan_next", "plan_stop"], Listed(withActions: true));
        Assert.Empty(Listed(withActions: false));
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "plan_record", ["arguments"] = Plan(TellStep()) } };
        var reply = await tools.HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        Assert.Contains("ok: recorded plan", reply.Json);
        Assert.NotNull(Get(id)["plan"]);
        Assert.DoesNotContain(Yawble.Core.Companion.CompanionTools.Definitions(Yawble.Core.Companion.CompanionLevel.Destructive), t => ConciergePlans.Names.Contains(t!["name"]!.GetValue<string>()));
    }

    // ------------------------------------------------------------------ the limits

    [Fact]
    public async Task StepsAndHoursHaveLimits()
    {
        var (id, tools) = await PersonSays();
        async Task No(JsonObject plan, string says)
        {
            var (text, isError) = await Record(tools, plan);
            Assert.True(isError, text);
            Assert.Contains(says, text);
            Assert.Null(Get(id)["plan"]);
        }
        JsonObject Hours(JsonNode hours) { var p = Plan(TellStep()); p["hours"] = hours; return p; }

        await No(Plan(), "'steps' is a list of 1 to 10");
        await No(Plan([.. Enumerable.Range(0, 11).Select(_ => TellStep())]), "at most 10 steps");
        foreach (var hours in new JsonNode[] { 0, 169, 1.5, "soon" }) await No(Hours(hours), "from 1 to 168");
        var extra = Plan(TellStep());
        extra["confirm"] = "x";
        await No(extra, "has no 'confirm'");

        foreach (var hours in new[] { 1, 168 })
        {
            var (text, isError) = await Record(tools, Hours(hours));
            Assert.False(isError, text);
            var row = new ConciergePlans(_store, _bus).Active(id)!;
            Assert.Equal(TimeSpan.FromHours(hours), DateTimeOffset.Parse(row.ExpiresAt) - DateTimeOffset.Parse(row.CreatedAt));
        }
        var (ten, tenFailed) = await Record(tools, Plan([.. Enumerable.Range(0, 10).Select(_ => TellStep())]));
        Assert.False(tenFailed, ten);
        Assert.Equal(["next", .. Enumerable.Repeat("later", 9)], Get(id)["plan"]!["steps"]!.AsArray().Select(s => s!["state"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ThePlanWaitsForAnOpenDeliverableOfATeamHere()
    {
        var (id, tools) = await PersonSays();
        async Task No(JsonNode? after, string says)
        {
            var plan = Plan(TellStep());
            plan["after_deliverable"] = after;
            var (text, isError) = await Record(tools, plan);
            Assert.True(isError, text);
            Assert.Contains(says, text);
            Assert.Null(Get(id)["plan"]);
        }
        await No(null, "'after_deliverable' is required");
        await No("the one of beta", "'after_deliverable' is required");
        await No(999_999, "there is no deliverable 999999");
        await _bus.CloseDeliverableAsync("beta", _deliverable, null, Ct);
        await No(_deliverable, "do the step now");
    }

    // ------------------------------------------------------------------ what a step may be

    [Theory]
    [InlineData("git_pr_merge")]
    [InlineData("release_computer_setup")]
    [InlineData("team_delete")]
    [InlineData("deliverable_close")]
    [InlineData("plan_record")]
    [InlineData("answer")]
    [InlineData("no_such_tool")]
    public Task AToolThatIsNotOnTheList_IsRefused(string tool) =>
        Refused(Step(tool, new JsonObject { ["team"] = "beta" }), $"'{tool}' cannot be a step of a plan");

    [Fact]
    public async Task AStepWithAnArgumentItMayNotHave_IsRefused()
    {
        static JsonObject With(string tool, string key, JsonNode value, JsonObject args) { args["team"] = "beta"; args[key] = value; return Step(tool, args); }
        await Refused(With("tell", "images", "a.png", new() { ["instruction"] = "x" }), "no images");
        await Refused(With(ConciergeHostTasks.RunTool, "runAnyway", true, new() { ["task"] = "build", ["reason"] = "r" }), "no runAnyway");
        await Refused(With("git_prune", "confirm", "abc", []), "never carries 'confirm'");
        await Refused(With("backlog_dispatch", "new_team", "delta", new() { ["item"] = "B1" }), "to an existing team only");
        await Refused(With("team_pause", "reason", "why", []), "has no 'reason'");
        await Refused(new JsonObject { ["tool"] = "tell" }, "'args' is the object");
        await Refused(new JsonObject { ["tool"] = "team_pause", ["args"] = new JsonObject { ["team"] = "beta" }, ["when"] = "later" }, "a step has no 'when'");
    }

    [Fact]
    public async Task AnArgumentThatIsNotKnownYet_IsRefused()
    {
        await Refused(Step("tell", new JsonObject { ["team"] = "beta", ["instruction"] = null }), "'instruction' is not known yet");
        await Refused(TellStep("<what beta says>"), "'instruction' is not known yet");
        await Refused(TellStep("TBD"), "'instruction' is not known yet");
        await Refused(Step("tell", new JsonObject { ["team"] = "beta" }), "'instruction' is required");
        await Refused(Step("git_branches_delete", new JsonObject { ["team"] = "beta", ["branches"] = "fix-<number>" }), "'branches' is not known yet");
        await Refused(Step("git_branches_delete", new JsonObject { ["team"] = "beta", ["branches"] = new JsonArray() }), "names at least one branch");
        await Refused(Step("git_branch_realign", new JsonObject { ["team"] = "beta" }), "'member' is required");
        await Recorded(TellStep("Make List<string> the return type")); // only a text that is nothing but a stand-in counts
    }

    [Fact]
    public async Task ATeamARepositoryAMemberOrAnItemThatIsNotThere_IsRefused()
    {
        await Refused(Step("team_pause", new JsonObject { ["team"] = "nobody" }), "there is no team 'nobody'");
        await Refused(Step("git_prune", new JsonObject { ["team"] = "beta", ["repo"] = "nope" }), "has no repository 'nope'");
        await Refused(Step("git_branch_realign", new JsonObject { ["team"] = "beta", ["member"] = "Zoe" }), "has no member 'Zoe'");
        await Refused(Step("backlog_dispatch", new JsonObject { ["team"] = "beta", ["item"] = "b8" }), "there is no backlog item B008");
        Exec("UPDATE teams SET archived_at = 'then' WHERE name = 'Alpha';");
        await Refused(Step("team_pause", new JsonObject { ["team"] = "Alpha" }), "Alpha is archived");
    }

    [Fact]
    public async Task ABacklogItem_IsDispatchedOnlyWhenItIsReady()
    {
        Exec("INSERT INTO backlog_items (id, title, position, created_at, updated_at, state) VALUES (7, 'Dark mode', 1, 't', 't', 'pending');");
        JsonObject Item() => Step("backlog_dispatch", new JsonObject { ["team"] = "beta", ["item"] = "b7" });
        await Refused(Item(), "B007 is not marked ready");
        Exec("UPDATE backlog_items SET state = 'ready';");
        var (id, _, plan) = await Recorded(Item());
        Assert.Equal("Dispatch B007 \"Dark mode\" to its Manager", plan["steps"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("""{"item":"B007"}""", new ConciergePlans(_store, _bus).Active(id)!.Steps.Single().Args);
        Exec("UPDATE backlog_items SET archived_at = 't';");
        await Refused(Item(), "B007 is archived");
    }

    // ------------------------------------------------------------------ programs

    private static JsonObject Run(string task, string reason = "the person asked for it", JsonObject? values = null)
    {
        var args = new JsonObject { ["team"] = "Alpha", ["task"] = task, ["reason"] = reason };
        if (values is not null) args["values"] = values;
        return Step(ConciergeHostTasks.RunTool, args);
    }

    private static JsonObject Ask(Action<JsonObject>? change = null)
    {
        var args = new JsonObject
        {
            ["team"] = "Alpha", ["program"] = StandInTask.ProgramName, ["args"] = new JsonArray(StandInTask.ScriptArgument, "scripts/run.task"), ["reason"] = "check the page",
        };
        change?.Invoke(args);
        return Step(ConciergeHostTasks.RequestTool, args);
    }

    [Fact]
    public async Task AProgramStep_ShowsTheWholeCommand_AndNeedsAClickUnlessItIsAlwaysAllowed()
    {
        await _f.SaveAsync(_f.Def("build"));
        var command = $"{StandInTask.ProgramName} {StandInTask.ScriptArgument} scripts/run.task";
        var (_, _, plan) = await Recorded(Run("build"), Ask());
        var steps = plan["steps"]!.AsArray();
        Assert.Equal("Run build", steps[0]!["text"]!.GetValue<string>());
        Assert.Equal($"Run {command}", steps[1]!["text"]!.GetValue<string>());
        Assert.Equal($"{command}\nRuns in: main\nReason: the person asked for it", steps[0]!["detail"]!.GetValue<string>());
        Assert.Equal($"{command}\nRuns in: main\nReason: check the page", steps[1]!["detail"]!.GetValue<string>());
        Assert.All(steps, s => Assert.Equal("click", s!["needs"]!.GetValue<string>()));

        // Always allowed: the listed name, and the same command asked for as a request, run without a question.
        var asked = await _f.Request("build");
        await _f.Finish(await _f.Svc.ApproveAsync(asked.AskId!.Value, always: true, Ct));
        (_, _, plan) = await Recorded(Run("build"), Ask());
        Assert.All(plan["steps"]!.AsArray(), s => Assert.Null(s!["needs"]));
        Assert.Empty(_f.Svc.Store.PendingAsks(_f.TeamId)); // recording asks for nothing and lists nothing
        Assert.Single(_f.Svc.Store.Tasks(_f.TeamId));
    }

    [Fact]
    public async Task AProgramsNameAndValuesAreCheckedWhenItIsRecorded()
    {
        await _f.SaveAsync(_f.Def("test", args: a => a.Add("{which}")) with { Params = [new TaskParam("which", ParamKinds.Choice) { Choices = ["all", "changed"] }] });
        await Refused(Run("nope"), "no program named 'nope'");
        await Refused(Run("test"), "no value was given for");
        await Refused(Run("test", values: new() { ["which"] = "some" }), "not one of its choices");
        await Refused(Run("test", values: new() { ["which"] = "{{later}}" }), "'which' is not known yet");
        await Refused(Ask(a => a["command"] = "x y"), "never one command line");
        await Refused(Ask(a => a["args"] = new JsonArray("--ref=<commit>")), "'args' is not known yet");
        await Refused(Ask(a => a["repo"] = "nope"), "is not a repository of this team");
        var (_, _, plan) = await Recorded(Run("test", values: new() { ["which"] = "all" }));
        Assert.Equal("Run test with which = all", plan["steps"]![0]!["text"]!.GetValue<string>());
        Assert.Contains("\nValues: which = all\n", plan["steps"]![0]!["detail"]!.GetValue<string>());
    }

    [Fact]
    public async Task AReleaseOrADeploy_IsNeverAStep_WhereverTheWordIs()
    {
        const string no = "a plan never does one";
        await _f.SaveAsync(_f.Def("site-deploy"));
        await Refused(Run("site-deploy"), no, "\"deploy\"");
        await _f.SaveAsync(_f.Def("build") with { Description = "Publishes the site" });
        await Refused(Run("build"), no);
        await Refused(Ask(), no); // the same command: it would run as that entry
        await _f.SaveAsync(_f.Def("build") with { Description = "Builds the site" });
        await Refused(Run("build", "then roll back"), no, "\"roll back\"");
        await Refused(Ask(a => a["name"] = "promoteBuild"), no);
        await Refused(Ask(a => a["program"] = "scripts/deployProd.cmd"), no);
        await Refused(Ask(a => a["args"] = new JsonArray("--env", "x", "SHIP_IT")), no);
        await Refused(Ask(a => a["folder"] = "tools/release"), no);
        await _f.SaveAsync(_f.Def("other") with { OsCommands = new Dictionary<string, OsCommand> { ["linux"] = new("make", ["deploy"]), ["macos"] = new("make", ["deploy"]) } });
        await Refused(Run("other"), no); // also the command of another system
        await Recorded(Run("build"));
    }

    [Theory]
    [InlineData("deploy.ps1", "deploy")]
    [InlineData("scripts\\redeployAll", "redeploy")]
    [InlineData("DEPLOYED", "deployed")]
    [InlineData("HTTPDeploy", "deploy")]
    [InlineData("pre-release_v2", "release")]
    [InlineData("release2", "release")]
    [InlineData("dotnet build -c Release", "release")] // a harmless one that is caught: the person asks for it themselves
    [InlineData("npm run roll-back", "roll back")]
    [InlineData("rollback", "rollback")]
    [InlineData("shipping", "shipping")]
    [InlineData("relationship membership", null)]
    [InlineData("powershell -NoProfile -ExecutionPolicy Bypass -File scripts\\test-ref.ps1 -Ref {commit} -Only core", null)]
    [InlineData("node plans-shots.cjs --cloud-dist work\\cloud-fixed\\web\\dist --channel msedge", null)]
    [InlineData("deployprod", null)] // no border between the words: not recognised
    [InlineData("", null)]
    public void AReleaseWord_IsAWholeWord_AlsoInsideAName(string text, string? word) => Assert.Equal(word, ConciergePlans.ReleaseWord([null, text]));

    // ------------------------------------------------------------------ replaced and stopped

    [Fact]
    public async Task ANewPlanReplacesTheChatsOldOne_AndSaysSo_AndAnotherChatKeepsItsOwn()
    {
        var (other, _, otherPlan) = await Recorded(TellStep("Other"));
        var (id, tools, first) = await Recorded(TellStep("First `one`"), Step("team_pause", new JsonObject { ["team"] = "beta" }));

        // A plan that cannot be recorded replaces nothing.
        Assert.True((await Record(tools, Plan(Step("answer", [])))).IsError);
        Assert.Equal(first["id"]!.GetValue<long>(), Get(id)["plan"]!["id"]!.GetValue<long>());
        Assert.Empty(Updates(id));

        var (text, isError) = await Record(tools, Plan(TellStep("Second")));
        Assert.False(isError, text);
        Assert.Equal("Second", Get(id)["plan"]!["steps"]![0]!["detail"]!.GetValue<string>());
        Assert.Equal("replaced", new ConciergePlans(_store, _bus).Get(first["id"]!.GetValue<long>())!.State);
        var update = Assert.Single(Updates(id));
        Assert.Equal("blocked", update.Kind);
        Assert.Equal("The plan was replaced by a new one. Not done:\n\n```\n1. beta: Tell its Manager: First 'one'\n2. beta: Pause the team: its work waits until it is resumed\n```", update.Text);
        Assert.Equal(update.Id, Assert.Single(Pushed("concierge.update"))["message"]!["id"]!.GetValue<long>());

        Assert.Equal(otherPlan.ToJsonString(), Get(other)["plan"]!.ToJsonString());
        Assert.Empty(Updates(other));
    }

    [Fact]
    public async Task TheToolStopsThePlan_AndAChatWithoutOneHasNothingToStop()
    {
        var (id, tools, _) = await Recorded();
        var (text, isError) = await tools.CallToolAsync(ConciergePlans.StopTool, [], Ct);
        Assert.False(isError, text);
        Assert.Null(Get(id)["plan"]);
        Assert.Equal("The plan was stopped. Not done:\n\n```\n1. beta: Tell its Manager: Write the help page\n```", Assert.Single(Updates(id)).Text);
        var push = Pushed("concierge.plan")[^1];
        Assert.Equal($$"""{"conversationId":"{{id}}","plan":null}""", push.ToJsonString());
        Assert.True((await tools.CallToolAsync(ConciergePlans.StopTool, [], Ct)).IsError);
        Assert.Single(Updates(id));
    }

    [Fact]
    public async Task TheCallStopsThePlan_AlsoFromTheCloud_ButOnlyThatPlanOfThatChat()
    {
        var (id, _, plan) = await Recorded();
        var (other, _) = await PersonSays();
        async Task<string> Stop(string chat, long planId)
        {
            using var acting = Actor.Use(Actor.CloudViewer("pat"));
            return (await _service.DispatchAsync("concierge.planStop", new JsonObject { ["id"] = chat, ["planId"] = planId }, Ct))!.ToJsonString();
        }
        var planId = plan["id"]!.GetValue<long>();
        Assert.Equal("""{"stopped":false}""", await Stop(id, planId + 1));
        Assert.Equal("""{"stopped":false}""", await Stop(other, planId));
        Assert.NotNull(Get(id)["plan"]);
        Assert.Equal("""{"stopped":true}""", await Stop(id, planId));
        Assert.Null(Get(id)["plan"]);
        Assert.Equal("""{"stopped":false}""", await Stop(id, planId)); // it ends once
        Assert.Single(Updates(id));
        await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => _service.DispatchAsync("concierge.planStop", new JsonObject { ["id"] = id }, Ct));
        Assert.True(Yawble.Core.Link.RemoteAccess.Kinds.ContainsKey("concierge.planStop"));
    }

    // ------------------------------------------------------------------ keeping and deleting

    [Fact]
    public async Task ThePlanIsThereAgainAfterARestart()
    {
        var (id, _, plan) = await Recorded(TellStep(), Step("git_prune", new JsonObject { ["team"] = "beta" }));
        _approvals.Dispose();
        _store = new ConciergeStore(_f.Db.ConnectionString);
        _service = Service();
        Assert.Equal(plan.ToJsonString(), Get(id)["plan"]!.ToJsonString());
    }

    [Fact]
    public async Task DeletingTheChatDeletesItsPlan_AndNoOther()
    {
        var (other, _, _) = await Recorded();
        var (id, _, _) = await Recorded(TellStep(), TellStep("again"));
        Assert.True((await _service.DispatchAsync("concierge.delete", new JsonObject { ["id"] = id }, Ct))!["deleted"]!.GetValue<bool>());
        Assert.Equal(1, Count("SELECT count(*) FROM concierge_plans;"));
        Assert.Equal(1, Count("SELECT count(*) FROM concierge_plan_steps;"));
        Assert.NotNull(Get(other)["plan"]);
        Assert.Equal($$"""{"conversationId":"{{id}}","plan":null}""", Pushed("concierge.plan")[^1].ToJsonString());
        Assert.Single(Pushed("concierge.plan"), p => p["plan"] is null); // told once
    }

    [Fact]
    public async Task DeletingTheChatWhileAStepsListIsMade_LeavesNoRequestWaiting()
    {
        var (id, tools, _) = await Recorded(Step("git_prune", new JsonObject { ["team"] = "beta" }));
        var plans = tools.Plans!;
        Assert.True(plans.MakeDue(plans.Active(id)!.Id));
        var made = false;
        await plans.NextAsync(id, null, _service.Actions, async (call, _) =>
        {
            Assert.True((await _service.DispatchAsync("concierge.delete", new JsonObject { ["id"] = id }, Ct))!["deleted"]!.GetValue<bool>());
            call.Request = _approvals.Request(id, "git_prune", new JsonObject(), "the list", "key", null, "beta");
            made = _approvals.Pending().Count == 1;
            return ("NOT DONE.", false);
        }, Ct);
        Assert.True(made);
        Assert.Empty(_approvals.Pending());
    }

    [Fact]
    public async Task AnEndThatCannotBePosted_LeavesThePlanActive()
    {
        var (id, _, plan) = await Recorded();
        Exec("CREATE TRIGGER no_updates BEFORE INSERT ON concierge_messages WHEN NEW.role = 'update' BEGIN SELECT RAISE(ABORT, 'no updates'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => _service.DispatchAsync("concierge.planStop", new JsonObject { ["id"] = id, ["planId"] = plan["id"]!.GetValue<long>() }, Ct));
        Assert.Equal(plan.ToJsonString(), Get(id)["plan"]!.ToJsonString());
    }
}
