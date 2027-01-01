using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A team's scripts as its agents use them: the list, running one and reading its outcome, the Manager's proposal and
/// the person's answer to it, and the lines in a run's prompt. A temporary database, a real bus with a scripted
/// runner, a local git and a fake launcher: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptToolsTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly Launcher _launcher = new();
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptFolders _folders = null!;
    private ScriptRunner _runner = null!;
    private ScriptProposals _proposals = null!;
    private ScriptTools _tools = null!;
    private ScriptsRpc _rpc = null!;
    private long _team, _other;
    private MemberRef _manager = null!, _tester = null!, _outsider = null!;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _team = await _bus.CreateTeamAsync("Ops", ct: Ct);
        _other = await _bus.CreateTeamAsync("Photos", ct: Ct);
        var tester = await _bus.AddMemberAsync("Ops", "Tester", "claude", Ct);
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        _folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = new ScriptRunner(_store, _folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _proposals = new ScriptProposals(_db.ConnectionString);
        _tools = new ScriptTools(_store, _folders, _runner, _proposals) { RunWait = TimeSpan.FromSeconds(20) };
        _bus.Scripts = _tools;
        _rpc = new ScriptsRpc(_bus, _store, _folders, _runner, null, _proposals, _tools, (_, _) => true);
        MemberRef Ref(long teamId, string team, string name, MemberRole role) =>
            new(long.Parse(ScriptTestKit.Scalar(_db, $"SELECT id FROM members WHERE team_id = {teamId} AND name = '{name}' COLLATE NOCASE;")!), teamId, team, name, role);
        _manager = Ref(_team, "Ops", "Manager", MemberRole.Manager);
        _tester = Ref(_team, "Ops", tester.Name, MemberRole.Member);
        _outsider = Ref(_other, "Photos", "Manager", MemberRole.Manager);
    }

    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<long> NewScript(string name, bool save = true, string input = "")
    {
        var created = (await _rpc.DispatchAsync("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = name, ["description"] = "Builds and runs the tests." }, Ct))!;
        var id = created["id"]!.GetValue<long>();
        if (input.Length > 0)
        {
            var s = _store.Get(id)!;
            _folders.Write(s.Key, ScriptManifest.File, (ScriptManifest.New(name, "Builds and runs the tests.") with { Input = input }).ToJson());
        }
        if (save) await _rpc.DispatchAsync("scripts.save", new JsonObject { ["id"] = id }, Ct);
        return id;
    }

    private RunContext Run(MemberRef member) => new(_bus, 1, member, []);

    [Fact]
    public async Task TheList_SaysWhatEachScriptDoes_TheInputItTakes_AndHowItsLastRunWent()
    {
        Assert.Equal("Ops has no scripts.", _tools.List(_tester));
        Assert.Empty(_tools.PromptLines(_tester));
        var id = await NewScript("Build and check", input: "the branch to build");
        await NewScript("Draft", save: false);
        _store.EndRun(_store.StartRun(_store.UsesOf(id).Single().Id, "trigger:1", null, "c", false, false), ScriptRunStatus.Failed, 1, "2 tests failed");

        var list = _tools.List(_tester);
        Assert.Contains("- Build and check: Builds and runs the tests. Input: the branch to build. Last run 1: failed (2 tests failed).", list);
        Assert.Contains("- Draft: Builds and runs the tests. Not saved yet: it cannot be run until the person saves it.", list);
        // Another team's agents do not have them: its Manager is told only which saved scripts it may propose enabling.
        Assert.Equal("Photos has no scripts.\nScripts not enabled on Photos (propose one by its name with script_propose and the person may enable it):\n" +
                     "- Build and check: Builds and runs the tests.", _tools.List(_outsider));
        Assert.Equal("Photos has no scripts.", _tools.List(_outsider with { Role = MemberRole.Member }));

        // Every run of the team is told of its saved scripts, in one line each; the unsaved one is left out.
        var lines = _tools.PromptLines(_tester);
        Assert.Equal(2, lines.Count);
        Assert.Contains("run the script with script_run instead", lines[0]);
        Assert.Equal("- Build and check: Builds and runs the tests", lines[1]);
        Assert.Empty(_tools.PromptLines(_outsider));
    }

    [Fact]
    public async Task AnAgentRunsItsTeamsSavedScript_AndGetsItsOutcomeResultAndLastOutput()
    {
        await NewScript("Build and check");
        JsonNode? trigger = null;
        _launcher.Run = async (request, _) =>
        {
            var body = """{"jsonrpc":"2.0","id":1,"method":"run.start","params":{}}""";
            trigger = JsonNode.Parse((await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body), Ct)).Json!)!["result"]!["trigger"]!.DeepClone();
            await request.Tools.HandleAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"output","params":{"value":{"passed":41,"failed":0}}}"""), Ct);
            request.Probe!.Output!(Encoding.UTF8.GetBytes("building\n41 tests passed\n"));
            return Done(RunEnd.Completed);
        };

        var text = await _tools.RunAsync(Run(_tester), "build and check", JsonValue.Create("team/ops"), Ct);

        Assert.StartsWith("Build and check: run 1 succeeded.", text);
        Assert.Contains("Result: {\"passed\":41,\"failed\":0}", text);
        Assert.EndsWith("Last lines of its output:\nbuilding\n41 tests passed", text);
        Assert.Equal(("agent", "Tester", "team/ops"), (trigger!["kind"]!.GetValue<string>(), trigger["by"]!.GetValue<string>(), trigger["input"]!.GetValue<string>()));
        var run = _store.Run(1)!;
        Assert.Equal(("agent:Tester", false, false), (run.StartedBy, run.Test, run.Working));
        Assert.Equal(text, _tools.Result(_manager, 1).Replace("run 1 succeeded.", "run 1 succeeded."));
    }

    [Fact]
    public async Task ARunIsRefused_ForAnUnsavedScript_AnotherTeamsScript_AndWhileItRuns()
    {
        await NewScript("Build and check");
        await NewScript("Draft", save: false);
        Assert.Equal("not_saved", (await Assert.ThrowsAsync<BusRefusal>(() => _tools.RunAsync(Run(_tester), "Draft", null, Ct))).Code);
        var none = await Assert.ThrowsAsync<BusRefusal>(() => _tools.RunAsync(Run(_outsider), "Build and check", null, Ct));
        Assert.Equal("Photos has no script named 'Build and check'. Its scripts: none.", none.Message);
        Assert.Empty(_launcher.Requests);

        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        _launcher.Run = async (_, _) => { started.TrySetResult(); await gate.Task; return Done(RunEnd.Failed, 1); };
        var first = _tools.RunAsync(Run(_tester), "Build and check", null, Ct);
        await started.Task.WaitAsync(Ct);
        var busy = await Assert.ThrowsAsync<BusRefusal>(() => _tools.RunAsync(Run(_manager), "Build and check", null, Ct));
        Assert.Contains("is running now", busy.Message);
        Assert.Contains("run 1 is still going", _tools.Result(_manager, 1));
        gate.SetResult();
        Assert.StartsWith("Build and check: run 1 failed: it ended with exit code 1.", await first);

        // A run of another team is not readable.
        Assert.Equal("no_such_run", Assert.Throws<BusRefusal>(() => _tools.Result(_outsider, 1)).Code);
        Assert.Equal("no_such_run", Assert.Throws<BusRefusal>(() => _tools.Result(_tester, 999)).Code);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_AnAgentWaitsForItsScriptAsLongAsTheWaitIs(int hours)
    {
        await NewScript("Build and check");
        var clock = new SteppedTimeProvider();
        var tools = new ScriptTools(_store, _folders, _runner, _proposals, clock) { RunWait = TimeSpan.FromMinutes(10) };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launcher.Run = async (_, _) => { await gate.Task; return Done(RunEnd.Completed); };
        try
        {
            var call = tools.RunAsync(Run(_tester), "Build and check", null, Ct);
            await clock.PolledAfterAsync(2);
            clock.Advance(TimeSpan.FromMinutes(5));
            clock.JumpWall(TimeSpan.FromHours(hours));
            await Task.WhenAny(call, clock.PolledAfterAsync(2));
            Assert.False(call.IsCompleted);
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Contains("run 1 is still going", await call.WaitAsync(TimeSpan.FromSeconds(8), Ct));
        }
        finally { gate.TrySetResult(); }
    }

    [Fact]
    public async Task OnlyTheManagerProposes_OneAtATime_AndNeverWhatThePersonDeclined()
    {
        Assert.Equal("not_allowed", Assert.Throws<BusRefusal>(() => _tools.Propose(_tester, "Build and check", "Builds.", "Deliverables 12 and 15.", null, null)).Code);
        Assert.Equal("invalid", Assert.Throws<BusRefusal>(() => _tools.Propose(_manager, "Build and check", " ", "x", null, null)).Code);

        var said = _tools.Propose(_manager, "Build and check", "Builds the solution and runs the tests.", "The same checks in deliverables 12, 15 and 19.", "every push",
            new JsonObject { ["main.js"] = "import { log } from 'yawble';\nlog('build');\n", ["../escape.js"] = "x" });
        Assert.StartsWith("proposed: \"Build and check\" waits for the person on the Scripts page (proposal 1).", said);
        var open = Assert.Single(_proposals.Open());
        Assert.Equal(("Ops", "Manager", "every push", 2), (open.Team, open.ProposedBy, open.Trigger, open.Files!.Count));
        Assert.Contains("Your proposal \"Build and check\" waits for the person.", _tools.List(_manager));
        Assert.DoesNotContain("proposal", _tools.List(_tester));

        Assert.Equal("waiting", Assert.Throws<BusRefusal>(() => _tools.Propose(_manager, "Release", "Cuts a release.", "Every Friday.", null, null)).Code);

        // The person says never: the Manager is told, and cannot propose it again.
        using (Actor.Use(Actor.Window))
            await _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = open.Id, ["answer"] = "never" }, Ct);
        Assert.Empty(_proposals.Open());
        Assert.Contains("The person said not to suggest \"Build and check\" again", _tools.List(_manager));
        Assert.Equal("declined", Assert.Throws<BusRefusal>(() => _tools.Propose(_manager, "build and check", "Builds.", "Again.", null, null)).Code);

        // A script the team already has is not proposed.
        await NewScript("Release");
        Assert.Equal("exists", Assert.Throws<BusRefusal>(() => _tools.Propose(_manager, "Release", "Cuts a release.", "Every Friday.", null, null)).Code);
    }

    [Fact]
    public async Task AManagerProposesEnablingAScriptThatExists_AndThePersonsYesEnablesItOnThatTeam()
    {
        var id = await NewScript("Build and check"); // enabled on Ops, saved
        var photos = _outsider; // the Manager of Photos, which does not use it
        Assert.Contains("- Build and check: Builds and runs the tests.", _tools.List(photos));

        var said = _tools.Propose(photos, "build and check", "Builds Photos' repository the same way.", "The checks its members run by hand.", null,
            new JsonObject { ["main.js"] = "// a draft that is not used\n" });
        Assert.StartsWith("proposed: the script \"Build and check\" exists and is not enabled on Photos; the person is asked on the Scripts page to enable it (proposal 1).", said);
        var open = Assert.Single(_proposals.Open());
        Assert.Equal((ScriptProposalKind.Enable, id, "Photos", "Build and check", null), (open.Kind, open.ScriptId, open.Team, open.Name, open.Files));
        var listed = (await _rpc.DispatchAsync("scripts.proposals", null, Ct))!.AsArray().Single()!;
        Assert.Equal(("enable", id, "Photos"), (listed["kind"]!.GetValue<string>(), listed["scriptId"]!.GetValue<long>(), listed["team"]!.GetValue<string>()));
        Assert.Null(_store.UseOf(id, _other)); // nothing is enabled until the person says so

        var answer = (await _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = open.Id, ["answer"] = "enable" }, Ct))!;
        Assert.Equal(id, answer["script"]!["id"]!.GetValue<long>());
        Assert.Equal(["Ops", "Photos"], answer["script"]!["teams"]!.AsArray().Select(t => t!["team"]!.GetValue<string>()));
        Assert.NotNull(_store.UseOf(id, _other));
        Assert.Single(_store.List()); // no second script was made
        Assert.Equal((ScriptProposalState.Created, id), (_proposals.Get(open.Id)!.State, _proposals.Get(open.Id)!.ScriptId!.Value));
        Assert.Empty(_proposals.Open());
        // Photos' agents have it now, and a proposal of what the team has is refused.
        Assert.Contains("- Build and check: Builds and runs the tests.", _tools.List(photos with { Role = MemberRole.Member }));
        Assert.Equal("exists", Assert.Throws<BusRefusal>(() => _tools.Propose(photos, "Build and check", "x", "y", null, null)).Code);

        // A proposal of a script that was deleted meanwhile cannot be said yes to.
        var other = await NewScript("Release");
        _tools.Propose(photos, "Release", "Cuts a release.", "Every Friday.", null, null);
        var second = Assert.Single(_proposals.Open());
        await _rpc.DispatchAsync("scripts.delete", new JsonObject { ["id"] = other }, Ct);
        Assert.Contains("is not there any more", (await Assert.ThrowsAsync<RpcException>(() => _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = second.Id, ["answer"] = "create" }, Ct))).Message);
        await _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = second.Id, ["answer"] = "later" }, Ct);
        Assert.Empty(_proposals.Open());
    }

    [Fact]
    public async Task ThePersonsCreateIt_MakesAnUnsavedScriptOfThatTeam_WithTheDraftFilesThatAreUsable()
    {
        _tools.Propose(_manager, "Build and check", "Builds the solution and runs the tests.", "Deliverables 12, 15 and 19.", null,
            new JsonObject { ["main.js"] = "import { log } from 'yawble';\nlog('build');\n", ["lib/steps.js"] = "export const steps = [];\n", ["../escape.js"] = "x" });
        var listed = (await _rpc.DispatchAsync("scripts.proposals", null, Ct))!.AsArray().Single()!;
        Assert.Equal(("Ops", "Build and check", "Manager", 3), (listed["team"]!.GetValue<string>(), listed["name"]!.GetValue<string>(), listed["proposedBy"]!.GetValue<string>(), listed["files"]!.AsArray().Count));

        // An agent, the Concierge or a Visitor cannot answer it.
        using (Actor.Use(new Actor(Actor.Agent, "Ops/Manager")))
            await Assert.ThrowsAsync<RpcException>(() => _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = 1, ["answer"] = "create" }, Ct));

        var answer = (await _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = 1, ["answer"] = "create" }, Ct))!;
        var script = _store.Get(answer["script"]!["id"]!.GetValue<long>())!;
        Assert.Equal(("Ops", "Build and check", null), (_store.UsesOf(script.Id).Single().Team, script.Name, script.SavedCommit)); // made, not saved: nothing runs it yet
        Assert.Equal("import { log } from 'yawble';\nlog('build');\n", _folders.Read(script.Key, "main.js"));
        Assert.Equal("export const steps = [];\n", _folders.Read(script.Key, "lib/steps.js"));
        Assert.Contains("../escape.js", answer["skipped"]!.AsArray().Single()!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(_db.Dir, "scripts", "escape.js")));
        Assert.Equal((ScriptProposalState.Created, script.Id), (_proposals.Get(1)!.State, _proposals.Get(1)!.ScriptId!.Value));

        // Answered once: a second answer is refused.
        await Assert.ThrowsAsync<RpcException>(() => _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = 1, ["answer"] = "later" }, Ct));
        await Assert.ThrowsAsync<RpcException>(() => _rpc.DispatchAsync("scripts.proposalAnswer", new JsonObject { ["id"] = 99, ["answer"] = "later" }, Ct));
    }

    private static LaunchOutcome Done(RunEnd end, int exit = 0) => new("r-test", end, null, new SupervisedExit(end, exit, false, TimeSpan.Zero, null, false), []);

    private sealed class Launcher : IScriptLauncher
    {
        public Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> Run { get; set; } = (_, _) => Task.FromResult(Done(RunEnd.Completed));
        public List<LaunchRequest> Requests { get; } = [];

        public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return Run(request, ct);
        }

        public bool Stop(string runKey) => false;
    }
}
