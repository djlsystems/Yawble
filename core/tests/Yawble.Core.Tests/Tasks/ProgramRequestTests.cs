using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// A request to run a program: the Concierge or a team's Manager names a program, its arguments, where it runs and why,
/// and the person answers. Until then nothing is allowed; "Don't allow" leaves nothing behind; "Always allow" covers the
/// exact command and the files it names, and asks again when either changes. Every program here is the test program's
/// own stand-in (<see cref="StandInTask"/>): no system program starts.
/// </summary>
[Trait("Speed", "Slow")]
public class ProgramRequestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Manager = "Alpha/Manager";

    private static ProgramRequest Script(string script = "scripts/run.task", string? repo = null, string? folder = null, string reason = "Publish the site you asked for.") =>
        new(StandInTask.ProgramName, [StandInTask.ScriptArgument, script], repo, folder, reason);

    private static Task<TaskRequestResult> Ask(TaskFixture f, ProgramRequest? r = null, string by = Manager, string kind = "manager") =>
        f.Svc.RequestProgramAsync(f.TeamId, r ?? Script(), by, kind, 1, 7, Ct);

    private static async Task<TaskRequestResult> Allow(TaskFixture f, long askId, bool always = false, Actor? who = null)
    {
        using (Actor.Use(who ?? Actor.Window)) return await f.Svc.ApproveAsync(askId, always, Ct);
    }

    private static JsonNode Detail(TaskFixture f, long askId) => JsonNode.Parse(f.Svc.Store.Ask(askId)!.DetailJson!)!;

    // ------------------------------------------------------------------ the request

    [Fact]
    public async Task ARequestRunsNothing_AllowsNothing_AndShowsExactlyWhatWouldRun()
    {
        using var f = new TaskFixture();
        var asked = await Ask(f, Script() with { Name = "publish", TimeoutSeconds = 90 });

        Assert.Equal(RequestKind.Asked, asked.Kind);
        var entry = Assert.Single(f.Svc.Store.Tasks(f.TeamId));
        Assert.Equal("publish", entry.Def.Name);
        Assert.Equal(TaskOrigins.Request, entry.Origin);
        Assert.Equal(Manager, entry.AskedBy);
        Assert.Equal("Publish the site you asked for.", entry.Reason);
        Assert.False(entry.Allowed);
        Assert.False(entry.Confirmed);
        Assert.Null(f.Svc.Store.Approval(entry.Id));
        Assert.Empty(f.Svc.Store.Runs(entry.Id));

        var ask = Assert.Single(f.Svc.Store.PendingAsks(f.TeamId));
        Assert.Equal("Publish the site you asked for.", ask.Reason);
        var d = Detail(f, ask.Id);
        Assert.True(Path.IsPathFullyQualified(d["program"]!.GetValue<string>())); // the resolved full path, not the name asked for
        Assert.Equal([StandInTask.ScriptArgument, "scripts/run.task"], d["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray());
        Assert.Equal(Path.GetFullPath(f.Repo), d["workdir"]!.GetValue<string>());
        Assert.Equal(90, d["timeout_s"]!.GetValue<int>());
        Assert.Equal("repo", d["place"]!.GetValue<string>());
        Assert.Equal("main", d["repo"]!.GetValue<string>());
        Assert.Equal("main", d["branch"]!.GetValue<string>());
        Assert.Equal(["scripts/run.task"], d["scripts"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray());
        Assert.Equal("manager", d["asker"]!.GetValue<string>());
        Assert.Equal("request", d["origin"]!.GetValue<string>());
        Assert.False(d["standingApproval"]!.GetValue<bool>());
        Assert.EndsWith(StandInTask.ScriptArgument + " scripts/run.task", HostTaskRpc.AskTitle(ask)); // the bell's line
    }

    [Fact]
    public async Task TheSameRequestAgainJoinsTheWaitingOne()
    {
        using var f = new TaskFixture();
        var first = await Ask(f);
        var again = await Ask(f);

        Assert.Equal(RequestKind.AlreadyWaiting, again.Kind);
        Assert.Equal(first.AskId, again.AskId);
        Assert.Single(f.Svc.Store.Tasks(f.TeamId));
        Assert.Single(f.Svc.Store.PendingAsks(f.TeamId));
    }

    [Fact]
    public async Task NotAllowed_LeavesNothingAllowedAndNothingListed_AndTheAskerIsTold()
    {
        using var f = new TaskFixture();
        var asked = await Ask(f);
        using (Actor.Use(Actor.Window)) await f.Svc.DeclineAsync(asked.AskId!.Value, "not today", Ct);

        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));
        Assert.Empty(f.Svc.Store.PendingAsks(f.TeamId));
        TaskWake wake;
        lock (f.Wakes) wake = Assert.Single(f.Wakes);
        Assert.Equal(Manager, wake.Member);
        Assert.Contains("not today", wake.Text);
        Assert.Null(wake.Run);

        // The same command asked again at once is refused before it reaches the person, and nothing is stored.
        var again = await Ask(f);
        Assert.Equal(RequestKind.Refused, again.Kind);
        Assert.Contains("did not allow this program a moment ago", again.Text);
        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));
        Assert.Empty(f.Svc.Store.PendingAsks(f.TeamId));
    }

    [Fact]
    public async Task AllowOnce_RunsIt_AndTheNextRequestAsksAgain()
    {
        using var f = new TaskFixture();
        var asked = await Ask(f);
        var run = await f.Finish(await Allow(f, asked.AskId!.Value));

        Assert.Equal(0, run.ExitCode);
        Assert.Equal(Manager, run.RequestedBy);
        var entry = Assert.Single(f.Svc.Store.Tasks(f.TeamId));
        Assert.True(entry.Allowed);
        Assert.True(entry.Confirmed);
        Assert.Null(f.Svc.Store.Approval(entry.Id));
        lock (f.Wakes) Assert.Contains(f.Wakes, w => w.Run is not null && w.Text.Contains("exit 0") && w.Tail!.Contains("hello"));

        var next = await Ask(f);
        Assert.Equal(RequestKind.Asked, next.Kind);
        Assert.Single(f.Svc.Store.Tasks(f.TeamId)); // the same entry, asked for again
    }

    [Fact]
    public async Task AlwaysAllow_RunsTheSameRequestWithoutAsking_UntilTheScriptChanges()
    {
        using var f = new TaskFixture();
        var asked = await Ask(f);
        await f.Finish(await Allow(f, asked.AskId!.Value, always: true));

        var covered = await Ask(f, Script(reason: "Publish again."));
        Assert.Equal(RequestKind.Started, covered.Kind);
        await f.Finish(covered);
        Assert.Empty(f.Svc.Store.PendingAsks(f.TeamId));

        // Other arguments are another command: the person is asked.
        var other = await Ask(f, new ProgramRequest(StandInTask.ProgramName, [StandInTask.ScriptArgument, "scripts/run.task", "--all"], null, null, "Publish everything."));
        Assert.Equal(RequestKind.Asked, other.Kind);
        using (Actor.Use(Actor.Window)) await f.Svc.DeclineAsync(other.AskId!.Value, null, Ct);

        // The script's contents changed on the base branch: the person is asked again, and the card says what changed.
        f.Write(f.ScriptPath, "print changed");
        f.Commit("changed");
        var changed = await Ask(f);
        Assert.Equal(RequestKind.Asked, changed.Kind);
        var d = Detail(f, changed.AskId!.Value);
        Assert.True(d["standingApproval"]!.GetValue<bool>());
        Assert.Contains(d["changed"]!["files"]!.AsArray(), x => x!["path"]!.GetValue<string>() == "scripts/run.task" && x["change"]!.GetValue<string>() == "changed");
    }

    // ------------------------------------------------------------------ refused before it reaches the person

    [Fact]
    public async Task AShellLine_APlaceThatIsNotTheTeams_AndADirtyCheckout_AreRefused_AndNothingIsStored()
    {
        using var f = new TaskFixture();
        var elsewhere = Directory.CreateDirectory(Path.Combine(f.Db.Dir, "elsewhere")).FullName;

        await Assert.ThrowsAsync<ArgumentException>(() => Ask(f, new ProgramRequest("bash", ["-c", "echo hi"], null, null, "A reason.")));
        await Assert.ThrowsAsync<ArgumentException>(() => Ask(f, new ProgramRequest("cmd", ["/c", "echo hi"], null, null, "A reason.")));
        await Assert.ThrowsAsync<ArgumentException>(() => Ask(f, Script(reason: " ")));
        await Assert.ThrowsAsync<ArgumentException>(() => Ask(f, Script() with { TimeoutSeconds = 5 }));

        var outside = await Ask(f, Script(folder: elsewhere));
        Assert.Equal(RequestKind.Refused, outside.Kind);
        Assert.Contains("is not one of this team's folders", outside.Text);

        var missing = await Ask(f, new ProgramRequest("no-such-program-anywhere", [], null, null, "A reason."));
        Assert.Equal(RequestKind.Refused, missing.Kind);

        f.Write("untracked.txt", "x");
        var dirty = await Ask(f);
        Assert.Equal(RequestKind.Refused, dirty.Kind);
        Assert.Contains("clean checkout", dirty.Text);

        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));
        Assert.Empty(f.Svc.Store.PendingAsks(f.TeamId));
    }

    [Fact]
    public async Task AFullPathInsideARepositoryIsThatRepositorysFolder_SoItsRuleAndItsEntryApply()
    {
        using var f = new TaskFixture();
        var byPath = await Ask(f, Script(script: "run.task", folder: Path.Combine(f.Repo, "scripts")));
        Assert.Equal(RequestKind.Asked, byPath.Kind);
        var entry = Assert.Single(f.Svc.Store.Tasks(f.TeamId));
        Assert.Equal("main", entry.Def.Repo);
        Assert.Equal("scripts", entry.Def.Workdir);
        Assert.Null(entry.Def.Folder);

        var byName = await Ask(f, Script(script: "run.task", repo: "main", folder: "scripts"));
        Assert.Equal(RequestKind.AlreadyWaiting, byName.Kind);
        Assert.Single(f.Svc.Store.Tasks(f.TeamId));
    }

    // ------------------------------------------------------------------ a folder of the team outside every repository

    [Fact]
    public async Task InATeamFolder_TheFilesTheCommandNamesArePinnedByTheirBytes()
    {
        using var f = new TaskFixture();
        var folder = Directory.CreateDirectory(Path.Combine(f.Db.Dir, "team-data")).FullName;
        f.Svc.TeamFoldersOf = _ => [folder];
        var steps = Path.Combine(folder, "steps.task");
        File.WriteAllText(steps, "print from the folder\n");

        var asked = await Ask(f, Script(script: "steps.task", folder: folder));
        Assert.Equal(RequestKind.Asked, asked.Kind);
        var d = Detail(f, asked.AskId!.Value);
        Assert.Equal("folder", d["place"]!.GetValue<string>());
        Assert.Equal(folder, d["workdir"]!.GetValue<string>());
        Assert.Equal([steps], d["pinned"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var run = await f.Finish(await Allow(f, asked.AskId.Value, always: true));
        Assert.Equal(0, run.ExitCode);
        lock (f.Wakes) Assert.Contains(f.Wakes, w => w.Tail?.Contains("from the folder") == true);
        var covered = await Ask(f, Script(script: "steps.task", folder: folder));
        Assert.Equal(RequestKind.Started, covered.Kind);
        await f.Finish(covered);

        // An agent that can write the folder changes the file: "always" no longer covers it.
        File.WriteAllText(steps, "print something else\n");
        var changed = await Ask(f, Script(script: "steps.task", folder: folder));
        Assert.Equal(RequestKind.Asked, changed.Kind);
        Assert.Contains(Detail(f, changed.AskId!.Value)["changed"]!["files"]!.AsArray(), x => x!["path"]!.GetValue<string>() == steps);

        // The file changes between the request and the answer: nothing runs, a fresh request replaces the stale one.
        File.WriteAllText(steps, "print a third thing\n");
        var stale = await Allow(f, changed.AskId.Value, always: true);
        Assert.Equal(RequestKind.Asked, stale.Kind);
        Assert.NotEqual(changed.AskId, stale.AskId);
    }

    [Fact]
    public async Task ARepositorysFileIsNotRunFromOutsideItsRepository()
    {
        using var f = new TaskFixture();
        var folder = Directory.CreateDirectory(Path.Combine(f.Db.Dir, "team-data")).FullName;
        f.Svc.TeamFoldersOf = _ => [folder];

        var asked = await Ask(f, Script(script: Path.Combine(f.Repo, "scripts", "run.task"), folder: folder));
        Assert.Equal(RequestKind.Refused, asked.Kind);
        Assert.Contains("run only from that repository", asked.Text);
        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));
    }

    // ------------------------------------------------------------------ what the person set up before

    [Fact]
    public async Task ARequestForACommandThePersonSetUpIsThatEntry_AndItStillRunsByItsName()
    {
        using var f = new TaskFixture();
        var mine = await f.SaveAsync(f.Def("deploy"));
        Assert.Equal(TaskOrigins.Person, mine.Origin);
        Assert.True(mine.Allowed);

        var asked = await Ask(f);
        Assert.Equal(RequestKind.Asked, asked.Kind);
        Assert.Equal("deploy", Assert.Single(f.Svc.Store.PendingAsks(f.TeamId)).TaskName);
        using (Actor.Use(Actor.Window)) await f.Svc.DeclineAsync(asked.AskId!.Value, null, Ct);
        Assert.Equal("deploy", Assert.Single(f.Svc.Store.Tasks(f.TeamId)).Def.Name); // the person's entry stays

        using var later = new TaskFixture();
        await later.SaveAsync(later.Def("deploy"));
        var byName = await later.Request("deploy");
        Assert.Equal(RequestKind.Asked, byName.Kind);
        await later.Finish(await Allow(later, byName.AskId!.Value, always: true));
        Assert.Equal(RequestKind.Started, (await Ask(later)).Kind); // "always" on the entry covers the request for the same command
    }

    [Fact]
    public async Task AnEntryLeftWaitingWithNoRequestIsRemovedWhenTheAppStarts()
    {
        using var f = new TaskFixture();
        var asked = await Ask(f);
        f.Svc.Store.CloseAsk(asked.AskId!.Value, "declined", "stale: the app closed", null);
        Assert.Single(f.Svc.Store.Tasks(f.TeamId));

        f.Svc.Recover();
        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));
    }

    // ------------------------------------------------------------------ the Cloud Link

    [Fact]
    public async Task OverTheCloudLink_AProgramAnAgentAskedForIsAllowedOnlyUnderTheRuleForDefiningOne()
    {
        using var f = new TaskFixture();
        var asked = await Ask(f);
        var viewer = Actor.CloudViewer("remote");

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Allow(f, asked.AskId!.Value, who: viewer));
        Assert.Contains("on the computer itself", refused.Message);
        Assert.Single(f.Svc.Store.PendingAsks(f.TeamId)); // it still waits
        // Run now is no way around the request: not from the site, and not at the computer before the request is answered.
        var name = f.Svc.Store.Tasks(f.TeamId)[0].Def.Name;
        using (Actor.Use(viewer)) await Assert.ThrowsAsync<ArgumentException>(() => f.Svc.RunNowAsync(f.TeamId, name, Ct));
        using (Actor.Use(Actor.Window)) await Assert.ThrowsAsync<ArgumentException>(() => f.Svc.RunNowAsync(f.TeamId, name, Ct));
        Assert.Empty(f.Svc.Store.Runs(f.Svc.Store.Tasks(f.TeamId)[0].Id));

        // Allowed once at the computer: the entry is the person's from then on, and the next request is answered from the site as today.
        await f.Finish(await Allow(f, asked.AskId!.Value));
        var next = await Ask(f);
        await f.Finish(await Allow(f, next.AskId!.Value, who: viewer));

        // With host terminals allowed for the Cloud Link, a viewer may define a program, so it may allow an agent's.
        using var g = new TaskFixture();
        g.Svc.CloudMayDefine = () => true;
        var there = await Ask(g);
        await g.Finish(await Allow(g, there.AskId!.Value, who: viewer));
        Assert.False(g.Svc.Store.Tasks(g.TeamId)[0].Confirmed);
        // Allowed from the site only: with host terminals off again, the site can neither run it nor allow the next request.
        g.Svc.CloudMayDefine = () => false;
        var gName = g.Svc.Store.Tasks(g.TeamId)[0].Def.Name;
        using (Actor.Use(viewer)) await Assert.ThrowsAsync<ArgumentException>(() => g.Svc.RunNowAsync(g.TeamId, gName, Ct));
        var again = await Ask(g);
        await Assert.ThrowsAsync<ArgumentException>(() => Allow(g, again.AskId!.Value, who: viewer));
    }

    // ------------------------------------------------------------------ a secret from a Connection

    [Fact]
    public async Task ASecretIsNamedByItsConnection_NeverByAValue()
    {
        using var f = new TaskFixture(withConnections: true);
        var connection = f.Conns!.Save(null, "Azure", [new Yawble.Core.Connections.ConnectionField("token", "Token", true, null)],
            new Dictionary<string, string> { ["token"] = "s3cr3t-value-123456" });

        var unknown = await Assert.ThrowsAsync<ArgumentException>(() => Ask(f, Script() with { Secret = ("Nowhere", "token", "DEPLOY_TOKEN") }));
        Assert.Contains("no Connection named 'Nowhere'", unknown.Message);

        var asked = await Ask(f, Script() with { Secret = ("azure", "token", "DEPLOY_TOKEN") });
        Assert.Equal(RequestKind.Asked, asked.Kind);
        var raw = f.Svc.Store.Ask(asked.AskId!.Value)!.DetailJson!;
        Assert.DoesNotContain("s3cr3t", raw);
        var secret = Assert.Single(JsonNode.Parse(raw)!["secrets"]!.AsArray())!;
        Assert.Equal("Azure", secret["connection"]!.GetValue<string>());
        Assert.Equal("token", secret["field"]!.GetValue<string>());
        Assert.Equal("DEPLOY_TOKEN", secret["env"]!.GetValue<string>());
        Assert.Equal(connection.Id.ToString(), Assert.Single(f.Svc.Store.Tasks(f.TeamId)[0].Def.EnvFromConnections).ConnectionId);

        // The same command without the secret is another request: the secret is part of what the person allows.
        var without = await Ask(f);
        Assert.Equal(RequestKind.Asked, without.Kind);
        Assert.Equal(2, f.Svc.Store.Tasks(f.TeamId).Count);
    }

    // ------------------------------------------------------------------ who may ask: the tools

    private static async Task<(string Text, bool Error)> Call(RunContext run, string tool, object args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(args) },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task TheManagerAsks_AMemberIsToldToAskItsManager()
    {
        using var f = new TaskFixture();
        string? fromMember = null, memberByName = null, fromManager = null, oneLine = null;
        var request = new { program = StandInTask.ProgramName, args = new[] { StandInTask.ScriptArgument, "scripts/run.task" }, reason = "Publish the site you asked for." };
        var runner = new ScriptedRunner()
            .On("Beta/Ada", async (run, ct) =>
            {
                fromMember = (await Call(run, "program_request", request)).Text;
                memberByName = (await Call(run, "task_run", new { name = "build", reason = "check" })).Text;
                return RunResult.Ok;
            })
            .On("Beta/Manager", async (run, ct) =>
            {
                if (fromManager is not null) return RunResult.Ok; // woken with the answer
                oneLine = (await Call(run, "program_request", new { command = "deploy.cmd --all", reason = "r" })).Text;
                fromManager = (await Call(run, "program_request", request)).Text;
                return RunResult.Ok;
            });
        await using var engine = new BusEngine(f.Db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        var tasks = new HostTaskService(f.Db.ConnectionString, f.Git, (_, name) => name == "main" ? new TaskRepoInfo(f.Repo, "main") : null, _ => f.Docs, _ => Task.CompletedTask);
        var integrations = new IntegrationService(f.Db.ConnectionString, engine) { HostTasks = new HostTaskRpc(tasks, _ => ["main"]) };
        engine.Integrations = integrations;
        var team = await engine.CreateTeamAsync("Beta", ct: Ct);
        await engine.AddMemberAsync("Beta", "Ada", ct: Ct);

        // Every team is offered the request; the tools that run an entry by its name come with the first entry.
        Assert.Equal(["program_request"], integrations.ToolsFor(team).Select(t => t["name"]!.GetValue<string>()).ToArray());
        await tasks.SaveAsync(team, f.Def(script: "other.txt"), Ct);
        Assert.Equal(["program_request", "task_list", "task_run"], integrations.ToolsFor(team).Select(t => t["name"]!.GetValue<string>()).Order().ToArray());

        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Beta", "Ada", "publish it", ct: Ct);
        await Wait.UntilAsync(() => memberByName is not null, "the member's calls");
        Assert.StartsWith("refused: only your team's Manager may ask the person", fromMember);
        Assert.Contains("Ask your Manager", fromMember);
        Assert.Contains("only your team's Manager may ask", memberByName); // by name too, when the person would have to be asked
        Assert.Empty(tasks.Store.PendingAsks(team));
        Assert.Single(tasks.Store.Tasks(team));

        await engine.PersonTellAsync("Beta", "Manager", "publish it", ct: Ct);
        await Wait.UntilAsync(() => fromManager is not null, "the Manager's calls");
        Assert.Contains("never one command line", oneLine);
        Assert.StartsWith("asked (request ", fromManager);
        Assert.Contains("the bell", fromManager);
        Assert.DoesNotContain("Settings", fromManager);
        var ask = Assert.Single(tasks.Store.PendingAsks(team));
        Assert.Equal("Beta/Manager", ask.Member);

        // The team's page and the bell show it as a program to run, named by its command line.
        var shown = Assert.Single((JsonArray)(await integrations.DispatchAsync("integrations.asks", new JsonObject { ["teamId"] = team }, Ct))!)!;
        Assert.Equal("manager", shown["asker"]!.GetValue<string>());
        Assert.Equal("Beta", shown["team"]!.GetValue<string>());
        Assert.EndsWith(StandInTask.ScriptArgument + " scripts/run.task", HostTaskRpc.AskTitle(ask));
    }

    // ------------------------------------------------------------------ the bell

    [Fact]
    public async Task TheBellNamesAWaitingRequestAsAProgramToRun_AndItGoesWhenItIsAnswered()
    {
        using var f = new TaskFixture();
        await using var engine = new BusEngine(f.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        engine.Integrations = new IntegrationService(f.Db.ConnectionString, engine) { HostTasks = new HostTaskRpc(f.Svc, _ => ["main"]) };
        var terminals = new TerminalHub(new AppEvents());
        var ui = new UiRpc(engine, new PolicyStore(f.Db.ConnectionString), new MemberLayouts(f.Db.Dir, f.Db.Dir, f.Db.Dir), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        var changed = 0;
        f.Svc.Store.AsksChanged = () => changed++;

        var asked = await Ask(f);
        Assert.Equal(1, changed); // overview.changed: the bell reads again
        var overview = (await ui.DispatchAsync("app.overview", null, Ct))!;
        Assert.Equal(1, overview["needsYou"]!.GetValue<int>());
        var alert = Assert.Single(overview["alerts"]!.AsArray())!;
        Assert.Equal("program", alert["kind"]!.GetValue<string>());
        Assert.Equal("Alpha", alert["team"]!.GetValue<string>());
        Assert.Equal(f.TeamId, alert["teamId"]!.GetValue<long>());
        Assert.EndsWith(StandInTask.ScriptArgument + " scripts/run.task", alert["title"]!.GetValue<string>());

        using (Actor.Use(Actor.Window)) await f.Svc.DeclineAsync(asked.AskId!.Value, null, Ct);
        Assert.Equal(2, changed);
        overview = (await ui.DispatchAsync("app.overview", null, Ct))!;
        Assert.Empty(overview["alerts"]!.AsArray());
        Assert.Equal(0, overview["needsYou"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------ the Concierge

    [Fact]
    public void TheRequestTool_IsTheConciergesAtThisComputer_AndAnActLevelCompanionClients()
    {
        Assert.Contains(ConciergeHostTasks.RequestTool, ConciergeTools.ToolNames);
        Assert.Contains(ConciergeHostTasks.RequestTool, ConciergeTools.Acting);    // never on a turn the person did not start
        Assert.Contains(ConciergeHostTasks.RequestTool, ConciergeTools.LocalOnly); // never over the Cloud Link
        // A paired client on this computer may ask at the act level: the request itself waits for the person's answer.
        Assert.Equal(CompanionLevel.Act, CompanionTools.LevelOf(ConciergeHostTasks.RequestTool, []));
        Assert.DoesNotContain(CompanionTools.Definitions(CompanionLevel.Read), t => t!["name"]!.GetValue<string>() == ConciergeHostTasks.RequestTool);
        Assert.Contains(CompanionTools.Definitions(CompanionLevel.Act), t => t!["name"]!.GetValue<string>() == ConciergeHostTasks.RequestTool);

        var schema = HostTaskRpc.RequestToolDefinition("program_request", forConcierge: true);
        Assert.Equal(["program", "reason", "team"], schema["inputSchema"]!["required"]!.AsArray().Select(r => r!.GetValue<string>()).Order().ToArray());
        Assert.Equal("array", schema["inputSchema"]!["properties"]!["args"]!["type"]!.GetValue<string>());
        Assert.DoesNotContain("Settings >", schema["description"]!.GetValue<string>());
    }
}
