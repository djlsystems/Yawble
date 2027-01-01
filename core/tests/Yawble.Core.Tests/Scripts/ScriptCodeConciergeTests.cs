using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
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
/// The code concierge over IPC: a turn is one run of the picked agent in a copy of the script's working files, with no
/// tools; what it changed is written back through the script's path rules and listed; Undo; who may use it; the agent
/// picked per script; a deleted script's chat. A temporary database, a real bus, a local git and a fake launcher that
/// stands in for the agent by editing the copy: no agent CLI, no sandbox.
/// </summary>
public sealed class ScriptCodeConciergeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Reply =
        "{\"type\":\"assistant\",\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"Working.\"},{\"type\":\"tool_use\",\"name\":\"Edit\",\"input\":{\"file_path\":\"main.js\"}}]}}\n" +
        "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"Skips HEIC files now. Try a Test run, then Save.\"}\n";

    private readonly TempDb _db = new();
    private readonly AppEvents _events = new();
    private readonly RunRegistry _registry = new();
    private readonly List<LaunchRequest> _launched = [];
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptFolders _folders = null!;
    private ScriptRunner _runner = null!;
    private ScriptsRpc _rpc = null!;
    private long _team;
    /// <summary>What a script run is launched through here: it runs nothing and records the request (no Node.js, no sandbox).</summary>
    private readonly ScriptChatRig.FakeLauncher _scriptRuns = new();

    /// <summary>What the agent does in its copy (the run's working directory) before it prints its reply.</summary>
    private Func<string, Task> _agent = _ => Task.CompletedTask;
    private LaunchOutcome _outcome = new("r-code", RunEnd.Completed, null, null, []);
    private string _default = "claude";

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _team = await _bus.CreateTeamAsync("Photos", ct: Ct);
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        _folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = new ScriptRunner(_store, _folders, _scriptRuns, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _rpc = new ScriptsRpc(_bus, _store, _folders, _runner, _events, (_, _) => true)
        {
            Code = new ScriptCodeConcierge(_store, new ScriptCodeStore(_db.ConnectionString), _folders, Launch, _registry, _events,
                member => Path.Combine(_db.Dir, "teams", ConciergeService.Team, "members", member), _ => Task.FromResult(_default), () => "# The scripts skill\nimport { log } from 'yawble';")
                { Runner = _runner, TestRunWait = TimeSpan.FromSeconds(30) },
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<LaunchOutcome> Launch(LaunchRequest request, CancellationToken ct)
    {
        lock (_launched) _launched.Add(request);
        var process = new FakeProcess(RunKind.Headless);
        var output = new RunOutputBuffer();
        var live = new LiveRun("r-code", null, request.Team, request.Member, RunKind.Headless, process,
            new RunSupervisor(process, 60, 0, new RunActivity(TimeProvider.System), output), output);
        _registry.Add(live);
        try
        {
            await _agent(CopyOf(request.Member));
            output.Write(Encoding.UTF8.GetBytes(Reply));
        }
        finally { _registry.Remove(live); }
        return _outcome;
    }

    private string CopyOf(string member) => Path.Combine(_db.Dir, "teams", ConciergeService.Team, "members", member, "repo");

    private async Task<JsonNode> Call(string method, JsonObject? p = null) => (await _rpc.DispatchAsync(method, p, Ct))!;

    private async Task<long> NewScript(string name = "Photo sorter") =>
        (await Call("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = name, ["description"] = "Sorts new photos." }))["id"]!.GetValue<long>();

    private async Task<string> ReadFile(long id, string path) => (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = path }))["text"]!.GetValue<string>();

    private async Task<string[]> Files(long id) =>
        [.. (await Call("scripts.get", new JsonObject { ["id"] = id }))["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>())];

    /// <summary>Sends a message and waits for the turn to end; returns the chat.</summary>
    private async Task<JsonNode> Turn(long id, string text, string? cli = null)
    {
        var p = new JsonObject { ["id"] = id, ["text"] = text };
        if (cli is not null) p["cli"] = cli;
        var before = (await Chat(id))["messages"]!.AsArray().Count;
        await Call("scripts.codeSend", p);
        return await Ended(id, before + 2);
    }

    /// <summary>
    /// The Concierge's script_write works on the same working files: while a turn of the code concierge runs on a script
    /// it is refused with the reason and changes nothing; on another script, and once the turn ended, it writes.
    /// </summary>
    [Fact]
    public async Task WhileATurnRuns_TheConciergesScriptWrite_IsRefusedForThatScript_AndWritesAgainOnceItEnded()
    {
        var id = await NewScript();
        var other = await NewScript("Mail filer");
        _bus.ScriptServices = new ScriptServices(_store, _folders, _runner, (_, _) => true) { CodeConciergeWorking = _rpc.Code!.IsWorking };
        var tools = new ScriptChatTools(_bus, (method, p, ct) => _rpc.DispatchAsync(method, p, ct));
        JsonObject Write(string script, string text) => new()
        {
            ["team"] = "Photos", ["script"] = script, ["files"] = new JsonObject { ["notes.md"] = text },
        };
        var main = await ReadFile(id, "main.js");
        var working = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent = async copy =>
        {
            File.WriteAllText(Path.Combine(copy, "main.js"), "// from the turn\n");
            working.SetResult();
            await release.Task;
        };

        await Call("scripts.codeSend", new JsonObject { ["id"] = id, ["text"] = "rewrite it" });
        await working.Task.WaitAsync(Ct);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => tools.CallAsync(ScriptChatTools.ScriptWrite, Write("Photo sorter", "mine\n"), Ct));
        Assert.StartsWith("refused: the code concierge is working on Photo sorter", refused.Message);
        Assert.Contains("Wait for the turn to end, or ask the person to stop it", refused.Message);
        Assert.EndsWith("Nothing was changed.", refused.Message);
        // A delete is a change too.
        var delete = new JsonObject { ["team"] = "Photos", ["script"] = "Photo sorter", ["delete"] = new JsonArray("main.js") };
        await Assert.ThrowsAsync<ArgumentException>(() => tools.CallAsync(ScriptChatTools.ScriptWrite, delete, Ct));
        Assert.DoesNotContain("notes.md", await Files(id));
        Assert.Equal(main, await ReadFile(id, "main.js"));
        // Reading it, and writing another script's files, go on.
        Assert.Contains("main.js", await tools.CallAsync(ScriptChatTools.ScriptGet, new JsonObject { ["team"] = "Photos", ["script"] = "Photo sorter" }, Ct));
        Assert.StartsWith("ok: wrote notes.md", await tools.CallAsync(ScriptChatTools.ScriptWrite, Write("Mail filer", "theirs\n"), Ct));
        Assert.Equal("theirs\n", await ReadFile(other, "notes.md"));

        release.SetResult();
        await Ended(id, 2);
        Assert.Equal("// from the turn\n", await ReadFile(id, "main.js"));
        Assert.StartsWith("ok: wrote notes.md", await tools.CallAsync(ScriptChatTools.ScriptWrite, Write("Photo sorter", "mine\n"), Ct));
        Assert.Equal("mine\n", await ReadFile(id, "notes.md"));
    }

    private Task<JsonNode> Chat(long id) => Call("scripts.codeChat", new JsonObject { ["id"] = id });

    private async Task<JsonNode> Ended(long id, int messages)
    {
        JsonNode chat = null!;
        await Wait.UntilAsync(async () =>
        {
            chat = await Chat(id);
            return chat["turn"] is null && chat["messages"]!.AsArray().Count >= messages;
        }, "the turn over and its account kept");
        return chat;
    }

    private static string[] Paths(JsonNode? list) => [.. list!.AsArray().Select(x => x!.GetValue<string>())];

    [Fact]
    public async Task ATurn_RunsThePickedAgentInACopyWithOneTool_AndWritesBackWhatItChanged()
    {
        var id = await NewScript();
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "notes.md", ["text"] = "old notes\n" });
        using (var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString))
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO apis (name, base_url, enabled_all, created_at, updated_at) VALUES ('Support Inbox', 'https://inbox.example.test', 1, '', '');";
            cmd.ExecuteNonQuery();
        }
        var pushed = new List<JsonNode>();
        using var subscription = _events.Subscribe(e =>
        {
            if (e["event"]!.GetValue<string>() == ScriptCodeConcierge.TurnEvent) lock (pushed) pushed.Add(e["data"]!.DeepClone());
            return Task.CompletedTask;
        });
        string[] seen = [];
        var script = Path.Combine(_db.Dir, "scripts", "photo-sorter");
        _agent = copy =>
        {
            seen = [.. Directory.EnumerateFileSystemEntries(copy).Select(p => Path.GetFileName(p)!).Order()];
            File.WriteAllText(Path.Combine(copy, "main.js"), "// skips HEIC\n");
            Directory.CreateDirectory(Path.Combine(copy, "lib"));
            File.WriteAllText(Path.Combine(copy, "lib", "heic.js"), "export const isHeic = (f) => /\\.heic$/i.test(f);\n");
            File.Delete(Path.Combine(copy, "notes.md"));
            // What the script's rules refuse: a .git folder, and a file over the size limit.
            Directory.CreateDirectory(Path.Combine(copy, ".git", "hooks"));
            File.WriteAllText(Path.Combine(copy, ".git", "hooks", "pre-commit"), "#!/bin/sh\n");
            File.WriteAllBytes(Path.Combine(copy, "big.bin"), new byte[ScriptFolders.MaxFileBytes + 1]);
            // The script itself is untouched while the agent works.
            Assert.Contains("from 'yawble'", File.ReadAllText(Path.Combine(script, "main.js")));
            return Task.CompletedTask;
        };

        var chat = await Turn(id, "skip HEIC files");

        // One run, of the default agent, as the script's member of the Concierge's pseudo-team, with no bus run and one tool.
        var request = Assert.Single(_launched);
        Assert.Equal((ConciergeService.Team, "s-" + id, RunKind.Headless), (request.Team, request.Member, request.Kind));
        Assert.Equal((AgentCli.Claude, ConciergeService.Team, 0L), (request.Subject!.Cli, request.Subject.Team, request.Subject.Id));
        Assert.Null(request.Bus);
        Assert.Null(request.Probe);
        var listed = await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}"""), Ct);
        Assert.Equal(["script_test_run"], JsonNode.Parse(listed.Json!)!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));
        Assert.Equal(0, _scriptRuns.Count); // this turn did not call it: nothing ran
        // Its copy held the working files and nothing of git.
        Assert.Equal(["main.js", "notes.md", "script.json"], seen);

        // The prompt names the script, its team's real things, the skill's file, and the person's message.
        var prompt = request.Prompt!.ReplaceLineEndings("\n");
        Assert.Contains("code concierge of ONE script", prompt);
        Assert.Contains("Name: Photo sorter\nUsed by: Photos", prompt);
        Assert.Contains("Integrations: Support Inbox\nAgent members: Manager (the Manager)\nHost tasks: none", prompt);
        Assert.Contains("## The last run from the designer\nNone yet.", prompt);
        Assert.EndsWith("## The person now says\nskip HEIC files\n", prompt);
        var skill = Path.Combine(_db.Dir, "teams", ConciergeService.Team, "members", "s-" + id, "home", ScriptCodeConcierge.ContextFolder, "scripts-skill.md");
        Assert.Contains(skill, prompt);
        Assert.StartsWith("# The scripts skill", File.ReadAllText(skill));

        // What it changed is in the script's working files; what the rules refuse is not, and is named.
        Assert.Equal("// skips HEIC\n", await ReadFile(id, "main.js"));
        Assert.Contains("isHeic", await ReadFile(id, "lib/heic.js"));
        Assert.Equal(["lib", "lib/heic.js", "main.js", "script.json"], await Files(id));
        Assert.False(File.Exists(Path.Combine(script, ".git", "hooks", "pre-commit")));
        Assert.False(File.Exists(Path.Combine(script, "big.bin")));

        var messages = chat["messages"]!.AsArray();
        Assert.Equal(("user", "skip HEIC files"), (messages[0]!["role"]!.GetValue<string>(), messages[0]!["text"]!.GetValue<string>()));
        var account = messages[1]!;
        Assert.Equal(("assistant", "done", "claude", "ready"), (account["role"]!.GetValue<string>(), account["state"]!.GetValue<string>(),
            account["cli"]!.GetValue<string>(), account["undo"]!.GetValue<string>()));
        Assert.Equal("Skips HEIC files now. Try a Test run, then Save.", account["text"]!.GetValue<string>());
        Assert.Equal("Edit", account["tools"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(["lib/heic.js"], Paths(account["changes"]!["added"]));
        Assert.Equal(["main.js"], Paths(account["changes"]!["changed"]));
        Assert.Equal(["notes.md"], Paths(account["changes"]!["deleted"]));
        var leftOut = account["changes"]!["leftOut"]!.AsArray().ToDictionary(x => x!["path"]!.GetValue<string>(), x => x!["why"]!.GetValue<string>());
        Assert.Equal(["no .git folder", "larger than 1 MB"], [leftOut[".git"][^14..], leftOut["big.bin"][^16..]]);

        // The turn streamed, and its end carries the account; nothing of it is a version, and nothing was saved.
        await Wait.UntilAsync(() => { lock (pushed) return pushed.Any(e => e["state"]!.GetValue<string>() == "done"); }, "the turn's last push");
        lock (pushed)
        {
            Assert.Equal("running", pushed[0]["state"]!.GetValue<string>());
            Assert.All(pushed, e => Assert.Equal(id, e["scriptId"]!.GetValue<long>()));
            Assert.Equal(account["id"]!.GetValue<long>(), pushed[^1]["message"]!["id"]!.GetValue<long>());
        }
        Assert.Empty((await Call("scripts.history", new JsonObject { ["id"] = id })).AsArray());
        Assert.False((await Call("scripts.get", new JsonObject { ["id"] = id }))["saved"]!.GetValue<bool>());
        // The agent's copy is gone once the turn is over.
        Assert.False(Directory.Exists(CopyOf("s-" + id)));
    }

    /// <summary>Calls a tool of the turn that runs now, as its CLI would over the run's own bus endpoint.</summary>
    private async Task<(string Text, bool IsError)> Tool(string name, JsonObject? args = null)
    {
        LaunchRequest request;
        lock (_launched) request = _launched[^1];
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = args ?? [] } };
        var reply = JsonNode.Parse((await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct)).Json!)!["result"]!;
        return (reply["content"]![0]!["text"]!.GetValue<string>(), reply["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ATurn_TestRunsTheCopyItIsEditing_AsTheRunAsTeam_AndGetsTheOutcomeAndLastOutput()
    {
        var id = await NewScript();
        var use = _store.UsesOf(id).Single();
        var script = Path.Combine(_db.Dir, "scripts", "photo-sorter");
        string? ranMain = null;
        JsonNode? start = null;
        _scriptRuns.Run = async (request, _) =>
        {
            // What the run was given: the turn's copy as it was at the call, and a Test run's start.
            ranMain = File.ReadAllText(Path.Combine(_db.Dir, "exports", _store.RunningRuns().Single().Id.ToString(), "main.js"));
            var ask = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"run.start","params":{}}""");
            start = JsonNode.Parse((await request.Tools!.HandleAsync(ask, Ct)).Json!)!["result"]!.DeepClone();
            request.Probe!.Output!(Encoding.UTF8.GetBytes("sorting 3 photos\nskipped 1 HEIC\n"));
            return ScriptChatRig.FakeLauncher.Completed;
        };
        (string Text, bool IsError) ran = default, unknown = default;
        _agent = async copy =>
        {
            File.WriteAllText(Path.Combine(copy, "main.js"), "// skips HEIC, not written back yet\n");
            Directory.CreateDirectory(Path.Combine(copy, ".git"));
            File.WriteAllText(Path.Combine(copy, ".git", "config"), "x");
            ran = await Tool("script_test_run", new JsonObject
            {
                ["input"] = new JsonObject { ["kind"] = "folder", ["added"] = new JsonArray("a.heic") },
                ["settings"] = new JsonObject { ["threshold"] = 0.9 },
                ["tell_replies"] = new JsonObject { ["Dev"] = "fine" },
            });
            unknown = await Tool("script_save");
            // The script itself is untouched while the turn works: its changes land when the turn ends.
            Assert.Contains("from 'yawble'", File.ReadAllText(Path.Combine(script, "main.js")));
        };

        await Turn(id, "skip HEIC files, and check it");

        Assert.False(ran.IsError, ran.Text);
        Assert.Matches(@"^Photo sorter: Test run \d+ as Photos succeeded\. It ran the files in your working directory as they were when it started\. Tells, host tasks and changing integration calls were simulated\.", ran.Text);
        Assert.EndsWith("Last lines of its output:\nsorting 3 photos\nskipped 1 HEIC", ran.Text);
        Assert.Equal("// skips HEIC, not written back yet\n", ranMain); // the copy, not the script's working file
        Assert.Equal((true, "folder", "a.heic"), (start!["test"]!.GetValue<bool>(), start["trigger"]!["kind"]!.GetValue<string>(), start["trigger"]!["added"]![0]!.GetValue<string>()));
        // It ran as the team's member for the script, in that team's sandbox, once; nothing of git went with it.
        var launched = Assert.Single(_scriptRuns.Requests);
        Assert.Equal(("Photos", use.Member, RunKind.Headless), (launched.Team, launched.Member, launched.Kind));
        // It is that team's run, a Test run of working files, and says who started it.
        var run = Assert.Single(_store.Runs(use.Id, 10));
        Assert.Equal((true, true, null, ScriptCodeTools.StartedBy, ScriptRunStatus.Succeeded, "Photos"), (run.Test, run.Working, run.Commit, run.StartedBy, run.Status, run.Team));
        Assert.Equal("test:script-concierge", (await Call("scripts.runs", new JsonObject { ["id"] = id, ["teamId"] = _team })).AsArray().Single()!["startedBy"]!.GetValue<string>());
        Assert.False(_store.HasLiveRun(use.Id)); // a Test run is not the script's first real run
        // The turn has that one tool and no other.
        Assert.True(unknown.IsError);
        Assert.Equal("unknown tool: script_save. This turn has one tool, script_test_run.", unknown.Text);
        Assert.Null(_store.Get(id)!.SavedCommit);
        // When the turn ended its change landed, as before.
        Assert.Equal("// skips HEIC, not written back yet\n", await ReadFile(id, "main.js"));

        // The prompt tells it to check its changes that way.
        var prompt = _launched[0].Prompt!;
        Assert.Contains("You have one Yawble tool, script_test_run.", prompt);
        Assert.Contains("Check your changes that way before you end", prompt);
        Assert.DoesNotContain("You have no Yawble tools", prompt);
    }

    [Fact]
    public async Task ATurnOfAScriptNoTeamUses_IsRefusedTheTestRun_WithWhatThePersonHasToDo()
    {
        var id = (await Call("scripts.create", new JsonObject { ["name"] = "Draft" }))["id"]!.GetValue<long>();
        (string Text, bool IsError) ran = default;
        _agent = async _ => ran = await Tool("script_test_run");

        await Turn(id, "write it and check it");

        Assert.True(ran.IsError);
        Assert.Equal(ScriptCodeTools.NotEnabled("Draft"), ran.Text);
        Assert.StartsWith("refused: Draft is not enabled on any team, so it cannot be test-run: a run is always one team's", ran.Text);
        Assert.Contains("once the person enables it on a team", ran.Text);
        Assert.Equal(0, _scriptRuns.Count);
        Assert.Empty(_store.RunsOfScript(id, 10));
        var prompt = _launched[0].Prompt!.ReplaceLineEndings("\n");
        Assert.Contains("Used by: no team yet", prompt);
        Assert.Contains("When no\n  team uses the script the tool is refused", prompt.Replace("        ", "  ").Replace("\n          ", "\n  "));
    }

    [Fact]
    public async Task ATurnsTestRun_RunsAsTheTeamTheDesignerRunsTheScriptAs_AndWaitsOnItsOwnRunInsteadOfStartingASecond()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript();
        await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        var opsUse = _store.UseOf(id, ops)!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scriptRuns.Run = async (_, _) =>
        {
            await release.Task;
            return ScriptChatRig.FakeLauncher.Completed;
        };
        // The wait is short here: the first call answers while the run still goes.
        _rpc.Code = new ScriptCodeConcierge(_store, new ScriptCodeStore(_db.ConnectionString), _folders, Launch, _registry, _events,
            member => Path.Combine(_db.Dir, "teams", ConciergeService.Team, "members", member), _ => Task.FromResult(_default), () => "skill")
            { Runner = _runner, TestRunWait = TimeSpan.FromMilliseconds(300) };
        (string Text, bool IsError) first = default, second = default;
        _agent = async _ =>
        {
            first = await Tool("script_test_run");
            release.SetResult();
            await _runner.WhenIdleAsync();
            second = await Tool("script_test_run"); // its run ended meanwhile: this one starts a new run
        };
        var before = (await Chat(id))["messages"]!.AsArray().Count;
        await Call("scripts.codeSend", new JsonObject { ["id"] = id, ["text"] = "check it on Ops", ["teamId"] = ops });
        await Ended(id, before + 2);

        Assert.Matches(@"^Photo sorter: Test run \d+ as Ops is still going after the wait\. Call script_test_run again to wait on it; it starts no second run\.", first.Text);
        Assert.Matches(@"^Photo sorter: Test run \d+ as Ops succeeded\.", second.Text);
        Assert.All(_scriptRuns.Requests, r => Assert.Equal("Ops", r.Team));
        Assert.Equal(2, _store.Runs(opsUse.Id, 10).Count);
        Assert.Empty(_store.Runs(_store.UseOf(id, _team)!.Id, 10)); // Photos has no run of it
        Assert.Contains("The person runs it as: Ops", _launched[^1].Prompt);

        // While its own run goes, a second call waits on that run and starts none.
        var tools = new ScriptCodeTools(_store, _runner, _store.Get(id)!, opsUse, CopyOf("s-" + id), TimeSpan.FromMilliseconds(200));
        Directory.CreateDirectory(CopyOf("s-" + id));
        File.WriteAllText(Path.Combine(CopyOf("s-" + id), "script.json"), ScriptManifest.New("Photo sorter", "").ToJson());
        File.WriteAllText(Path.Combine(CopyOf("s-" + id), "main.js"), "// x\n");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scriptRuns.Run = async (_, _) => { await hold.Task; return ScriptChatRig.FakeLauncher.Completed; };
        var launchedBefore = _scriptRuns.Count;
        var going = await tools.CallAsync("script_test_run", [], Ct);
        var again = await tools.CallAsync("script_test_run", [], Ct);
        Assert.Contains("is still going after the wait", going.Text);
        Assert.Contains("is still going after the wait", again.Text);
        Assert.Equal(launchedBefore + 1, _scriptRuns.Count);
        // A run someone else started on that team refuses a new Test run with the reason.
        var other = new ScriptCodeTools(_store, _runner, _store.Get(id)!, opsUse, CopyOf("s-" + id), TimeSpan.FromMilliseconds(200));
        var busy = await other.CallAsync("script_test_run", [], Ct);
        Assert.True(busy.IsError);
        Assert.StartsWith("refused: Photo sorter is running on Ops now (a run someone else started)", busy.Text);
        hold.SetResult();
        await _runner.WhenIdleAsync();
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_ATurnWaitsForItsTestRunAsLongAsTheWaitIs(int hours)
    {
        var id = await NewScript();
        var clock = new SteppedTimeProvider();
        var tools = new ScriptCodeTools(_store, _runner, _store.Get(id)!, _store.UseOf(id, _team)!, CopyOf("s-" + id), TimeSpan.FromMinutes(3), clock);
        Directory.CreateDirectory(CopyOf("s-" + id));
        File.WriteAllText(Path.Combine(CopyOf("s-" + id), "script.json"), ScriptManifest.New("Photo sorter", "").ToJson());
        File.WriteAllText(Path.Combine(CopyOf("s-" + id), "main.js"), "// x\n");
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _scriptRuns.Run = async (_, _) => { await hold.Task; return ScriptChatRig.FakeLauncher.Completed; };
        try
        {
            var call = tools.CallAsync("script_test_run", [], Ct);
            await clock.PolledAfterAsync(2);
            clock.Advance(TimeSpan.FromMinutes(2));
            clock.JumpWall(TimeSpan.FromHours(hours));
            await Task.WhenAny(call, clock.PolledAfterAsync(2));
            Assert.False(call.IsCompleted);
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Contains("is still going after the wait", (await call.WaitAsync(TimeSpan.FromSeconds(8), Ct)).Text);
        }
        finally { hold.TrySetResult(); }
        await _runner.WhenIdleAsync();
    }

    [Fact]
    public async Task TheNextTurn_IsGivenTheChatSoFar_AndTheLastRunFromTheDesigner()
    {
        var id = await NewScript();
        await Turn(id, "make it log each file");
        var run = _store.StartRun(_store.UsesOf(id).Single().Id, "person", null, null, test: false, working: true);
        _store.AppendLog(run, "main.js:3 TypeError: files is not iterable\n");
        _store.EndRun(run, ScriptRunStatus.Failed, 1, "the script ended with exit code 1");
        string? lastRunFile = null;
        _agent = copy =>
        {
            lastRunFile = File.ReadAllText(Path.Combine(copy, "..", "home", ScriptCodeConcierge.ContextFolder, "last-run.txt"));
            return Task.CompletedTask;
        };

        await Turn(id, "fix that error");

        var prompt = _launched[^1].Prompt!.ReplaceLineEndings("\n");
        Assert.Contains("## The chat so far\n**Person:** make it log each file\n\n**You:** Skips HEIC files now. Try a Test run, then Save.", prompt);
        Assert.Contains($"Run {run} (a run of the working files, as team Photos): failed, exit code 1. the script ended with exit code 1", prompt);
        Assert.EndsWith("## The person now says\nfix that error\n", prompt);
        Assert.Contains("main.js:3 TypeError: files is not iterable", lastRunFile);
    }

    [Fact]
    public async Task Undo_PutsTheFilesBackAsTheyWereBeforeTheLatestTurn_OnlyOnce_AndNotAfterASave()
    {
        var id = await NewScript();
        var main = await ReadFile(id, "main.js");
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "notes.md", ["text"] = "keep me\n" });
        await Call("scripts.newFolder", new JsonObject { ["id"] = id, ["path"] = "data" });
        _agent = copy =>
        {
            File.WriteAllText(Path.Combine(copy, "main.js"), "// rewritten\n");
            File.WriteAllText(Path.Combine(copy, "extra.js"), "export {};\n");
            File.Delete(Path.Combine(copy, "notes.md"));
            Directory.Delete(Path.Combine(copy, "data"));
            return Task.CompletedTask;
        };
        await Turn(id, "rewrite it");
        Assert.Equal(["extra.js", "main.js", "script.json"], await Files(id));
        // What the person typed after the turn goes too: Undo puts the folder back whole.
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "later.md", ["text"] = "typed after the turn\n" });

        var undone = await Call("scripts.codeUndo", new JsonObject { ["id"] = id });
        Assert.Equal("undone", undone["message"]!["undo"]!.GetValue<string>());
        Assert.Equal(["data", "main.js", "notes.md", "script.json"], await Files(id));
        Assert.Equal((main, "keep me\n"), (await ReadFile(id, "main.js"), await ReadFile(id, "notes.md")));
        Assert.Equal("undone", (await Chat(id))["messages"]![1]!["undo"]!.GetValue<string>());
        Assert.Contains("latest turn only", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeUndo", new JsonObject { ["id"] = id }))).Message);

        // A turn that changes nothing offers no Undo, and takes the earlier turn's away.
        _agent = copy => { File.WriteAllText(Path.Combine(copy, "main.js"), "import { log } from 'yawble';\nlog('two');\n"); return Task.CompletedTask; };
        await Turn(id, "again");
        _agent = _ => Task.CompletedTask;
        var chat = await Turn(id, "what does it do?");
        Assert.Equal([null, "undone", null, null, null, null], chat["messages"]!.AsArray().Select(m => m!["undo"]?.GetValue<string>()));
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeUndo", new JsonObject { ["id"] = id }));

        // Once the person saved, the turn before it is not undone here.
        _agent = copy => { File.WriteAllText(Path.Combine(copy, "main.js"), "import { log } from 'yawble';\nlog('three');\n"); return Task.CompletedTask; };
        await Turn(id, "say three");
        Assert.True((await Call("scripts.save", new JsonObject { ["id"] = id }))["saved"]!.GetValue<bool>());
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeUndo", new JsonObject { ["id"] = id }));
        Assert.Contains("you saved the script since that turn", refused.Message);
        Assert.Contains("log('three')", await ReadFile(id, "main.js"));
    }

    [Fact]
    public async Task WhileATurnRuns_TheFilesAreItsAlone_AndItCanBeStopped()
    {
        var id = await NewScript();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent = async copy =>
        {
            File.WriteAllText(Path.Combine(copy, "main.js"), "// half done\n");
            started.SetResult();
            await release.Task;
        };
        _outcome = new LaunchOutcome("r-code", RunEnd.Failed, "the run was ended", null, []);
        await Call("scripts.codeSend", new JsonObject { ["id"] = id, ["text"] = "a long job" });
        await started.Task.WaitAsync(Wait.DefaultTimeout, Ct);

        Assert.Equal("running", (await Chat(id))["turn"]!["state"]!.GetValue<string>());
        foreach (var (method, p) in new (string, JsonObject)[]
                 {
                     ("scripts.write", new JsonObject { ["path"] = "main.js", ["text"] = "x" }), ("scripts.deleteFile", new JsonObject { ["path"] = "main.js" }),
                     ("scripts.renameFile", new JsonObject { ["path"] = "main.js", ["to"] = "b.js" }), ("scripts.newFolder", new JsonObject { ["path"] = "lib" }),
                     ("scripts.restore", new JsonObject { ["commit"] = "abcdef0" }), ("scripts.delete", new JsonObject()),
                 })
        {
            p["id"] = id;
            Assert.Contains("the script's own Concierge is working on", (await Assert.ThrowsAsync<RpcException>(() => Call(method, p))).Message);
        }
        Assert.Equal("busy", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeSend", new JsonObject { ["id"] = id, ["text"] = "and this" }))).Code);
        Assert.Equal("busy", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeUndo", new JsonObject { ["id"] = id }))).Code);
        Assert.Contains("from 'yawble'", await ReadFile(id, "main.js"));

        Assert.True((await Call("scripts.codeStop", new JsonObject { ["id"] = id }))["stopped"]!.GetValue<bool>());
        release.SetResult();
        var chat = await Ended(id, 2);
        var account = chat["messages"]![1]!;
        // A stopped turn's files still land, with their Undo.
        Assert.Equal(("stopped", "ready"), (account["state"]!.GetValue<string>(), account["undo"]!.GetValue<string>()));
        Assert.Null(account["error"]);
        Assert.Equal("// half done\n", await ReadFile(id, "main.js"));
        Assert.False((await Call("scripts.codeStop", new JsonObject { ["id"] = id }))["stopped"]!.GetValue<bool>());
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "// the person again\n" });
    }

    [Fact]
    public async Task ARunThatDoesNotStart_IsAFailedTurnWithItsReason_AndChangesNothing()
    {
        var id = await NewScript();
        _outcome = new LaunchOutcome("", RunEnd.StartFailed, "claude is not signed in on this computer.", null, []);
        var chat = await Turn(id, "build it");
        var account = chat["messages"]![1]!;
        Assert.Equal(("failed", "claude is not signed in on this computer."), (account["state"]!.GetValue<string>(), account["error"]!.GetValue<string>()));
        Assert.Null(account["undo"]);
        Assert.Empty(Paths(account["changes"]!["changed"]));
        Assert.False(Directory.Exists(Path.Combine(_folders.CodeFolderOf("photo-sorter"), "undo")));
    }

    [Fact]
    public async Task OnlyThePerson_TalksToTheCodeConcierge_AVisitorReadsTheChat()
    {
        var id = await NewScript();
        await Turn(id, "hello");
        foreach (var actor in new[] { new Actor(Actor.Agent, "Photos/Dev"), new Actor(Actor.Concierge, null), new Actor(Actor.Trigger, null), Actor.ExternalClient("a paired program"),
                     Actor.CloudViewer("visitor@example.test", "read"), new Actor(Actor.Concierge, null) { ApprovedBy = "dana" } })
        {
            using var _ = Actor.Use(actor);
            foreach (var method in new[] { "scripts.codeSend", "scripts.codeStop", "scripts.codeUndo", "scripts.codeAgent" })
            {
                var refused = await Assert.ThrowsAsync<RpcException>(() => Call(method, new JsonObject { ["id"] = id, ["text"] = "x", ["cli"] = "codex" }));
                Assert.Equal("a script is changed, saved, enabled on a team and run by the person, on the Scripts page", refused.Message);
            }
            Assert.Equal(2, (await Chat(id))["messages"]!.AsArray().Count);
        }
        Assert.Single(_launched);
        using (Actor.Use(Actor.CloudViewer("owner@example.test")))
            Assert.Equal(4, (await Turn(id, "from the cloud view"))["messages"]!.AsArray().Count);
    }

    [Fact]
    public async Task TheAgent_IsTheDefaultUntilOneIsPicked_AndIsKeptPerScript()
    {
        var one = await NewScript("One");
        var two = await NewScript("Two");
        Assert.Equal("claude", (await Chat(one))["agent"]!.GetValue<string>());
        Assert.Equal("codex", (await Call("scripts.codeAgent", new JsonObject { ["id"] = one, ["cli"] = "Codex" }))["agent"]!.GetValue<string>());
        _default = "grok";
        Assert.Equal(("codex", "grok"), ((await Chat(one))["agent"]!.GetValue<string>(), (await Chat(two))["agent"]!.GetValue<string>()));

        await Turn(one, "hello");
        Assert.Equal(AgentCli.Codex, _launched[^1].Subject!.Cli);
        // A message may carry the agent: it is picked from then on.
        var chat = await Turn(two, "hello", "copilot");
        Assert.Equal((AgentCli.Copilot, "copilot"), (_launched[^1].Subject!.Cli, chat["agent"]!.GetValue<string>()));
        Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeAgent", new JsonObject { ["id"] = one, ["cli"] = "nobody" }))).Code);
        Assert.Equal("empty", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeSend", new JsonObject { ["id"] = one, ["text"] = "  " }))).Code);
    }

    [Fact]
    public async Task TheModel_IsTheAgentsDefaultUntilOneIsPicked_IsKeptPerScriptWithItsAgent_AndGoesToTheNextTurn()
    {
        var one = await NewScript("One");
        var two = await NewScript("Two");
        async Task<(string Agent, string Model)> Picked(long id)
        {
            var chat = await Chat(id);
            return (chat["agent"]!.GetValue<string>(), chat["model"]!.GetValue<string>());
        }
        Task<JsonNode> Pick(long id, string cli, string? model = null)
        {
            var p = new JsonObject { ["id"] = id, ["cli"] = cli };
            if (model is not null) p["model"] = model;
            return Call("scripts.codeAgent", p);
        }

        // No model picked: the agent's default, and the run is given none.
        Assert.Equal(("claude", ""), await Picked(one));
        await Turn(one, "hello");
        Assert.Null(_launched[^1].Subject!.Model);

        // A model picked for the agent shown (the default agent, which is then the script's own) is kept for that script only.
        var set = await Pick(one, "claude", " opus ");
        Assert.Equal(("claude", "opus"), (set["agent"]!.GetValue<string>(), set["model"]!.GetValue<string>()));
        Assert.Equal(("claude", "opus"), await Picked(one));
        Assert.Equal(("claude", ""), await Picked(two));
        _default = "grok";
        Assert.Equal(("claude", "opus"), await Picked(one));

        // The next turn runs with it, as a member's own model; a message that carries the same agent keeps it.
        await Turn(one, "again");
        Assert.Equal((AgentCli.Claude, "opus"), (_launched[^1].Subject!.Cli, _launched[^1].Subject!.Model));
        await Turn(one, "and again", "claude");
        Assert.Equal("opus", _launched[^1].Subject!.Model);
        await Pick(one, "claude");
        Assert.Equal(("claude", "opus"), await Picked(one));

        // Another agent starts on its own default, by the picker or by a message that carries it.
        Assert.Equal("", (await Pick(one, "codex"))["model"]!.GetValue<string>());
        Assert.Equal(("codex", ""), await Picked(one));
        await Turn(one, "with codex");
        Assert.Equal((AgentCli.Codex, (string?)null), (_launched[^1].Subject!.Cli, _launched[^1].Subject!.Model));
        await Pick(one, "codex", "gpt-5.1-codex");
        await Turn(one, "back to claude", "claude");
        Assert.Equal((AgentCli.Claude, (string?)null), (_launched[^1].Subject!.Cli, _launched[^1].Subject!.Model));
        Assert.Equal(("claude", ""), await Picked(one));

        // The agent and its model in one call; "" is the default again.
        await Pick(one, "codex", "gpt-5.1-codex");
        Assert.Equal(("codex", "gpt-5.1-codex"), await Picked(one));
        Assert.Equal("", (await Pick(one, "codex", ""))["model"]!.GetValue<string>());
        Assert.Equal(("codex", ""), await Picked(one));

        // A name that is not a plain model id is refused and nothing is changed.
        await Pick(one, "codex", "gpt-5.1-codex");
        Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Pick(one, "claude", "opus; rm -rf"))).Code);
        Assert.Equal(("codex", "gpt-5.1-codex"), await Picked(one));
    }

    [Fact]
    public async Task TheStore_KeepsAScriptsModelWithItsAgent()
    {
        var id = await NewScript();
        var store = new ScriptCodeStore(_db.ConnectionString);
        Assert.Equal(((string?)null, (string?)null), (store.Agent(id), store.Model(id)));

        store.SetAgent(id, "claude");
        store.SetModel(id, "opus");
        Assert.Equal(("claude", "opus"), (store.Agent(id), store.Model(id)));
        store.SetAgent(id, "claude", keepModel: true);
        Assert.Equal("opus", store.Model(id));

        // Another agent: the model was the first one's, so it goes.
        store.SetAgent(id, "codex");
        Assert.Equal(("codex", (string?)null), (store.Agent(id), store.Model(id)));
        store.SetModel(id, "gpt-5.1-codex");
        store.SetModel(id, "");
        Assert.Null(store.Model(id));

        // One script's model is its own.
        var other = await NewScript("Other");
        store.SetModel(id, "opus");
        Assert.Null(store.Model(other));
    }

    [Fact]
    public async Task ATurnWhileTheScriptsDebugRunIsPaused_IsToldWhere_AndReadsItsStackAndValuesFromAFile()
    {
        var id = await NewScript();
        using var session = new ScriptDebugSession(44, id, [], new FakeWaits(), TimeProvider.System, () => { });
        session.OnPaused(new JsonObject
        {
            ["reason"] = "breakpoint",
            ["frames"] = new JsonArray(new JsonObject { ["id"] = "f0", ["function"] = "sort", ["file"] = "main.js", ["line"] = 3, ["column"] = 1,
                ["scopes"] = new JsonArray(new JsonObject { ["type"] = "local", ["name"] = "sort", ["ref"] = "o1" }) }),
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var given = new List<string>();
        var helper = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
                if ((await session.NextAsync(TimeSpan.FromMilliseconds(100), Ct))["command"] is JsonObject c)
                {
                    lock (given) given.Add(c["kind"]!.GetValue<string>());
                    session.OnResult(new JsonObject { ["id"] = c["id"]!.GetValue<string>(), ["value"] = new JsonObject
                        { ["properties"] = new JsonArray(new JsonObject { ["name"] = "count", ["value"] = new JsonObject { ["type"] = "number", ["text"] = "3" } }), ["more"] = 0 } });
                }
        }, Ct);
        _rpc.Code!.DebugOf = script => script == id ? session : null;
        string? pausedFile = null;
        _agent = copy => { pausedFile = File.ReadAllText(Path.Combine(copy, "..", "home", ScriptCodeConcierge.ContextFolder, "paused-run.txt")); return Task.CompletedTask; };

        await Turn(id, "why is count 3 here?");

        var prompt = _launched[^1].Prompt!.ReplaceLineEndings("\n");
        Assert.Contains("## The paused Debug run\nDebug run 44 is paused at main.js:3 on a breakpoint.\nIts call stack and the values of its variables", prompt);
        Assert.Contains("paused-run.txt", prompt);
        Assert.Contains("  0 sort main.js:3", pausedFile);
        Assert.Contains("local (sort) variables:\n  count = 3", pausedFile!.ReplaceLineEndings("\n"));
        // It read; it gave the run no move, and the run is paused where it was.
        lock (given) Assert.All(given, kind => Assert.Equal("properties", kind));
        Assert.Equal(3, session.Paused!.Line);

        // With no run paused, a turn is told of none.
        _rpc.Code.DebugOf = _ => null;
        _agent = _ => Task.CompletedTask;
        await Turn(id, "and now?");
        Assert.DoesNotContain("paused Debug run", _launched[^1].Prompt!);
        stop.Cancel();
        await helper;
    }

    [Fact]
    public async Task AnAgentThatDoesNotRun_IsRefusedBeforeAnythingIsKeptOrCopied_AndTheScriptKeepsIt()
    {
        const string notice = "Yawble does not support Antigravity.";
        var id = await NewScript();
        var script = _store.Get(id)!;
        var code = new ScriptCodeStore(_db.ConnectionString);
        async Task Refused(JsonObject? cli = null)
        {
            var p = new JsonObject { ["id"] = id, ["text"] = "change it" };
            if (cli is not null) p["cli"] = cli["cli"]!.DeepClone();
            var e = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.codeSend", p));
            Assert.Equal(("not_offered", notice), (e.Code, e.Message));
        }

        // Named in the message: the pick is not kept.
        await Refused(new JsonObject { ["cli"] = "antigravity" });
        Assert.Null(code.Agent(id));
        // The Concierge's default, then the script's own saved agent.
        _default = "antigravity";
        await Refused();
        _default = "claude";
        code.SetAgent(id, "antigravity", keepModel: false);
        await Refused();
        var reply = await Assert.ThrowsAsync<RpcException>(() => _rpc.Code!.ReplyAsync(script, "explain it", Ct));
        Assert.Equal(("not_offered", notice), (reply.Code, reply.Message));

        Assert.Empty(_launched);
        Assert.Empty(code.Messages(id));
        Assert.False(Directory.Exists(Path.Combine(_db.Dir, "teams", ConciergeService.Team)));
        Assert.Equal("antigravity", (await Chat(id))["agent"]!.GetValue<string>());
        // Another agent picked: its next turn runs.
        await Turn(id, "change it", "claude");
        Assert.Single(_launched);
    }

    [Fact]
    public async Task DeletingAScript_DeletesItsChat_ItsKeptFiles_AndItsMembersFolder()
    {
        var id = await NewScript();
        _agent = copy => { File.WriteAllText(Path.Combine(copy, "main.js"), "// changed\n"); return Task.CompletedTask; };
        await Turn(id, "change it");
        var kept = _folders.CodeFolderOf("photo-sorter");
        var member = Path.Combine(_db.Dir, "teams", ConciergeService.Team, "members", "s-" + id);
        Assert.True(Directory.Exists(Path.Combine(kept, "undo")));
        Assert.True(Directory.Exists(member));

        await Call("scripts.delete", new JsonObject { ["id"] = id });

        Assert.Empty(new ScriptCodeStore(_db.ConnectionString).Messages(id));
        Assert.False(Directory.Exists(kept));
        Assert.False(Directory.Exists(member));
    }
}
