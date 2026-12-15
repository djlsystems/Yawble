using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// Breakpoints as they are kept (migration 0069), a Debug run's session (where it is paused, the commands the person
/// gives it, the stop of a run left paused) and the run's own debug calls on its bus. A temporary database and a
/// test that plays the run's debug helper: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptDebugTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly ScriptStore _store;
    private readonly ScriptUse _script;
    private readonly FakeWaits _waits = new();

    public ScriptDebugTests()
    {
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        var team = ScriptTestKit.Team(_db, "ops");
        _script = ScriptTestKit.Enabled(_store, team, "logger", "Logger", "", ScriptTestKit.Member(_db, team, "Logger"));
    }

    public void Dispose() => _db.Dispose();

    private static JsonObject Frame(string id, string function, string? file, int line, params (string Type, string Ref)[] scopes) => new()
    {
        ["id"] = id, ["function"] = function, ["file"] = file, ["line"] = line, ["column"] = 3,
        ["scopes"] = new JsonArray([.. scopes.Select(s => (JsonNode?)new JsonObject { ["type"] = s.Type, ["name"] = null, ["ref"] = s.Ref })]),
    };

    private static JsonObject PausedAt(string reason, params JsonObject[] frames) => new() { ["reason"] = reason, ["frames"] = new JsonArray([.. frames]) };

    private ScriptDebugSession Session(Action? idle = null, TimeSpan? idleAfter = null, TimeProvider? clock = null, params ScriptBreakpoint[] breakpoints) =>
        new(7, _script.Id, breakpoints, _waits, clock ?? TimeProvider.System, idle ?? (() => { }))
        {
            CommandWait = TimeSpan.FromMilliseconds(400), IdleAfter = idleAfter ?? ScriptDebugSession.IdleLimit,
        };

    // ------------------------------------------------------------------ the store

    [Fact]
    public void Breakpoints_AreKeptPerScriptByFileAndLine_SetAFileAtATime_AndGoWithTheScript()
    {
        Assert.Empty(_store.Breakpoints(_script.ScriptId));
        _store.SetBreakpoints(_script.ScriptId, "main.js", [12, 3, 12]);
        _store.SetBreakpoints(_script.ScriptId, "lib/pipes.js", [1]);
        Assert.Equal([new("lib/pipes.js", 1), new("main.js", 3), new("main.js", 12)], _store.Breakpoints(_script.ScriptId));

        // A file's lines are these and no others; the other file's stay.
        _store.SetBreakpoints(_script.ScriptId, "main.js", [4]);
        Assert.Equal([new("lib/pipes.js", 1), new("main.js", 4)], _store.Breakpoints(_script.ScriptId));
        Assert.Equal([new("lib/pipes.js", 1), new("main.js", 4)], new ScriptStore(_db.ConnectionString).Breakpoints(_script.ScriptId)); // kept in the database

        Assert.Throws<ArgumentException>(() => _store.SetBreakpoints(_script.ScriptId, "main.js", [0]));
        Assert.Throws<ArgumentException>(() => _store.SetBreakpoints(_script.ScriptId, "", [1]));
        Assert.Throws<ArgumentException>(() => _store.SetBreakpoints(_script.ScriptId, "main.js", Enumerable.Range(1, ScriptStore.MaxBreakpoints)));
        Assert.Equal([new("lib/pipes.js", 1), new("main.js", 4)], _store.Breakpoints(_script.ScriptId)); // a refused set changes nothing

        // A breakpoint moves with the line the run put it on, and with its file.
        Assert.True(_store.MoveBreakpoint(_script.ScriptId, "main.js", 4, 6));
        Assert.False(_store.MoveBreakpoint(_script.ScriptId, "main.js", 4, 6)); // it is no longer on line 4
        _store.SetBreakpoints(_script.ScriptId, "lib/deep/a.js", [2]);
        _store.RenameBreakpoints(_script.ScriptId, "main.js", "start.js");
        _store.RenameBreakpoints(_script.ScriptId, "lib", "parts");
        Assert.Equal([new("parts/deep/a.js", 2), new("parts/pipes.js", 1), new("start.js", 6)], _store.Breakpoints(_script.ScriptId));
        _store.DeleteBreakpoints(_script.ScriptId, "parts/deep");
        _store.DeleteBreakpoints(_script.ScriptId, "start.js");
        Assert.Equal([new("parts/pipes.js", 1)], _store.Breakpoints(_script.ScriptId));

        using (var c = new SqliteConnection(_db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"PRAGMA foreign_keys = ON; DELETE FROM scripts WHERE id = {_script.ScriptId}; SELECT COUNT(*) FROM script_breakpoints;";
            Assert.Equal(0L, cmd.ExecuteScalar());
        }
    }

    [Fact]
    public void ARunSaysWhetherItIsADebugRun()
    {
        var plain = _store.StartRun(_script.Id, "person", null, null, test: false, working: true);
        var debug = _store.StartRun(_script.Id, "person", null, null, test: false, working: true, debug: true);
        Assert.False(_store.Run(plain)!.Debug);
        Assert.True(_store.Run(debug)!.Debug);
        Assert.Equal([true, false], _store.Runs(_script.Id, 10).Select(r => r.Debug));
    }

    // ------------------------------------------------------------------ the session

    [Fact]
    public void ThePausedPlace_IsTheScriptsOwnTopFrame_AndPausedTimeIsWaitingTime()
    {
        using var session = Session();
        var changes = new List<bool>();
        session.Changed += s => changes.Add(s.Paused is not null);
        Assert.Null(session.Paused);

        session.OnPaused(PausedAt("breakpoint",
            Frame("f0", "request", null, 88, ("local", "o1")),           // inside the Yawble module
            Frame("f1", "sort", "lib/pipes.js", 14, ("local", "o2"), ("closure", "o3")),
            Frame("f2", "", "main.js", 9, ("module", "o4"))));
        var paused = session.Paused!;
        Assert.Equal(("breakpoint", "lib/pipes.js", 14, null), (paused.Reason, paused.File, paused.Line, paused.Error));
        Assert.Equal([false, true, true], paused.Frames.Select(f => f.Own));
        Assert.Equal(["request", "sort", "(top level)"], paused.Frames.Select(f => f.Function));
        Assert.Equal(["local", "closure"], paused.Frames[1].Scopes.Select(s => s.Type));
        Assert.Equal(1, _waits.Open); // the timeout clock is stopped

        // A step pauses again without the clock starting in between twice.
        session.OnPaused(PausedAt("step", Frame("f1", "sort", "lib/pipes.js", 15)));
        Assert.Equal(("step", 15, 1), (session.Paused!.Reason, session.Paused.Line, _waits.Open));

        session.OnResumed();
        Assert.Null(session.Paused);
        Assert.Equal(0, _waits.Open);
        session.OnResumed(); // said twice: nothing more
        Assert.Equal([true, true, false], changes);

        session.OnPaused(new JsonObject { ["reason"] = "error", ["error"] = "TypeError: x is undefined", ["frames"] = new JsonArray(Frame("f0", "", "main.js", 3)) });
        Assert.Equal(("error", "TypeError: x is undefined"), (session.Paused!.Reason, session.Paused.Error));
    }

    [Fact]
    public void WhatTheRunSays_IsCutToSize()
    {
        using var session = Session();
        var frames = Enumerable.Range(0, 80).Select(i => Frame("f" + i, new string('n', 900), "main.js", i + 1,
            [.. Enumerable.Range(0, 30).Select(s => ("local", "o" + s))])).ToArray();
        var report = PausedAt("something else", frames);
        report["error"] = new string('e', 5000);
        session.OnPaused(report);
        var paused = session.Paused!;
        Assert.Equal("breakpoint", paused.Reason); // a reason it does not know is a breakpoint
        Assert.Equal(ScriptDebugSession.MaxFrames, paused.Frames.Count);
        Assert.All(paused.Frames, f => Assert.True(f.Function.Length <= 201 && f.Scopes.Count == ScriptDebugSession.MaxScopes));

        // A frame without an id is left out; a pause with no frame of the script has no place.
        session.OnPaused(PausedAt("breakpoint", new JsonObject { ["function"] = "x", ["file"] = "main.js", ["line"] = 2 }, Frame("f1", "inner", null, 5)));
        Assert.Equal((null, 0, 1), (session.Paused!.File, session.Paused.Line, session.Paused.Frames.Count));
    }

    [Fact]
    public async Task ACommand_GoesToTheRunAtItsNextAsk_AndComesBackWithItsAnswer()
    {
        using var session = Session();
        session.OnPaused(PausedAt("breakpoint", Frame("frame-a", "sort", "main.js", 4, ("local", "o1"))));

        var none = await session.NextAsync(TimeSpan.FromMilliseconds(50), Ct);
        Assert.Empty(none); // nothing asked yet: the helper asks again

        var stepping = session.CommandAsync("stepOver", null, Ct);
        var next = (await session.NextAsync(TimeSpan.FromSeconds(5), Ct))["command"]!.AsObject();
        Assert.Equal("stepOver", next["kind"]!.GetValue<string>());
        session.OnResult(new JsonObject { ["id"] = next["id"]!.GetValue<string>(), ["value"] = new JsonObject() });
        Assert.Empty(await stepping);

        // An expression is evaluated in the frame the person selected, by the run's own name for it.
        var evaluating = session.EvaluateAsync(0, "pipes.length", Ct);
        var asked = (await session.NextAsync(TimeSpan.FromSeconds(5), Ct))["command"]!.AsObject();
        Assert.Equal(("evaluate", "frame-a", "pipes.length"), (asked["kind"]!.GetValue<string>(), asked["frame"]!.GetValue<string>(), asked["expression"]!.GetValue<string>()));
        session.OnResult(new JsonObject { ["id"] = asked["id"]!.GetValue<string>(), ["value"] = new JsonObject
            { ["value"] = new JsonObject { ["type"] = "number", ["text"] = "3" } } });
        var value = (await evaluating)["value"]!;
        Assert.Equal(("number", "3", null), (value["type"]!.GetValue<string>(), value["text"]!.GetValue<string>(), value["ref"]));

        // One that throws is an answer too, not a failed call.
        var throwing = session.EvaluateAsync(0, "nope.x", Ct);
        asked = (await session.NextAsync(TimeSpan.FromSeconds(5), Ct))["command"]!.AsObject();
        session.OnResult(new JsonObject { ["id"] = asked["id"]!.GetValue<string>(), ["value"] = new JsonObject { ["error"] = "ReferenceError: nope is not defined" } });
        Assert.Equal("ReferenceError: nope is not defined", (await throwing)["error"]!.GetValue<string>());

        // An object's properties, one level, cut to the most a level shows.
        var opening = session.PropertiesAsync("o1", Ct);
        asked = (await session.NextAsync(TimeSpan.FromSeconds(5), Ct))["command"]!.AsObject();
        Assert.Equal(("properties", "o1"), (asked["kind"]!.GetValue<string>(), asked["ref"]!.GetValue<string>()));
        var many = new JsonArray([.. Enumerable.Range(0, ScriptDebugSession.MaxProperties + 5).Select(i => (JsonNode?)new JsonObject
            { ["name"] = "p" + i, ["value"] = new JsonObject { ["type"] = "object", ["subtype"] = "array", ["text"] = new string('x', 2000), ["ref"] = "o" + (i + 10) } })]);
        session.OnResult(new JsonObject { ["id"] = asked["id"]!.GetValue<string>(), ["value"] = new JsonObject { ["properties"] = many, ["more"] = 7 } });
        var opened = await opening;
        Assert.Equal((ScriptDebugSession.MaxProperties, 12), (opened["properties"]!.AsArray().Count, opened["more"]!.GetValue<int>()));
        var first = opened["properties"]![0]!;
        Assert.Equal(("p0", "array", "o10", ScriptDebugSession.MaxText + 1), (first["name"]!.GetValue<string>(), first["value"]!["subtype"]!.GetValue<string>(),
            first["value"]!["ref"]!.GetValue<string>(), first["value"]!["text"]!.GetValue<string>().Length));
    }

    [Fact]
    public async Task ACommand_IsRefusedWhenTheRunIsNotPaused_WhenItRefuses_AndWhenItDoesNotAnswer()
    {
        using var session = Session();
        Assert.Equal(ScriptDebugSession.NotPaused, (await Assert.ThrowsAsync<ScriptProblem>(() => session.CommandAsync("resume", null, Ct))).Message);
        Assert.Equal(ScriptDebugSession.NotPaused, (await Assert.ThrowsAsync<ScriptProblem>(() => session.EvaluateAsync(0, "x", Ct))).Message);

        session.OnPaused(PausedAt("breakpoint", Frame("f0", "", "main.js", 4)));
        Assert.Equal("there is no such frame", (await Assert.ThrowsAsync<ScriptProblem>(() => session.EvaluateAsync(3, "x", Ct))).Message);
        Assert.Equal("there is nothing to evaluate", (await Assert.ThrowsAsync<ScriptProblem>(() => session.EvaluateAsync(0, "  ", Ct))).Message);
        await Assert.ThrowsAsync<ScriptProblem>(() => session.EvaluateAsync(0, new string('x', ScriptDebugSession.MaxExpression + 1), Ct));

        var refused = session.CommandAsync("stepOut", null, Ct);
        var asked = (await session.NextAsync(TimeSpan.FromSeconds(5), Ct))["command"]!.AsObject();
        session.OnResult(new JsonObject { ["id"] = asked["id"]!.GetValue<string>(), ["error"] = "the inspector said no" });
        Assert.Equal("the inspector said no", (await Assert.ThrowsAsync<ScriptProblem>(() => refused)).Message);

        // Nobody answers (the helper is gone): the person is told, after the command's wait.
        Assert.Equal("the run did not answer", (await Assert.ThrowsAsync<ScriptProblem>(() => session.CommandAsync("resume", null, Ct))).Message);
    }

    [Fact]
    public async Task WhenTheRunEnds_ItIsNoLongerPaused_ALastMoveIsDone_AndAnythingElseWaitingIsToldSo()
    {
        var session = Session();
        var changes = new List<bool>();
        session.Changed += s => changes.Add(s.Paused is not null);
        session.OnPaused(PausedAt("error", Frame("f0", "", "main.js", 4)));
        // Continue after an uncaught error: the run ends before it can answer. That is what was asked for.
        var resume = session.CommandAsync("resume", null, Ct);
        var evaluate = session.EvaluateAsync(0, "x", Ct);

        session.Dispose();

        Assert.Empty(await resume);
        Assert.Equal(ScriptDebugSession.Ended, (await Assert.ThrowsAsync<ScriptProblem>(() => evaluate)).Message);
        Assert.Null(session.Paused);
        Assert.Equal(0, _waits.Open);
        Assert.Equal([true, false], changes);
        Assert.Equal(ScriptDebugSession.Ended, (await Assert.ThrowsAsync<ScriptProblem>(() => session.CommandAsync("resume", null, Ct))).Message);
        Assert.Empty(await session.NextAsync(TimeSpan.FromSeconds(5), Ct)); // the helper's ask ends at once
        session.OnPaused(PausedAt("breakpoint", Frame("f0", "", "main.js", 4))); // said late: ignored
        Assert.Null(session.Paused);
    }

    [Fact]
    public async Task ARunLeftPausedWithNothingDone_IsStopped_AndEachThingThePersonDoesStartsTheWaitAgain()
    {
        Assert.Equal(TimeSpan.FromMinutes(30), ScriptDebugSession.IdleLimit);
        var idle = new TaskCompletionSource();
        var clock = new SteppedTimeProvider();
        using var session = Session(() => idle.TrySetResult(), TimeSpan.FromMilliseconds(600), clock: clock);

        // A run that goes is never stopped for sitting.
        clock.Advance(TimeSpan.FromMilliseconds(800));
        Assert.False(idle.Task.IsCompleted);

        session.OnPaused(PausedAt("breakpoint", Frame("f0", "", "main.js", 4)));
        var began = clock.Now;
        // The person does something before the limit: the wait starts again each time.
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(300));
            var doing = session.PropertiesAsync("o1", Ct);
            var asked = (await session.NextAsync(TimeSpan.FromSeconds(5), Ct))["command"]!.AsObject();
            session.OnResult(new JsonObject { ["id"] = asked["id"]!.GetValue<string>(), ["value"] = new JsonObject() });
            await doing;
        }
        Assert.False(idle.Task.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(600));
        await idle.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(clock.Now - began >= TimeSpan.FromMilliseconds(1400));
    }

    [Fact]
    public async Task ABreakpointTheRunMoved_IsToldOnce_AndChangedBreakpointsGoToTheRun()
    {
        using var session = Session(null, null, null, new ScriptBreakpoint("main.js", 4), new ScriptBreakpoint("lib/pipes.js", 2));
        Assert.Equal(["main.js:4", "lib/pipes.js:2"], session.Start()["breakpoints"]!.AsArray().Select(b => $"{b!["file"]!.GetValue<string>()}:{b["line"]!.GetValue<int>()}"));
        var moved = new List<(ScriptBreakpoint From, int To)>();
        session.Moved += (_, from, to) => moved.Add((from, to));

        session.OnBreakpoints(new JsonObject { ["resolved"] = new JsonArray(
            new JsonObject { ["file"] = "main.js", ["line"] = 4, ["actual"] = 6 },
            new JsonObject { ["file"] = "lib/pipes.js", ["line"] = 2, ["actual"] = 2 },   // stayed where it was
            new JsonObject { ["file"] = "other.js", ["line"] = 1, ["actual"] = 9 }) });   // not one of the run's
        Assert.Equal([(new ScriptBreakpoint("main.js", 4), 6)], moved);
        session.OnBreakpoints(new JsonObject { ["resolved"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 4, ["actual"] = 6 }) });
        Assert.Single(moved);

        // The person clicks another line while the run goes: the run is given the new set, paused or not.
        session.SetBreakpoints([new ScriptBreakpoint("main.js", 9)]);
        var command = (await session.NextAsync(TimeSpan.FromSeconds(5), Ct))["command"]!.AsObject();
        Assert.Equal(("setBreakpoints", "main.js", 9), (command["kind"]!.GetValue<string>(), command["breakpoints"]![0]!["file"]!.GetValue<string>(),
            command["breakpoints"]![0]!["line"]!.GetValue<int>()));
    }

    // ------------------------------------------------------------------ the run's bus

    private static async Task<JsonObject> Call(ScriptBus bus, string method, JsonObject? args = null)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = method, ["params"] = args }.ToJsonString();
        var reply = await bus.HandleAsync(Encoding.UTF8.GetBytes(body), Ct);
        Assert.Equal(200, reply.Status);
        return JsonNode.Parse(reply.Json!)!.AsObject();
    }

    private ScriptBus Bus(ScriptDebugSession? debug, IScriptCalls? calls = null, bool test = false)
    {
        var run = _store.StartRun(_script.Id, "person", null, null, test, true, debug: debug is not null);
        return new ScriptBus(new ScriptRunContext(run, _script, null, [], test), _store, calls, _waits, Ct, debug)
            { QuickWait = TimeSpan.FromMilliseconds(50), PollWait = TimeSpan.FromMilliseconds(150) };
    }

    [Fact]
    public async Task TheDebugCalls_AreRefusedForARunThatIsNotADebugRun()
    {
        var bus = Bus(debug: null);
        foreach (var method in new[] { "debug.start", "debug.paused", "debug.resumed", "debug.next", "debug.result", "debug.breakpoints", "debug.anything" })
        {
            var error = (await Call(bus, method))["error"]!;
            Assert.Equal("this run is not a Debug run: it has no breakpoints", error["message"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ADebugRunsHelper_GetsItsBreakpoints_SaysWhereItPaused_AndIsGivenThePersonsCommands()
    {
        using var session = Session(null, null, null, new ScriptBreakpoint("main.js", 4));
        var bus = Bus(session);

        var start = (await Call(bus, "debug.start"))["result"]!;
        Assert.Equal(("main.js", 4), (start["breakpoints"]![0]!["file"]!.GetValue<string>(), start["breakpoints"]![0]!["line"]!.GetValue<int>()));
        Assert.Empty((await Call(bus, "debug.next"))["result"]!.AsObject()); // answered after its wait, with nothing

        await Call(bus, "debug.paused", PausedAt("breakpoint", Frame("f0", "", "main.js", 4, ("module", "o1"))));
        Assert.Equal(("main.js", 4), (session.Paused!.File, session.Paused.Line));

        var asking = Call(bus, "debug.next");
        var resume = session.CommandAsync("resume", null, Ct);
        var command = (await asking)["result"]!["command"]!;
        Assert.Equal("resume", command["kind"]!.GetValue<string>());
        await Call(bus, "debug.result", new JsonObject { ["id"] = command["id"]!.GetValue<string>(), ["value"] = new JsonObject() });
        await resume;
        await Call(bus, "debug.resumed");
        Assert.Null(session.Paused);

        var moved = new List<int>();
        session.Moved += (_, _, to) => moved.Add(to);
        await Call(bus, "debug.breakpoints", new JsonObject { ["resolved"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 4, ["actual"] = 5 }) });
        Assert.Equal([5], moved);
        Assert.Equal(-32601, (await Call(bus, "debug.anything"))["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task TheBusSaysWhatTheRunHolds_TheLeaseAndTheCallsThatWait()
    {
        var calls = new HoldingCalls();
        var bus = Bus(debug: null, calls);
        Assert.Empty(bus.Holding());

        await Call(bus, "heavyWork.begin", new JsonObject { ["what"] = "build" });
        Assert.Equal(["the heavy-work lease"], bus.Holding());
        var tell = (await Call(bus, "tell", new JsonObject { ["text"] = "sort these" }))["result"]!["pending"]!.GetValue<string>();
        await Call(bus, "hostTask.run", new JsonObject { ["name"] = "Sign" });
        Assert.Equal(["the heavy-work lease", "a tell that waits for its reply", "a host task that waits (for the person's approval or to end)"], bus.Holding());

        calls.Release.SetResult();
        await Wait.UntilAsync(async () => (await Call(bus, "call.poll", new JsonObject { ["id"] = tell }))["result"]!["pending"] is null, "the tell to end");
        await Call(bus, "heavyWork.end");
        Assert.DoesNotContain("the heavy-work lease", bus.Holding());
        Assert.DoesNotContain("a tell that waits for its reply", bus.Holding());

        // A Test run takes no lease: it holds none.
        var test = Bus(debug: null, new HoldingCalls(), test: true);
        await Call(test, "heavyWork.begin");
        Assert.Empty(test.Holding());
    }

    /// <summary>heavyWork answers at once; a tell and a host task wait until released.</summary>
    private sealed class HoldingCalls : IScriptCalls
    {
        public TaskCompletionSource Release { get; } = new();

        public bool Knows(string method) => method is "tell" or "hostTask.run" or "heavyWork.begin" or "heavyWork.end";

        public async Task<JsonNode?> CallAsync(ScriptRunContext run, string method, JsonObject args, IScriptWaits waits, CancellationToken ct)
        {
            if (method is "tell" or "hostTask.run") await Release.Task.WaitAsync(ct);
            return null;
        }
    }
}
