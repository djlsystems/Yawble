using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Concierge;
using Yawble.Core.Launch;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// What the Concierge reads of a paused Debug run (script_paused), and what the code concierge is told of one: the
/// place, the call stack and a frame's variables, read only. A fake launcher whose "process" plays the run's debug
/// helper: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptPausedToolTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private ScriptChatRig _r = null!;
    private readonly List<string> _given = [];
    private readonly TaskCompletionSource _release = new();

    public async ValueTask InitializeAsync() => _r = await ScriptChatRig.StartAsync();

    public async ValueTask DisposeAsync()
    {
        _release.TrySetResult();
        await _r.DisposeAsync();
    }

    private async Task<string> Ok(string tool, JsonObject args, ConciergeTools? tools = null)
    {
        var (text, isError) = await (tools ?? _r.Tools()).CallToolAsync(tool, args.DeepClone().AsObject(), Ct);
        Assert.False(isError, text);
        return text;
    }

    private static ScriptCodeMessage User(string text) => new(1, 1, "user", text, "2026-11-29T10:00:00Z", null, null, null, [], null, null, null);

    private static JsonObject Of() => new() { ["team"] = "Photos", ["script"] = "Sorter" };

    private static async Task<JsonNode?> Ask(LaunchRequest request, string method, JsonObject? args = null)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = args }.ToJsonString();
        return JsonNode.Parse((await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body), Ct)).Json!)!["result"];
    }

    private static readonly JsonObject Paused = new()
    {
        ["reason"] = "breakpoint",
        ["frames"] = new JsonArray(
            new JsonObject { ["id"] = "f0", ["function"] = "request", ["file"] = null, ["line"] = 30, ["column"] = 1, ["scopes"] = new JsonArray() },
            new JsonObject { ["id"] = "f1", ["function"] = "sort", ["file"] = "lib/pipes.js", ["line"] = 14, ["column"] = 3,
                ["scopes"] = new JsonArray(new JsonObject { ["type"] = "local", ["name"] = "sort", ["ref"] = "scope-sort" }, new JsonObject { ["type"] = "module", ["name"] = null, ["ref"] = "scope-module" }) },
            new JsonObject { ["id"] = "f2", ["function"] = "", ["file"] = "main.js", ["line"] = 9, ["column"] = 1,
                ["scopes"] = new JsonArray(new JsonObject { ["type"] = "module", ["name"] = null, ["ref"] = "scope-main" }) },
            new JsonObject { ["id"] = "f3", ["function"] = "run", ["file"] = null, ["line"] = 500, ["column"] = 1, ["scopes"] = new JsonArray() }),
    };

    /// <summary>The run's process: it pauses (when told to) and answers what it is asked until the test lets it end.</summary>
    private void Play(bool pause)
    {
        _r.Launcher.Run = async (request, ct) =>
        {
            if (pause) await Ask(request, "debug.paused", (JsonObject)Paused.DeepClone());
            while (!_release.Task.IsCompleted && !ct.IsCancellationRequested)
            {
                if ((await Ask(request, "debug.next"))?["command"] is not JsonObject command) { await Task.Delay(20, CancellationToken.None); continue; }
                lock (_given) _given.Add(command["kind"]!.GetValue<string>());
                var properties = command["ref"]?.GetValue<string>() switch
                {
                    "scope-sort" => new JsonArray(
                        new JsonObject { ["name"] = "list", ["value"] = new JsonObject { ["type"] = "object", ["subtype"] = "array", ["text"] = "Array(2)", ["ref"] = "obj-list" } },
                        new JsonObject { ["name"] = "n", ["value"] = new JsonObject { ["type"] = "number", ["text"] = "4" } }),
                    "scope-module" => new JsonArray(new JsonObject { ["name"] = "limit", ["value"] = new JsonObject { ["type"] = "number", ["text"] = "10" } }),
                    "scope-main" => new JsonArray(new JsonObject { ["name"] = "photos", ["value"] = new JsonObject { ["type"] = "string", ["text"] = "\"inbox\"" } }),
                    "obj-list" => new JsonArray(new JsonObject { ["name"] = "0", ["value"] = new JsonObject { ["type"] = "string", ["text"] = "\"a.jpg\"" } }),
                    _ => [],
                };
                await Ask(request, "debug.result", new JsonObject { ["id"] = command["id"]!.GetValue<string>(), ["value"] = new JsonObject { ["properties"] = properties, ["more"] = 0 } });
            }
            return ScriptChatRig.FakeLauncher.Completed;
        };
    }

    private async Task<(ScriptRow Script, long RunId)> DebugRun(bool pause)
    {
        var script = await _r.SavedScript();
        _r.Store.SetBreakpoints(script.Id, "lib/pipes.js", [14]);
        Play(pause);
        var started = await _r.Rpc.DispatchAsync("scripts.debugStart", new JsonObject { ["id"] = script.Id }, Ct);
        var runId = started!["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _r.Runner.DebugOf(runId) is { } s && (!pause || s.Paused is not null), "the Debug run to be going");
        return (script, runId);
    }

    [Fact]
    public async Task WithNoDebugRun_OrOneThatGoes_TheToolSaysSo_WithTheScriptsBreakpoints()
    {
        var script = await _r.SavedScript();
        Assert.Equal("Sorter has no Debug run going. The person starts one with Debug on the Scripts page.\nbreakpoints: none", await Ok("script_paused", Of()));
        _r.Store.SetBreakpoints(script.Id, "main.js", [2, 7]);
        Assert.EndsWith("breakpoints: main.js:2, main.js:7", await Ok("script_paused", Of()));

        Play(pause: false);
        var runId = (await _r.Rpc.DispatchAsync("scripts.debugStart", new JsonObject { ["id"] = script.Id }, Ct))!["runId"]!.GetValue<long>();
        await Wait.UntilAsync(() => _r.Runner.DebugOf(runId) is not null, "the Debug run to be going");
        Assert.Equal($"Sorter's Debug run {runId} is going, not paused.\nbreakpoints: main.js:2, main.js:7", await Ok("script_paused", Of()));
        _release.SetResult();
        await _r.Runner.WhenIdleAsync();
    }

    [Fact]
    public async Task APausedRun_IsReadWithItsPlaceStackAndVariables_AndNothingMovesIt()
    {
        var (_, runId) = await DebugRun(pause: true);

        var read = await Ok("script_paused", Of());
        Assert.Equal(string.Join('\n',
            $"Sorter: Debug run {runId} is paused at lib/pipes.js:14 on a breakpoint.",
            "While paused it holds: one of the 4 script run slots.",
            "call stack (innermost first; the number is the frame):",
            "  (1 frame(s) inside Node.js or the Yawble module)",
            "  1 sort lib/pipes.js:14   <- the variables below are this frame's",
            "  2 (top level) main.js:9",
            "  (1 frame(s) inside Node.js or the Yawble module)",
            "local (sort) variables:",
            "  list = Array(2)   (an object: open it with open \"obj-list\")",
            "  n = 4",
            "module variables:",
            "  limit = 10",
            "breakpoints: lib/pipes.js:14"), read);

        // Another frame, and one object opened a level.
        var outer = await Ok("script_paused", new JsonObject { ["team"] = "Photos", ["script"] = "Sorter", ["frame"] = 2 });
        Assert.Contains("  2 (top level) main.js:9   <- the variables below are this frame's", outer);
        Assert.Contains("  photos = \"inbox\"", outer);
        var opened = await Ok("script_paused", new JsonObject { ["team"] = "Photos", ["script"] = "Sorter", ["open"] = "obj-list" });
        Assert.Contains("properties of that object:\n  0 = \"a.jpg\"", opened);
        Assert.DoesNotContain("call stack", opened);
        var (bad, isError) = await _r.Tools().CallToolAsync("script_paused", new JsonObject { ["team"] = "Photos", ["script"] = "Sorter", ["frame"] = 9 }, Ct);
        Assert.True(isError);
        Assert.Contains("there is no frame 9; the frames are 0 to 3", bad);

        // It only reads: the run was asked for properties, never to go on; it is still paused where it was.
        lock (_given) Assert.All(_given, kind => Assert.Equal("properties", kind));
        Assert.Equal(("lib/pipes.js", 14), (_r.Runner.DebugOf(runId)!.Paused!.File, _r.Runner.DebugOf(runId)!.Paused!.Line));
        Assert.Equal(ScriptToolClass.Read, ScriptChatTools.ClassOf("script_paused"));
        Assert.DoesNotContain(ScriptChatTools.Names, n => n.Contains("debug", StringComparison.Ordinal) || n.Contains("step", StringComparison.Ordinal) || n.Contains("breakpoint", StringComparison.Ordinal));

        // A turn that did not start at this computer reads where the run is paused, not its stack or values.
        var remote = await Ok("script_paused", Of(), _r.Tools(remote: true));
        Assert.Equal($"Sorter: Debug run {runId} is paused at lib/pipes.js:14 on a breakpoint.\nIts call stack and values are read at the computer itself.\nbreakpoints: lib/pipes.js:14", remote);

        _release.SetResult();
        await _r.Rpc.DispatchAsync("scripts.stop", new JsonObject { ["runId"] = runId }, Ct);
        await _r.Runner.WhenIdleAsync();
    }

    [Fact]
    public async Task ReadingAPausedRun_DoesNotCountAsThePersonDoingSomething()
    {
        var idle = new TaskCompletionSource();
        var waits = new FakeWaits();
        using var session = new ScriptDebugSession(1, 1, [], waits, TimeProvider.System, () => idle.TrySetResult()) { IdleAfter = TimeSpan.FromMilliseconds(700) };
        session.OnPaused((JsonObject)Paused.DeepClone());
        var began = DateTime.UtcNow;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var helper = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
                if ((await session.NextAsync(TimeSpan.FromMilliseconds(100), Ct))["command"] is JsonObject c)
                    session.OnResult(new JsonObject { ["id"] = c["id"]!.GetValue<string>(), ["value"] = new JsonObject { ["properties"] = new JsonArray(), ["more"] = 0 } });
        }, Ct);
        // A reader keeps reading: the run is still stopped when its limit passes.
        while (!idle.Task.IsCompleted && DateTime.UtcNow - began < TimeSpan.FromSeconds(10))
        {
            await ScriptDebugText.PausedAsync(session, session.Paused!, null, null, Ct);
            await Task.Delay(100, Ct);
        }
        Assert.True(idle.Task.IsCompleted);
        Assert.True(DateTime.UtcNow - began < TimeSpan.FromSeconds(5));
        stop.Cancel();
        await helper;
    }

    [Fact]
    public async Task AnUncaughtError_IsToldWithItsText_AndTheCodeConciergesPromptNamesThePausedRunAndItsFile()
    {
        var waits = new FakeWaits();
        using var session = new ScriptDebugSession(31, 1, [], waits, TimeProvider.System, () => { });
        var thrown = (JsonObject)Paused.DeepClone();
        (thrown["reason"], thrown["error"]) = ("error", "TypeError: Cannot read properties of undefined (reading 'trim')\n    at sort (lib/pipes.js:14:20)");
        session.OnPaused(thrown);
        var place = ScriptDebugText.Place(session, session.Paused!);
        Assert.Equal("Debug run 31 is paused at lib/pipes.js:14 on an uncaught error (TypeError: Cannot read properties of undefined (reading 'trim')); the values are as they were at the throw.", place);

        var script = new ScriptRow(1, "sorter", "Sorter", "Sorts.", null, "", "");
        var names = new ScriptTeamNames([], [], []);
        var prompt = ScriptCodePrompt.Build(script, "Photos", ["Photos"], names, null, null, null, [User("why is it undefined?")], place, "/home/ctx/paused-run.txt");
        Assert.Contains("## The paused Debug run\n" + place + "\nIts call stack and the values of its variables, as they were when this turn began, are in this file: /home/ctx/paused-run.txt",
            prompt.ReplaceLineEndings("\n"));
        Assert.Contains("only the person continues, steps or stops the run", prompt);
        // With no run paused the prompt says nothing of one.
        Assert.DoesNotContain("paused Debug run", ScriptCodePrompt.Build(script, "Photos", ["Photos"], names, null, null, null, [User("hi")]));
    }
}
