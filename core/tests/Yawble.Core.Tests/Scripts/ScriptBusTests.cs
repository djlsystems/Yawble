using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>The calls a script run makes of the app (the bus side of its gateway). A temporary database and fake calls only.</summary>
public sealed class ScriptBusTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly ScriptStore _store;
    private readonly ScriptUse _script;
    private readonly FakeCalls _calls = new();
    private readonly FakeWaits _waits = new();

    public ScriptBusTests()
    {
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        var team = ScriptTestKit.Team(_db, "ops");
        _script = ScriptTestKit.Enabled(_store, team, "logger", "Logger", "", ScriptTestKit.Member(_db, team, "Logger"));
    }

    public void Dispose() => _db.Dispose();

    private (ScriptBus Bus, long Run) Bus(bool test = false)
    {
        var run = _store.StartRun(_script.Id, test ? "test" : "trigger:4", null, "c", test, false);
        var context = new ScriptRunContext(run, _script, new JsonObject { ["kind"] = "folder", ["added"] = new JsonArray("a.jpg") },
            new JsonObject { ["threshold"] = 0.6 }, test);
        return (new ScriptBus(context, _store, _calls, _waits, Ct) { QuickWait = TimeSpan.FromMilliseconds(50), PollWait = TimeSpan.FromMilliseconds(100) }, run);
    }

    private static async Task<JsonObject> Call(ScriptBus bus, string method, JsonObject? args = null, int status = 200)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = method, ["params"] = args }.ToJsonString();
        var reply = await bus.HandleAsync(Encoding.UTF8.GetBytes(body), Ct);
        Assert.Equal(status, reply.Status);
        var json = JsonNode.Parse(reply.Json!)!.AsObject();
        Assert.Equal(7, json["id"]!.GetValue<int>());
        return json;
    }

    [Fact]
    public async Task RunStart_GivesTheTriggerTheSettingsAndTheSavedValues()
    {
        _store.SavedSet(_script.Id, "seen", new JsonArray("x.jpg"), test: false);
        var (bus, _) = Bus();
        var start = (await Call(bus, "run.start"))["result"]!;
        Assert.Equal(ScriptBus.Api, start["api"]!.GetValue<int>());
        Assert.Equal("folder", start["trigger"]!["kind"]!.GetValue<string>());
        Assert.Equal(0.6, start["settings"]!["threshold"]!.GetValue<double>());
        Assert.Equal("x.jpg", start["saved"]!["seen"]![0]!.GetValue<string>());
        Assert.False(start["test"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SavedSetIsStoredAtOnce_ATestRunsApart_AndOutputIsTheRunsResult()
    {
        var (bus, run) = Bus();
        await Call(bus, "saved.set", new JsonObject { ["name"] = "last", ["value"] = "b.jpg" });
        Assert.Equal("b.jpg", _store.SavedAll(_script.Id, false)["last"]!.GetValue<string>());
        await Call(bus, "saved.set", new JsonObject { ["name"] = "last", ["value"] = null });
        Assert.Empty(_store.SavedAll(_script.Id, false));
        await Call(bus, "output", new JsonObject { ["value"] = new JsonObject { ["logged"] = 3 } });
        Assert.Equal(3, _store.Run(run)!.Result!["logged"]!.GetValue<int>());

        var (test, _) = Bus(test: true);
        await Call(test, "saved.set", new JsonObject { ["name"] = "last", ["value"] = "t.jpg" });
        Assert.Empty(_store.SavedAll(_script.Id, false));
        Assert.Equal("t.jpg", _store.SavedAll(_script.Id, true)["last"]!.GetValue<string>());
        Assert.True((await Call(test, "run.start"))["result"]!["test"]!.GetValue<bool>());

        var refused = await Call(bus, "saved.set", new JsonObject { ["value"] = 1 });
        Assert.Equal("saved.set needs a name", refused["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Report_IsKeptForTheTeamsUse_NewestFirst_TestRunsMarked_AndTellsTheWindow()
    {
        var (bus, run) = Bus();
        var told = 0;
        bus = new ScriptBus(new ScriptRunContext(run, _script, null, new JsonObject(), false), _store, _calls, _waits, Ct) { Reported = () => told++ };
        await Call(bus, "report", new JsonObject { ["text"] = "  Sent \"Invoice\" from a@b.c to +15550100  " });
        await Call(bus, "report", new JsonObject { ["text"] = "Sent \"Reminder\" from a@b.c to +15550100" });
        var (test, testRun) = Bus(test: true);
        await Call(test, "report", new JsonObject { ["text"] = "would send" });

        var reports = _store.Reports(_script.Id, 10);
        Assert.Equal(["would send", "Sent \"Reminder\" from a@b.c to +15550100", "Sent \"Invoice\" from a@b.c to +15550100"], reports.Select(r => r.Text));
        Assert.Equal([true, false, false], reports.Select(r => r.Test));
        Assert.Equal([testRun, run, run], reports.Select(r => r.RunId));
        Assert.Equal(2, told);
    }

    [Fact]
    public async Task Report_RefusesBlankText_CutsALongOne_AndKeepsTheNewestFifty()
    {
        var (bus, _) = Bus();
        var blank = await Call(bus, "report", new JsonObject { ["text"] = "   " });
        Assert.Equal("report needs a line of text", blank["error"]!["message"]!.GetValue<string>());
        await Call(bus, "report", new JsonObject { ["text"] = new string('x', 2000) });
        Assert.Equal(ScriptStore.ReportLimit, _store.Reports(_script.Id, 1).Single().Text.Length);
        await Call(bus, "report", new JsonObject { ["text"] = "first\nsecond" });
        Assert.Equal("first second", _store.Reports(_script.Id, 1).Single().Text);

        for (var i = 0; i < ScriptStore.ReportsKept + 5; i++) _store.AddReport(_script.Id, 0, $"r{i}", test: false);
        var kept = _store.Reports(_script.Id, 1000);
        Assert.Equal(ScriptStore.ReportsKept, kept.Count);
        Assert.Equal($"r{ScriptStore.ReportsKept + 4}", kept[0].Text);
    }

    [Fact]
    public async Task ACallThatEndsAtOnceIsAnswered_ARefusalIsAnErrorWithItsMessage()
    {
        var (bus, run) = Bus();
        _calls.Answer = (_, args) => Task.FromResult<JsonNode?>(new JsonObject { ["echo"] = args["text"]!.GetValue<string>() });
        var reply = await Call(bus, "tell", new JsonObject { ["member"] = "Dev", ["text"] = "hi" });
        Assert.Equal("hi", reply["result"]!["value"]!["echo"]!.GetValue<string>());
        Assert.Equal((run, "tell"), _calls.Seen.Single());

        _calls.Answer = (_, _) => throw new ScriptRefusal("ops has no agent member named 'Nobody'");
        var refused = await Call(bus, "tell", new JsonObject { ["member"] = "Nobody", ["text"] = "hi" });
        Assert.Equal((-32000, "ops has no agent member named 'Nobody'"), (refused["error"]!["code"]!.GetValue<int>(), refused["error"]!["message"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ACallThatWaitsIsPending_AndPolledUntilItEnds()
    {
        var (bus, _) = Bus();
        var done = new TaskCompletionSource<JsonNode?>();
        _calls.Answer = (_, _) => done.Task;
        var first = (await Call(bus, "tell", new JsonObject { ["member"] = "Dev", ["text"] = "hi", ["wait"] = true }))["result"]!;
        var id = first["pending"]!.GetValue<string>();
        Assert.Null(first["value"]);

        var again = (await Call(bus, "call.poll", new JsonObject { ["id"] = id }))["result"]!;
        Assert.Equal(id, again["pending"]!.GetValue<string>());

        done.SetResult(JsonValue.Create("described"));
        var ended = (await Call(bus, "call.poll", new JsonObject { ["id"] = id }))["result"]!;
        Assert.Equal("described", ended["value"]!.GetValue<string>());
        // Asked about once it ended, the call is forgotten.
        Assert.Contains("no such call", (await Call(bus, "call.poll", new JsonObject { ["id"] = id }))["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task APendingCallThatIsRefusedLater_IsAnErrorAtThePoll()
    {
        var (bus, _) = Bus();
        var done = new TaskCompletionSource<JsonNode?>();
        _calls.Answer = (_, _) => done.Task;
        var id = (await Call(bus, "tell", new JsonObject { ["text"] = "hi" }))["result"]!["pending"]!.GetValue<string>();
        done.SetException(new ScriptRefusal("the deliverable was closed"));
        Assert.Equal("the deliverable was closed", (await Call(bus, "call.poll", new JsonObject { ["id"] = id }))["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnUnknownMethodIsAnErrorReply_AndABodyThatIsNotJsonRpcIs400()
    {
        var (bus, _) = Bus();
        Assert.Equal(-32601, (await Call(bus, "tools/list"))["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32601, (await Call(bus, "team.delete", new JsonObject { ["team"] = "ops" }))["error"]!["code"]!.GetValue<int>());
        Assert.Empty(_calls.Seen);
        Assert.Equal(400, (await bus.HandleAsync(Encoding.UTF8.GetBytes("not json"), Ct)).Status);
        Assert.Equal(400, (await bus.HandleAsync(Encoding.UTF8.GetBytes("[1,2]"), Ct)).Status);
        Assert.Equal(400, (await bus.HandleAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1}"""), Ct)).Status);
    }

    private sealed class FakeCalls : IScriptCalls
    {
        public Func<ScriptRunContext, JsonObject, Task<JsonNode?>> Answer { get; set; } = (_, _) => Task.FromResult<JsonNode?>(null);
        public List<(long Run, string Method)> Seen { get; } = [];
        public bool Knows(string method) => method is "tell" or "integration.call" or "hostTask.run" or "heavyWork.begin" or "heavyWork.end";

        public Task<JsonNode?> CallAsync(ScriptRunContext run, string method, JsonObject args, IScriptWaits waits, CancellationToken ct)
        {
            Seen.Add((run.RunId, method));
            try { return Answer(run, args); }
            catch (Exception e) { return Task.FromException<JsonNode?>(e); }
        }
    }
}

/// <summary>Counts the waits a run's calls mark.</summary>
internal sealed class FakeWaits : IScriptWaits
{
    public int Open, Total;

    public IDisposable Waiting()
    {
        Interlocked.Increment(ref Open);
        Interlocked.Increment(ref Total);
        return new End(this);
    }

    private sealed class End(FakeWaits owner) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) Interlocked.Decrement(ref owner.Open); }
    }
}
