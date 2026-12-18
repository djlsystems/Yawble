using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A Debug run through the runner and over IPC: only the person's Debug in the window starts one, it stops at the
/// script's breakpoints, its paused time does not count, a run left paused is stopped, the app closing ends it for
/// good, and who may see and do what. A temporary database, a real bus with a scripted runner, a local git and a fake
/// launcher whose "process" plays the run's debug helper: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptDebugRunTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly Launcher _launcher = new();
    private readonly AppEvents _events = new();
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptFolders _folders = null!;
    private ScriptRunner _runner = null!;
    private ScriptsRpc _rpc = null!;
    private long _team;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _team = await _bus.CreateTeamAsync("Photos", ct: Ct);
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        _folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        Make();
    }

    private void Make(TimeProvider? clock = null, TimeSpan? idle = null)
    {
        _runner = new ScriptRunner(_store, _folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"), clock)
            { DebugIdleLimit = idle ?? ScriptDebugSession.IdleLimit };
        _rpc = new ScriptsRpc(_bus, _store, _folders, _runner, _events, (_, _) => true);
    }

    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    /// <summary>A run as a pushed event names it: the identifier of its team, the number when the team has no key.</summary>
    private async Task<string> EventRunName(long runId) =>
        (await Yawble.Core.Ui.Routes.Wire.ReadAsync(_bus, Ct)).Shown(_team, IdentKind.ScriptRun, runId);

    private async Task<JsonNode> Call(string method, JsonObject? p = null) => (await _rpc.DispatchAsync(method, p, Ct))!;

    private async Task<long> NewScript(string name = "Sorter") =>
        (await Call("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = name, ["description"] = "Sorts." }))["id"]!.GetValue<long>();

    /// <summary>The id of the team's use of the script: what a run is started and listed by.</summary>
    private long Use(long id) => _store.UsesOf(id).Single().Id;

    private static async Task<JsonNode?> Ask(LaunchRequest request, string method, JsonObject? args = null)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = args }.ToJsonString();
        var reply = await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body), Ct);
        return JsonNode.Parse(reply.Json!)!["result"];
    }

    private static JsonObject PausedAt(string reason, string file, int line, string? error = null) => new()
    {
        ["reason"] = reason, ["error"] = error,
        ["frames"] = new JsonArray(
            new JsonObject { ["id"] = "f0", ["function"] = "sort", ["file"] = file, ["line"] = line, ["column"] = 3,
                ["scopes"] = new JsonArray(new JsonObject { ["type"] = "local", ["name"] = "sort", ["ref"] = "o1" }) },
            new JsonObject { ["id"] = "f1", ["function"] = "processTicksAndRejections", ["file"] = null, ["line"] = 104, ["column"] = 5, ["scopes"] = new JsonArray() }),
    };

    /// <summary>
    /// The run's process as its debug helper behaves: it pauses where told, then does each command it is given until
    /// one lets it go on. Returns what it was given.
    /// </summary>
    private static async Task<List<string>> PauseUntilResumed(LaunchRequest request, JsonObject paused, CancellationToken ct)
    {
        var given = new List<string>();
        await Ask(request, "debug.paused", paused);
        while (!ct.IsCancellationRequested)
        {
            if ((await Ask(request, "debug.next"))?["command"] is not JsonObject command) continue;
            var kind = command["kind"]!.GetValue<string>();
            given.Add(kind);
            JsonObject value = kind switch
            {
                "evaluate" => new() { ["value"] = new JsonObject { ["type"] = "number", ["text"] = command["expression"]!.GetValue<string>() == "n * 2" ? "8" : "0" } },
                "properties" => new() { ["properties"] = new JsonArray(new JsonObject { ["name"] = "n", ["value"] = new JsonObject { ["type"] = "number", ["text"] = "4" } }), ["more"] = 0 },
                _ => [],
            };
            await Ask(request, "debug.result", new JsonObject { ["id"] = command["id"]!.GetValue<string>(), ["value"] = value });
            if (ScriptDebugSession.Moves.Contains(kind))
            {
                await Ask(request, "debug.resumed");
                break;
            }
        }
        return given;
    }

    private IDisposable Subscribe(List<(string Event, JsonNode? Data)> into) => _events.Subscribe(e =>
    {
        lock (into) into.Add((e["event"]!.GetValue<string>(), e["data"]?.DeepClone()));
        return Task.CompletedTask;
    });

    private static List<(string Event, JsonNode? Data)> Of(List<(string Event, JsonNode? Data)> pushed, params string[] events)
    {
        lock (pushed) return [.. pushed.Where(p => events.Contains(p.Event))];
    }

    // ------------------------------------------------------------------ breakpoints over IPC

    [Fact]
    public async Task Breakpoints_AreSetAFileAtATime_PushedToOpenEditors_AndFollowAFileThatIsRenamedOrDeleted()
    {
        var id = await NewScript();
        var pushed = new List<(string, JsonNode?)>();
        using var subscription = Subscribe(pushed);
        Assert.Empty((await Call("scripts.breakpoints", new JsonObject { ["id"] = id })).AsArray());

        var set = await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray(3, 1) });
        Assert.Equal(["main.js:1", "main.js:3"], set.AsArray().Select(b => $"{b!["path"]!.GetValue<string>()}:{b["line"]!.GetValue<int>()}"));
        Assert.Equal([new("main.js", 1), new("main.js", 3)], _store.Breakpoints(id));
        await Wait.UntilAsync(() => Of(pushed, ScriptsRpc.BreakpointsEvent).Count == 1, "the breakpoints push");
        var push = Of(pushed, ScriptsRpc.BreakpointsEvent)[0].Data!;
        Assert.Equal((id, 2), (push["id"]!.GetValue<long>(), push["breakpoints"]!.AsArray().Count));

        foreach (var bad in new[] { "", "../other/main.js", "lib/../../x.js" })
            await Assert.ThrowsAsync<RpcException>(() => Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = bad, ["lines"] = new JsonArray(1) }));
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray(0) }));
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray("two") }));
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js" }));
        Assert.Equal(2, _store.Breakpoints(id).Count);

        // They are not in the script's files: Save does not carry them, and they follow a file that moves.
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "lib/pipes.js", ["text"] = "export const pipes = [];\n" });
        await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "lib/pipes.js", ["lines"] = new JsonArray(1) });
        Assert.DoesNotContain(_folders.Files("sorter"), f => f.Path.Contains("breakpoint", StringComparison.OrdinalIgnoreCase));
        await Call("scripts.renameFile", new JsonObject { ["id"] = id, ["path"] = "lib/pipes.js", ["to"] = "lib/tubes.js" });
        Assert.Contains(new ScriptBreakpoint("lib/tubes.js", 1), _store.Breakpoints(id));
        await Call("scripts.deleteFile", new JsonObject { ["id"] = id, ["path"] = "lib/tubes.js" });
        Assert.Equal([new("main.js", 1), new("main.js", 3)], _store.Breakpoints(id));
        await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray() });
        Assert.Empty(_store.Breakpoints(id));
    }

    // ------------------------------------------------------------------ a Debug run

    [Fact]
    public async Task ADebugRun_IsARealRunOfTheWorkingFiles_ThatStopsAtABreakpoint_IsLookedInto_AndGoesOn()
    {
        var id = await NewScript();
        await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray(4) });
        var pushed = new List<(string, JsonNode?)>();
        using var subscription = Subscribe(pushed);
        JsonNode? helperStart = null, runStart = null;
        List<string>? given = null;
        _launcher.Run = async (request, ct) =>
        {
            helperStart = await Ask(request, "debug.start");
            runStart = await Ask(request, "run.start");
            given = await PauseUntilResumed(request, PausedAt("breakpoint", "main.js", 4), ct);
            return Launcher.Done(RunEnd.Completed);
        };

        var started = await Call("scripts.debugStart", new JsonObject { ["id"] = id });
        Assert.True(started["started"]!.GetValue<bool>());
        var runId = started["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _runner.DebugOf(runId)?.Paused is not null, "the run to pause");

        // The run: a live run of the working files, marked as a Debug run, launched with the module's debug entry.
        var row = _store.Run(runId)!;
        Assert.Equal((true, false, true, "person", ScriptRunStatus.Running), (row.Debug, row.Test, row.Working, row.StartedBy, row.Status));
        Assert.Equal(("main.js", 4), (helperStart!["breakpoints"]![0]!["file"]!.GetValue<string>(), helperStart["breakpoints"]![0]!["line"]!.GetValue<int>()));
        Assert.False(runStart!["test"]!.GetValue<bool>());
        Assert.True(_store.HasLiveRun(Use(id)));

        // Paused: the push carries the place, the run and the script say "paused", and the window reads the stack.
        await Wait.UntilAsync(() => Of(pushed, ScriptsRpc.DebugPausedEvent).Count == 1, "the paused push");
        var push = Of(pushed, ScriptsRpc.DebugPausedEvent)[0].Data!;
        Assert.Equal((id, await EventRunName(runId), "breakpoint", "main.js", 4), (push["id"]!.GetValue<long>(), push["runId"]!.GetValue<string>(), push["reason"]!.GetValue<string>(),
            push["file"]!.GetValue<string>(), push["line"]!.GetValue<int>()));
        Assert.Null(push["frames"]);
        var listed = (await Call("scripts.runGet", new JsonObject { ["runId"] = runId }));
        Assert.Equal((true, "running", "main.js", 4), (listed["debug"]!.GetValue<bool>(), listed["status"]!.GetValue<string>(), listed["paused"]!["file"]!.GetValue<string>(),
            listed["paused"]!["line"]!.GetValue<int>()));
        Assert.Equal(4, (await Call("scripts.get", new JsonObject { ["id"] = id }))["lastRun"]!["paused"]!["line"]!.GetValue<int>());

        var state = await Call("scripts.debugState", new JsonObject { ["id"] = id });
        var paused = state["paused"]!;
        Assert.Equal((runId, "breakpoint", "main.js", 4), (state["runId"]!.GetValue<long>(), paused["reason"]!.GetValue<string>(), paused["file"]!.GetValue<string>(), paused["line"]!.GetValue<int>()));
        var frames = paused["frames"]!.AsArray();
        Assert.Equal([("sort", true), ("processTicksAndRejections", false)], frames.Select(f => (f!["function"]!.GetValue<string>(), f["own"]!.GetValue<bool>())));
        Assert.Equal(("local", "o1"), (frames[0]!["scopes"]![0]!["type"]!.GetValue<string>(), frames[0]!["scopes"]![0]!["ref"]!.GetValue<string>()));
        // What a paused live run holds: its run slot (and nothing else here).
        Assert.Equal(["one of the 4 script run slots"], paused["holding"]!.AsArray().Select(h => h!.GetValue<string>()));

        // Looked into: the variables one level, and an expression in the selected frame.
        var variables = await Call("scripts.debugProperties", new JsonObject { ["runId"] = runId, ["ref"] = "o1" });
        Assert.Equal(("n", "4"), (variables["properties"]![0]!["name"]!.GetValue<string>(), variables["properties"]![0]!["value"]!["text"]!.GetValue<string>()));
        var value = await Call("scripts.debugEvaluate", new JsonObject { ["runId"] = runId, ["frame"] = 0, ["expression"] = "n * 2" });
        Assert.Equal("8", value["value"]!["text"]!.GetValue<string>());

        // A second run of the script does not start while this one goes, Debug or not.
        Assert.False((await Call("scripts.debugStart", new JsonObject { ["id"] = id }))["started"]!.GetValue<bool>());

        Assert.Equal("invalid_params", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.debugCommand", new JsonObject { ["runId"] = runId, ["command"] = "explode" }))).Code);
        Assert.True((await Call("scripts.debugCommand", new JsonObject { ["runId"] = runId, ["command"] = "resume" }))["ok"]!.GetValue<bool>());
        await _runner.WhenIdleAsync();

        Assert.Equal(["properties", "evaluate", "resume"], given);
        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(runId)!.Status);
        await Wait.UntilAsync(() => Of(pushed, ScriptsRpc.DebugResumedEvent).Count >= 1, "the resumed push");
        Assert.Equal((id, await EventRunName(runId)), (Of(pushed, ScriptsRpc.DebugResumedEvent)[0].Data!["id"]!.GetValue<long>(), Of(pushed, ScriptsRpc.DebugResumedEvent)[0].Data!["runId"]!.GetValue<string>()));
        // The run is over: nothing is paused, and its controls say so.
        Assert.Null((await Call("scripts.debugState", new JsonObject { ["id"] = id }))["runId"]);
        Assert.Null((await Call("scripts.runGet", new JsonObject { ["runId"] = runId }))["paused"]);
        Assert.Equal("that run is not a going Debug run",
            (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.debugCommand", new JsonObject { ["runId"] = runId, ["command"] = "resume" }))).Message);
    }

    [Fact]
    public async Task ADebugRunIsARealRun_OneAskedForAsATestRunIsRefused()
    {
        var id = await NewScript();
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.debugStart", new JsonObject { ["id"] = id, ["test"] = true, ["tellReplies"] = new JsonObject { ["Dev"] = "ok" } }));
        Assert.Equal(("refused", ScriptsRpc.NoTestRunHere), (refused.Code, refused.Message));
        Assert.Empty(_store.RunsOfScript(id, 10));
    }

    [Fact]
    public async Task OnlyADebugRunStopsAtBreakpoints_EveryOtherRunHasNoDebugCalls()
    {
        var id = await NewScript();
        await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray(1) });
        await Call("scripts.save", new JsonObject { ["id"] = id });
        var script = _store.Get(id)!;
        var errors = new List<string?>();
        var probes = new List<ScriptLaunch>();
        var hadSession = new List<bool>();
        _launcher.Run = async (request, _) =>
        {
            var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "debug.start" }.ToJsonString();
            var reply = JsonNode.Parse((await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body), Ct)).Json!)!;
            lock (errors)
            {
                errors.Add(reply["error"]?["message"]?.GetValue<string>());
                probes.Add((ScriptLaunch)request.Probe!);
                hadSession.Add(_runner.DebugOfScript(id) is not null);
            }
            return Launcher.Done(RunEnd.Completed);
        };

        // The person's Run, a Test run, a trigger, a tell, an agent: none is a Debug run, whatever breakpoints the script has.
        await Call("scripts.run", new JsonObject { ["id"] = id });
        await _runner.WhenIdleAsync();
        _runner.Start(Use(id), "test:concierge", new JsonObject { ["kind"] = "person" }, new ScriptRunOptions(Test: true, Working: true));
        await _runner.WhenIdleAsync();
        foreach (var by in new[] { "trigger:4", "tell", "agent:Photos/Dev" })
        {
            _runner.Start(Use(id), by, by == "tell" ? new JsonObject { ["kind"] = "tell", ["text"] = "go" } : new JsonObject { ["kind"] = by == "trigger:4" ? "every" : "agent" });
            await _runner.WhenIdleAsync();
        }
        Assert.Equal(5, errors.Count);
        Assert.All(errors, e => Assert.Equal("this run is not a Debug run: it has no breakpoints", e));
        Assert.All(hadSession, Assert.False);
        Assert.All(_store.Runs(Use(id), 10), r => Assert.False(r.Debug));
        Assert.Equal(script.SavedCommit, _store.Runs(Use(id), 1)[0].Commit);

        await Call("scripts.debugStart", new JsonObject { ["id"] = id });
        await _runner.WhenIdleAsync();
        Assert.Null(errors[^1]);
        Assert.True(hadSession[^1]);
    }

    [Fact]
    public async Task APausedRun_DoesNotUseUpItsTimeout_AndStopEndsItAtOnce()
    {
        var clock = new SteppedTimeProvider();
        Make(clock);
        var id = await NewScript();
        await Call("scripts.settings", new JsonObject { ["id"] = id, ["timeoutMin"] = 1 });
        _launcher.Run = async (request, ct) =>
        {
            await PauseUntilResumed(request, PausedAt("breakpoint", "main.js", 2), ct);
            return Launcher.Done(RunEnd.Completed);
        };
        var runId = (await Call("scripts.debugStart", new JsonObject { ["id"] = id }))["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _runner.DebugOf(runId)?.Paused is not null, "the run to pause");
        await clock.RunForAsync(TimeSpan.FromMinutes(3)); // three timeouts' worth of sitting at the breakpoint, checked each second
        Assert.Equal(ScriptRunStatus.Running, _store.Run(runId)!.Status);
        await Call("scripts.debugCommand", new JsonObject { ["runId"] = runId, ["command"] = "stepOver" });
        await _runner.WhenIdleAsync();
        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(runId)!.Status);

        // Stop while paused: the run ends as stopped, and is paused no more.
        _launcher.Run = async (request, ct) =>
        {
            await Ask(request, "debug.paused", PausedAt("breakpoint", "main.js", 2));
            await Task.Delay(Timeout.Infinite, ct);
            return Launcher.Done(RunEnd.Completed);
        };
        var pushed = new List<(string, JsonNode?)>();
        using var subscription = Subscribe(pushed);
        var second = (await Call("scripts.debugStart", new JsonObject { ["id"] = id }))["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _runner.DebugOf(second)?.Paused is not null, "the second run to pause");
        Assert.True((await Call("scripts.stop", new JsonObject { ["runId"] = second }))["stopped"]!.GetValue<bool>());
        await _runner.WhenIdleAsync();
        Assert.Equal((ScriptRunStatus.Stopped, "stopped"), (_store.Run(second)!.Status, _store.Run(second)!.Reason));
        await Wait.UntilAsync(() => Of(pushed, ScriptsRpc.DebugResumedEvent).Count == 1, "the push that it is paused no more");
    }

    [Fact]
    public async Task ARunLeftPaused_IsStoppedWithThatReason()
    {
        Make(idle: TimeSpan.FromMilliseconds(500));
        var id = await NewScript();
        _launcher.Run = async (request, ct) =>
        {
            await Ask(request, "debug.paused", PausedAt("breakpoint", "main.js", 2));
            await Task.Delay(Timeout.Infinite, ct);
            return Launcher.Done(RunEnd.Completed);
        };
        var runId = (await Call("scripts.debugStart", new JsonObject { ["id"] = id }))["runId"]!.GetValue<long>();
        await _runner.WhenIdleAsync();
        var run = _store.Run(runId)!;
        Assert.Equal((ScriptRunStatus.Stopped, "it was paused for 30 minutes with nothing done"), (run.Status, run.Reason));
    }

    [Fact]
    public async Task TheAppClosing_EndsADebugRun_AndItIsNotStartedAgain()
    {
        var id = await NewScript();
        var launches = 0;
        _launcher.Run = async (request, ct) =>
        {
            Interlocked.Increment(ref launches);
            await Ask(request, "debug.paused", PausedAt("breakpoint", "main.js", 2));
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return Launcher.Done(RunEnd.Interrupted, exit: null, reason: "interrupted: the core stopped while this run was running");
        };
        var runId = (await Call("scripts.debugStart", new JsonObject { ["id"] = id }))["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _runner.DebugOf(runId)?.Paused is not null, "the run to pause");
        await _runner.StopAsync();
        Assert.Null(_runner.DebugOf(runId));

        // The next start of the app: the run is recorded as interrupted, and nothing runs.
        Make();
        Assert.Empty(_runner.ResumeInterrupted());
        await _runner.WhenIdleAsync();
        var run = _store.Run(runId)!;
        Assert.Equal((ScriptRunStatus.Interrupted, "the app closed while this Debug run was going; it is not started again"), (run.Status, run.Reason));
        Assert.Equal(1, launches);

        // Even a Debug run that somehow carried a trigger's name is never started again.
        var odd = _store.StartRun(Use(id), "trigger:4", null, "c", test: false, working: false, debug: true);
        Assert.Empty(_runner.ResumeInterrupted());
        Assert.Equal(ScriptRunStatus.Interrupted, _store.Run(odd)!.Status);
    }

    [Fact]
    public async Task ABreakpointTheRunMoved_IsKeptOnItsNewLine_AndOneSetWhileTheRunGoesReachesIt()
    {
        var id = await NewScript();
        await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray(1, 7) });
        var pushed = new List<(string, JsonNode?)>();
        using var subscription = Subscribe(pushed);
        var release = new TaskCompletionSource();
        JsonNode? command = null;
        _launcher.Run = async (request, _) =>
        {
            await Ask(request, "debug.start");
            await Ask(request, "debug.breakpoints", new JsonObject { ["resolved"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 1, ["actual"] = 3 }) });
            await release.Task;
            command = (await Ask(request, "debug.next"))?["command"];
            return Launcher.Done(RunEnd.Completed);
        };
        var runId = (await Call("scripts.debugStart", new JsonObject { ["id"] = id }))["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _store.Breakpoints(id).Contains(new ScriptBreakpoint("main.js", 3)), "the breakpoint to move");
        Assert.Equal([new("main.js", 3), new("main.js", 7)], _store.Breakpoints(id));
        await Wait.UntilAsync(() => Of(pushed, ScriptsRpc.BreakpointsEvent).Count == 1, "the push of the moved breakpoint");

        await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray(9) });
        release.SetResult();
        await _runner.WhenIdleAsync();
        Assert.Equal(("setBreakpoints", 9), (command!["kind"]!.GetValue<string>(), command["breakpoints"]![0]!["line"]!.GetValue<int>()));
        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(runId)!.Status);
    }

    // ------------------------------------------------------------------ who may do what

    [Fact]
    public async Task ADebugRunIsTheWindowsOrAFullViewers_AVisitorOrAnotherCallerSeesThatItIsPausedAndNoMore()
    {
        var id = await NewScript();
        await Call("scripts.breakpointsSet", new JsonObject { ["id"] = id, ["path"] = "main.js", ["lines"] = new JsonArray(2) });
        _launcher.Run = async (request, ct) =>
        {
            await PauseUntilResumed(request, PausedAt("breakpoint", "main.js", 2), ct);
            return Launcher.Done(RunEnd.Completed);
        };
        var runId = (await Call("scripts.debugStart", new JsonObject { ["id"] = id }))["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _runner.DebugOf(runId)?.Paused is not null, "the run to pause");

        var args = new JsonObject { ["id"] = id, ["runId"] = runId, ["path"] = "main.js", ["lines"] = new JsonArray(5), ["command"] = "resume", ["frame"] = 0, ["expression"] = "1", ["ref"] = "o1" };
        // A full cloud viewer may do what the window does (the Cloud Link lets the calls through, below).
        var others = new[] { Actor.CloudViewer("visitor@example.test", "read"), new Actor(Actor.Agent, "Photos/Dev"),
            new Actor(Actor.Concierge, null), new Actor(Actor.Trigger, null), Actor.ExternalClient("a paired program") };
        foreach (var actor in others)
        {
            using var _ = Actor.Use(actor);
            foreach (var method in ScriptsRpc.WindowOnly)
                Assert.Equal(ScriptsRpc.WindowOnlyRefusal, (await Assert.ThrowsAsync<RpcException>(() => Call(method, (JsonObject)args.DeepClone()))).Message);
            // What any viewer reads: the breakpoints, and that the run is paused and where; never the stack.
            Assert.Single((await Call("scripts.breakpoints", new JsonObject { ["id"] = id })).AsArray());
            var paused = (await Call("scripts.debugState", new JsonObject { ["id"] = id }))["paused"]!;
            Assert.Equal(("main.js", 2), (paused["file"]!.GetValue<string>(), paused["line"]!.GetValue<int>()));
            Assert.Null(paused["frames"]);
            Assert.Equal(2, (await Call("scripts.runGet", new JsonObject { ["runId"] = runId }))["paused"]!["line"]!.GetValue<int>());
        }
        Assert.Equal([new("main.js", 2)], _store.Breakpoints(id));
        Assert.NotNull(_runner.DebugOf(runId)!.Paused); // nobody moved it

        // The Cloud Link lets a full viewer's calls through and refuses a Visitor's before they reach the core's scripts; the reads pass.
        foreach (var method in ScriptsRpc.WindowOnly)
        {
            Assert.Null(RemoteAccess.Refusal(method, null, RemoteAccess.Full));
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal(method, null, RemoteAccess.Read));
            Assert.DoesNotContain(method, ScriptsRpc.Changes);
        }
        foreach (var read in new[] { "scripts.breakpoints", "scripts.debugState" })
            Assert.Null(RemoteAccess.Refusal(read, null, RemoteAccess.Read));
        string[] pushes = [ScriptsRpc.DebugPausedEvent, ScriptsRpc.DebugResumedEvent, ScriptsRpc.BreakpointsEvent];
        Assert.All(pushes, e => Assert.Equal(RemoteAccess.Read, PushAccess.Of(e)));

        await Call("scripts.debugCommand", new JsonObject { ["runId"] = runId, ["command"] = "resume" });
        await _runner.WhenIdleAsync();
    }

    // ------------------------------------------------------------------ the launch

    [Fact]
    public async Task ADebugLaunch_StartsTheModulesDebugEntry_WithTheMainFilesName_AndNothingElseChanges()
    {
        var exported = Directory.CreateTempSubdirectory("yawble-script-export-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(exported, "src"));
            File.WriteAllText(Path.Combine(exported, "src", "main.js"), "import { log } from 'yawble';\n");
            await using var kit = await LaunchKit.StartAsync();
            var node = new FakeNode(@"C:\Program Files\nodejs\node.exe", new Version(22, 11, 0));
            JsonObject? debug = null, plain = null;
            var moduleFiles = new List<string>();
            var debugLaunch = new ScriptLaunch(exported, "src/main.js", node, _ => { }, debug: true);
            kit.Backend.Script = (request, process) =>
            {
                debug = request;
                moduleFiles.AddRange(Directory.GetFiles(Path.Combine(debugLaunch.RunFolder!, "node_modules", "yawble")).Select(Path.GetFileName)!);
                process.Exit(0);
                return Task.CompletedTask;
            };
            await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "script", null, Probe: debugLaunch), Ct);
            var plainLaunch = new ScriptLaunch(exported, "src/main.js", node, _ => { });
            kit.Backend.Script = (request, process) => { plain = request; process.Exit(0); return Task.CompletedTask; };
            await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "script", null, Probe: plainLaunch), Ct);

            static string[] Env(JsonObject r) => [.. r["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>())];
            var layout = kit.Layout("dev1", AgentCli.Claude);
            Assert.Equal(CommandLine.Join(layout.Os, [node.Path, Path.Combine(debugLaunch.RunFolder!, "node_modules", "yawble", ScriptLaunch.DebugEntry)]),
                debug!["process"]!["commandLine"]!.GetValue<string>());
            Assert.Contains("YAWBLE_SCRIPT_DEBUG=1", Env(debug));
            Assert.Contains("YAWBLE_SCRIPT_MAIN=src/main.js", Env(debug));
            Assert.Equal(ScriptLaunch.ModuleFiles.Order(), moduleFiles.Order());
            Assert.Contains(ScriptLaunch.DebugEntry, moduleFiles);

            // Any other run: Node.js starts the main file, and nothing says Debug.
            Assert.Equal(CommandLine.Join(layout.Os, [node.Path, Path.Combine(plainLaunch.RunFolder!, "src", "main.js")]), plain!["process"]!["commandLine"]!.GetValue<string>());
            Assert.DoesNotContain(Env(plain), e => e.StartsWith("YAWBLE_SCRIPT_DEBUG", StringComparison.Ordinal) || e.StartsWith("YAWBLE_SCRIPT_MAIN", StringComparison.Ordinal));
            // No inspect option, no port: the sandbox request differs only in its process (the command line and the two variables).
            Assert.DoesNotContain("--inspect", debug.ToJsonString());
            static string Without(JsonObject r)
            {
                var copy = (JsonObject)r.DeepClone();
                copy.Remove("process");
                return System.Text.RegularExpressions.Regex.Replace(copy.ToJsonString(), @"127\.0\.0\.1:\d+|""port"":\d+|r-[0-9a-f]{24}|yr-[0-9a-f]{8}|yawrt_[A-Za-z0-9_-]+", "<run>");
            }
            Assert.Equal(Without(plain), Without(debug));
            debugLaunch.CleanUp();
            plainLaunch.CleanUp();
        }
        finally
        {
            try { Directory.Delete(exported, true); } catch (IOException) { }
        }
    }

    private sealed class Launcher : IScriptLauncher
    {
        public Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> Run { get; set; } = (_, _) => Task.FromResult(Done(RunEnd.Completed));

        public static LaunchOutcome Done(RunEnd end, int? exit = 0, string? reason = null) =>
            new("r-test", end, reason, exit is null ? null : new SupervisedExit(end, exit, false, TimeSpan.Zero, null, false), []);

        public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct) => Run(request, ct);

        public bool Stop(string runKey) => false;
    }
}
