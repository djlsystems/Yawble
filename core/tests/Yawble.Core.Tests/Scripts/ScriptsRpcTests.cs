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
/// Scripts over IPC: create, edit, Save (with what it refuses), versions, a run from the designer with its pushed
/// output, settings, delete; and who may do it. A temporary database, a real bus with a scripted runner, a local git
/// and a fake launcher: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptsRpcTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly Launcher _launcher = new();
    private readonly AppEvents _events = new();
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptRunner _runner = null!;
    private ScriptsRpc _rpc = null!;
    private long _team;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _team = await _bus.CreateTeamAsync("Photos", ct: Ct);
        _store = new ScriptStore(_db.ConnectionString);
        var folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = new ScriptRunner(_store, folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _rpc = new ScriptsRpc(_bus, _store, folders, _runner, _events, (_, name) => name == "Support Inbox");
    }

    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<JsonNode> Call(string method, JsonObject? p = null) => (await _rpc.DispatchAsync(method, p, Ct))!;

    private async Task<long> NewScript(string name = "Smoke session logger") =>
        (await Call("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = name, ["description"] = "Logs sessions." }))["id"]!.GetValue<long>();

    [Fact]
    public async Task ANewScript_IsAMemberOfItsTeam_WithAStarterMain_AndIsListed()
    {
        var id = await NewScript();
        var script = await Call("scripts.get", new JsonObject { ["id"] = id });
        Assert.Equal(("smoke-session-logger", "Photos", false, true, false), (script["key"]!.GetValue<string>(), script["team"]!.GetValue<string>(),
            script["saved"]!.GetValue<bool>(), script["unsaved"]!.GetValue<bool>(), script["running"]!.GetValue<bool>()));
        Assert.Equal(["main.js", "script.json"], script["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        Assert.Equal("Smoke session logger", script["manifest"]!["name"]!.GetValue<string>());
        Assert.Contains("from 'yawble'", (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "main.js" }))["text"]!.GetValue<string>());
        Assert.True(_store.IsScriptMember(script["memberId"]!.GetValue<long>()));
        Assert.Single((await Call("scripts.list")).AsArray());
        Assert.Single((await Call("scripts.list", new JsonObject { ["teamId"] = _team })).AsArray());

        // A second script of the same name is refused by the team (the member's name is taken), and nothing is left behind.
        await Assert.ThrowsAsync<RpcException>(() => NewScript());
        Assert.Single((await Call("scripts.list")).AsArray());
        Assert.False(Directory.Exists(Path.Combine(_db.Dir, "scripts", _team.ToString(), "smoke-session-logger-2")));
    }

    [Fact]
    public async Task Save_RefusesWhatDoesNotCheck_ThenSavesAVersion_WithWhoSavedIt()
    {
        var id = await NewScript();
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "const = 1;\n" });
        var refused = await Call("scripts.save", new JsonObject { ["id"] = id });
        Assert.False(refused["saved"]!.GetValue<bool>());
        var problem = refused["problems"]!.AsArray().Single()!;
        Assert.Equal(("main.js", 1), (problem["file"]!.GetValue<string>(), problem["line"]!.GetValue<int>()));
        Assert.False((await Call("scripts.get", new JsonObject { ["id"] = id }))["saved"]!.GetValue<bool>());

        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "import { log } from 'yawble';\nlog('hi');\n" });
        JsonNode saved;
        using (Actor.Use(Actor.CloudViewer("dana@example.test")))
            saved = await Call("scripts.save", new JsonObject { ["id"] = id });
        Assert.True(saved["saved"]!.GetValue<bool>());
        Assert.Equal(saved["commit"]!.GetValue<string>(), saved["script"]!["savedCommit"]!.GetValue<string>());
        var history = (await Call("scripts.history", new JsonObject { ["id"] = id })).AsArray();
        Assert.Equal(("cloud", "dana@example.test"), (history[0]!["saverKind"]!.GetValue<string>(), history[0]!["who"]!.GetValue<string>()));
        Assert.False((await Call("scripts.get", new JsonObject { ["id"] = id }))["unsaved"]!.GetValue<bool>());

        // Restore brings the files back and saves nothing.
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "// changed\n" });
        await Call("scripts.restore", new JsonObject { ["id"] = id, ["commit"] = saved["commit"]!.GetValue<string>() });
        Assert.Contains("log('hi')", (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "main.js" }))["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARunFromTheDesigner_RunsTheWorkingFiles_PushesItsOutput_AndIsListedWithItsLog()
    {
        var id = await NewScript();
        var pushed = new List<(string Name, JsonNode? Data)>();
        using var subscription = Subscribe(pushed);
        _launcher.Run = (request, _) =>
        {
            request.Probe!.Output!(Encoding.UTF8.GetBytes("started by person\nthis is run 1\n"));
            return Task.FromResult(new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []));
        };
        var start = await Call("scripts.run", new JsonObject { ["id"] = id });
        Assert.True(start["started"]!.GetValue<bool>());
        await _runner.WhenIdleAsync();
        var run = await Call("scripts.runGet", new JsonObject { ["runId"] = start["runId"]!.GetValue<long>() });
        Assert.Equal(("succeeded", "person", true, false, "started by person\nthis is run 1\n"), (run["status"]!.GetValue<string>(), run["startedBy"]!.GetValue<string>(),
            run["working"]!.GetValue<bool>(), run["test"]!.GetValue<bool>(), run["log"]!.GetValue<string>()));
        Assert.Single((await Call("scripts.runs", new JsonObject { ["id"] = id })).AsArray());
        Assert.Equal("succeeded", (await Call("scripts.list")).AsArray()[0]!["lastRun"]!["status"]!.GetValue<string>());

        await Wait.UntilAsync(() => { lock (pushed) return pushed.Count(e => e.Name == ScriptsRpc.RunEvent) >= 2; }, "the run's events");
        lock (pushed)
        {
            Assert.Equal("started by person\nthis is run 1\n", string.Concat(pushed.Where(e => e.Name == ScriptsRpc.OutputEvent).Select(e => e.Data!["text"]!.GetValue<string>())));
            Assert.Equal(["running", "succeeded"], pushed.Where(e => e.Name == ScriptsRpc.RunEvent).Select(e => e.Data!["status"]!.GetValue<string>()));
        }

        var test = await Call("scripts.run", new JsonObject { ["id"] = id, ["test"] = true, ["input"] = new JsonObject { ["kind"] = "folder" } });
        await _runner.WhenIdleAsync();
        var testRun = await Call("scripts.runGet", new JsonObject { ["runId"] = test["runId"]!.GetValue<long>() });
        Assert.Equal((true, "test", "folder"), (testRun["test"]!.GetValue<bool>(), testRun["startedBy"]!.GetValue<string>(), testRun["input"]!["kind"]!.GetValue<string>()));
        Assert.False((await Call("scripts.stop", new JsonObject { ["runId"] = test["runId"]!.GetValue<long>() }))["stopped"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SettingsAndLimitsAreKept_AndDeleteRemovesTheScriptItsMemberAndItsFolder()
    {
        var id = await NewScript();
        var changed = await Call("scripts.settings", new JsonObject { ["id"] = id, ["values"] = new JsonObject { ["threshold"] = 0.6 }, ["timeoutMin"] = 30, ["maxTells"] = 5 });
        Assert.Equal((30, 5), (changed["timeoutMin"]!.GetValue<int>(), changed["maxTells"]!.GetValue<int>()));
        Assert.Equal(0.6, (await Call("scripts.get", new JsonObject { ["id"] = id }))["settings"]!["threshold"]!.GetValue<double>());
        var none = await Call("scripts.settings", new JsonObject { ["id"] = id, ["timeoutMin"] = null });
        Assert.Null(none["timeoutMin"]);
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.settings", new JsonObject { ["id"] = id, ["timeoutMin"] = 0 }));

        var member = changed["memberId"]!.GetValue<long>();
        Assert.True((await Call("scripts.delete", new JsonObject { ["id"] = id }))["deleted"]!.GetValue<bool>());
        Assert.Empty((await Call("scripts.list")).AsArray());
        Assert.False(_store.IsScriptMember(member));
        Assert.False(Directory.Exists(Path.Combine(_db.Dir, "scripts", _team.ToString(), "smoke-session-logger")));
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.get", new JsonObject { ["id"] = id }));
    }

    [Fact]
    public async Task OnlyThePerson_ChangesSavesOrRunsAScript_AnyoneReads()
    {
        var id = await NewScript();
        foreach (var actor in new[] { new Actor(Actor.Agent, "Photos/Dev"), new Actor(Actor.Concierge, null), new Actor(Actor.Trigger, null), Actor.ExternalClient("a paired program"),
                     Actor.CloudViewer("visitor@example.test", "read") })
        {
            using var _ = Actor.Use(actor);
            foreach (var method in ScriptsRpc.Changes)
            {
                var refused = await Assert.ThrowsAsync<RpcException>(() => Call(method, new JsonObject { ["id"] = id, ["teamId"] = _team, ["name"] = "x", ["path"] = "main.js", ["text"] = "x" }));
                Assert.Equal("a script is changed, saved and run by the person, on the Scripts page", refused.Message);
            }
            Assert.Single((await Call("scripts.list")).AsArray());
            Assert.Contains("from 'yawble'", (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "main.js" }))["text"]!.GetValue<string>());
        }
        Assert.Empty(_launcher.Requests);
        using (Actor.Use(Actor.CloudViewer("owner@example.test")))
            await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "notes.md", ["text"] = "x" });
    }

    private IDisposable Subscribe(List<(string, JsonNode?)> into) => _events.Subscribe(e =>
    {
        lock (into) into.Add((e["event"]!.GetValue<string>(), e["data"]?.DeepClone()));
        return Task.CompletedTask;
    });

    private sealed class Launcher : IScriptLauncher
    {
        public Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> Run { get; set; } = (_, _) =>
            Task.FromResult(new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []));
        public List<LaunchRequest> Requests { get; } = [];

        public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return Run(request, ct);
        }

        public bool Stop(string runKey) => false;
    }
}
