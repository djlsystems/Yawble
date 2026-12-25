using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script's Explain words over IPC: kept per script for one saved version (its code hash, the same for CRLF and LF),
/// stale after a Save that changed the files, written again by themselves after a Save only when the script had words,
/// one pass per script at a time, the agent's reply checked strictly (a bad one keeps the earlier words and says why),
/// gone with the script, and what the script needs read from its own files. A temporary database, a real bus, a local
/// git and a fake agent that answers with a set reply: no agent CLI, no sandbox.
/// </summary>
public sealed class ScriptExplainTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Main = "import { log, hostTask } from 'yawble';\nconst n = 2;\nlog('hello', n);\nawait hostTask('Backup photos');\n";

    private readonly TempDb _db = new();
    private readonly AppEvents _events = new();
    private readonly List<JsonObject> _pushed = [];
    private IDisposable? _subscription;
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptFolders _folders = null!;
    private ScriptRunner _runner = null!;
    private ScriptsRpc _rpc = null!;
    private ScriptExplain _explain = null!;
    private long _team;
    private readonly ScriptChatRig.FakeLauncher _scriptRuns = new();

    /// <summary>What the fake agent answers, and every prompt it was given.</summary>
    private Func<string, Task<string>> _agent = _ => Task.FromResult(Words());
    private readonly List<string> _prompts = [];

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _team = await _bus.CreateTeamAsync("Photos", ct: Ct);
        _store = new ScriptStore(_db.ConnectionString);
        ScriptTestKit.OffsetUseIds(_db);
        _folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = new ScriptRunner(_store, _folders, _scriptRuns, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _explain = new ScriptExplain(_store, _folders, _db.ConnectionString, Agent, _events)
        {
            HostsOf = names => [.. names.Select(n => n.ToLowerInvariant().Replace(' ', '-') + ".example.test")],
        };
        _rpc = new ScriptsRpc(_bus, _store, _folders, _runner, _events, (_, _) => true) { Explain = _explain };
        _subscription = _events.Subscribe(e =>
        {
            if (e["event"]!.GetValue<string>() == ScriptExplain.WordsEvent) lock (_pushed) _pushed.Add(e);
            return Task.CompletedTask;
        });
    }

    public async ValueTask DisposeAsync()
    {
        _subscription?.Dispose();
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<string> Agent(ScriptRow script, string prompt, CancellationToken ct)
    {
        lock (_prompts) _prompts.Add(prompt);
        return await _agent(prompt);
    }

    private int Passes { get { lock (_prompts) return _prompts.Count; } }

    private async Task<JsonNode> Call(string method, JsonObject? p = null) => (await _rpc.DispatchAsync(method, p, Ct))!;

    private async Task<long> NewScript(string main = Main, string? manifest = null)
    {
        var id = (await Call("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = "Photo sorter", ["description"] = "Sorts new photos." }))["id"]!.GetValue<long>();
        await Write(id, "main.js", main);
        if (manifest is not null) await Write(id, "script.json", manifest);
        return id;
    }

    private Task Write(long id, string path, string text) => Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = path, ["text"] = text });

    private async Task Save(long id)
    {
        var saved = await Call("scripts.save", new JsonObject { ["id"] = id });
        Assert.True(saved["saved"]!.GetValue<bool>(), saved.ToJsonString());
        await _rpc.ExplainAfterSave;
    }

    private Task<JsonNode> Explain(long id) => Call("scripts.explain", new JsonObject { ["id"] = id });

    /// <summary>Asks for words and waits for the pass to end.</summary>
    private async Task<JsonNode> Refresh(long id)
    {
        await Call("scripts.explainRefresh", new JsonObject { ["id"] = id });
        await _explain.IdleAsync(id).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        return await Explain(id);
    }

    /// <summary>A good reply for <see cref="Main"/>; <paramref name="description"/> tells one apart from another.</summary>
    private static string Words(string description = "Says hello and backs up photos.") => new JsonObject
    {
        ["description"] = description,
        ["summary"] = new JsonObject
        {
            ["what"] = "It logs a greeting, then asks the computer to back up photos.",
            ["how"] = new JsonArray("Say hello", "Back up the photos"),
            ["wrong"] = new JsonArray("If the backup fails, the run ends with an error."),
            ["testRun"] = "A Test run logs the greeting; the backup is asked for as usual.",
        },
        ["steps"] = new JsonArray(
            new JsonObject { ["file"] = "main.js", ["line"] = 3, ["title"] = "Greeting", ["text"] = "Writes hello to the log." },
            new JsonObject { ["file"] = "main.js", ["line"] = 4, ["text"] = "Asks the computer to back up photos.", ["sends"] = "a host task request" }),
        ["walks"] = new JsonArray(
            new JsonObject { ["name"] = "All goes well", ["steps"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 3 }, new JsonObject { ["file"] = "main.js", ["line"] = 4, ["note"] = "backup" }) },
            new JsonObject { ["name"] = "Backup refused", ["steps"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 4 }) }),
    }.ToJsonString();

    private long Rows(string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(_db.ConnectionString);
        return Convert.ToInt64(DbCommands.Scalar(c, sql, args), System.Globalization.CultureInfo.InvariantCulture);
    }

    // ---------------------------------------------------------------- the migration and the hash

    [Fact]
    public void TheMigration_MakesAStrictTable_KeyedByAScriptThatExists()
    {
        using var c = Db.Open(_db.ConnectionString);
        var sql = DbCommands.Scalar(c, "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'script_explanations';") as string;
        Assert.NotNull(sql);
        Assert.Contains("STRICT", sql);
        Assert.Contains("ON DELETE CASCADE", sql);
        // No row for a script that is not there.
        Assert.Throws<SqliteException>(() => DbCommands.Exec(c,
            "INSERT INTO script_explanations (script_id, code_hash, words, updated_at) VALUES (424242, 'h', '{}', 'now');"));
    }

    [Fact]
    public void TheCodeHash_IsTheSameForCrLfAndLf_AndDiffersWhenAPathOrALineDoes()
    {
        static ScriptExplain.SavedFile F(string path, string text) => ScriptExplain.Read(path, Encoding.UTF8.GetBytes(text));
        var lf = ScriptExplain.CodeHash([F("main.js", "a\nb\n"), F("script.json", "{}\n")]);
        Assert.Equal(lf, ScriptExplain.CodeHash([F("script.json", "{}\r\n"), F("main.js", "a\r\nb\r\n")]));
        Assert.Equal(lf, ScriptExplain.CodeHash([F("main.js", "a\rb\r"), F("script.json", "{}\n")]));
        // A UTF-8 byte order mark is not part of the text.
        Assert.Equal(lf, ScriptExplain.CodeHash([ScriptExplain.Read("main.js", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("a\nb\n")]), F("script.json", "{}\n")]));
        Assert.NotEqual(lf, ScriptExplain.CodeHash([F("main.js", "a\nc\n"), F("script.json", "{}\n")]));
        Assert.NotEqual(lf, ScriptExplain.CodeHash([F("lib/main.js", "a\nb\n"), F("script.json", "{}\n")]));
        Assert.NotEqual(lf, ScriptExplain.CodeHash([F("main.js", "a\nb\n")]));
        // A path and content that run together differently are told apart.
        Assert.NotEqual(ScriptExplain.CodeHash([F("ab", "c")]), ScriptExplain.CodeHash([F("a", "bc")]));
    }

    [Fact]
    public async Task ASavedVersionWithCrLf_IsNotStale_ForWordsWrittenOverTheSameLinesWithLf()
    {
        var id = await NewScript();
        await Save(id);
        Assert.False((await Refresh(id))["stale"]!.GetValue<bool>());
        await Write(id, "main.js", Main.Replace("\n", "\r\n", StringComparison.Ordinal));
        await Save(id);

        var answer = await Explain(id);
        Assert.False(answer["stale"]!.GetValue<bool>());
        Assert.Equal(1, Passes); // nothing to write again
    }

    // ---------------------------------------------------------------- reading and a pass

    [Fact]
    public async Task AScriptWithNoWords_AnswersNullWords_AndWhatItNeeds_FromItsOwnFiles()
    {
        var manifest = """
            { "name": "Photo sorter", "main": "main.js", "integrations": ["Photo API", "email:Inbox"],
              "settings": [{ "name": "folder", "type": "string" }, { "name": "limit", "type": "int" }] }
            """;
        var id = await NewScript(Main + "await hostTask(\"Clean temp\");\nawait hostTask( 'Backup photos' );\n", manifest);
        await Save(id);

        var answer = await Explain(id);
        Assert.Null(answer["words"]);
        Assert.False(answer["stale"]!.GetValue<bool>());
        Assert.False(answer["working"]!.GetValue<bool>());
        Assert.Null(answer["error"]);
        var needs = answer["needs"]!;
        Assert.Equal(["Photo API", "email:Inbox"], needs["integrations"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["Backup photos", "Clean temp"], needs["hostTasks"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["folder", "limit"], needs["settings"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("photo-api.example.test", needs["hosts"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(0, Passes); // reading never starts a pass
    }

    [Fact]
    public async Task TheHosts_AreThoseOfTheIntegrationsATeamMoveRenamedHere_AndARemovedOneHasNone()
    {
        const string at = "'2026-12-01T00:00:00Z'";
        ScriptTestKit.Execute(_db, $"""
            INSERT INTO apis (id, name, base_url, created_at, updated_at) VALUES (71, 'Twilio', 'https://other.test', {at}, {at}), (72, 'Twilio 2', 'https://moved.test', {at}, {at}), (73, 'Maps', 'https://maps.test', {at}, {at});
            INSERT INTO integration_aliases (team_id, alias, kind, target_id, created_at) VALUES ({_team}, 'Twilio', 'api', 72, {at});
            """);
        _explain.HostsOf = names => ScriptExplain.IntegrationHosts(_db.ConnectionString, names);
        var id = await NewScript(Main, """{ "name": "Photo sorter", "main": "main.js", "integrations": ["Twilio", "Maps"] }""");
        async Task<string> Needs(string what) => (await Explain(id))["needs"]![what]!.ToJsonString();

        Assert.Equal("""["maps.test","moved.test"]""", await Needs("hosts"));
        Assert.Equal("""["Twilio","Maps"]""", await Needs("integrations")); // as the script writes them
        ScriptTestKit.Execute(_db, "DELETE FROM apis WHERE id = 72;");
        Assert.Equal("""["maps.test"]""", await Needs("hosts"));
        ScriptTestKit.Execute(_db, "DELETE FROM integration_aliases;");
        Assert.Equal("""["maps.test","other.test"]""", await Needs("hosts"));
    }

    [Fact]
    public async Task AScriptNeverSaved_IsRefusedWords_AndNoPassRuns()
    {
        var id = await NewScript();
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.explainRefresh", new JsonObject { ["id"] = id }));
        Assert.Equal("refused", refused.Code);
        Assert.Contains("save the script first", refused.Message);
        Assert.Null((await Explain(id))["words"]);
        Assert.Null((await Explain(id))["savedCode"]); // nothing saved: the dialog charts the working text
        Assert.Equal(0, Passes);
    }

    [Fact]
    public async Task ARefresh_WritesTheWords_FromTheSavedVersionWithLineNumbers_AndPushesTheChange()
    {
        var id = await NewScript();
        await Save(id);
        await Write(id, "main.js", "// not saved yet\n"); // the words are the saved version's, not the working files'

        var answer = await Refresh(id);

        var words = answer["words"]!;
        Assert.Equal("Says hello and backs up photos.", words["description"]!.GetValue<string>());
        Assert.Equal(2, words["steps"]!.AsArray().Count);
        Assert.Equal(2, words["walks"]!.AsArray().Count);
        Assert.False(answer["working"]!.GetValue<bool>());
        Assert.False(answer["stale"]!.GetValue<bool>());
        var prompt = Assert.Single(_prompts);
        Assert.Contains("    3| log('hello', n);", prompt);
        Assert.DoesNotContain("not saved yet", prompt);
        // The dialog charts the saved code the words are about, never the unsaved working file.
        var savedCode = answer["savedCode"]!.AsObject();
        Assert.DoesNotContain("script.json", savedCode.Select(kv => kv.Key));
        Assert.Equal(Main, savedCode["main.js"]!.GetValue<string>());
        // The open dialog hears of it: when the pass started (working) and when it ended (the words).
        await WaitFor(() => _pushed.Count >= 2);
        lock (_pushed)
        {
            Assert.True(_pushed[0]["data"]!["working"]!.GetValue<bool>());
            Assert.Equal(id, _pushed[^1]["data"]!["id"]!.GetValue<long>());
            Assert.False(_pushed[^1]["data"]!["working"]!.GetValue<bool>());
            Assert.NotNull(_pushed[^1]["data"]!["words"]);
        }
    }

    [Fact]
    public async Task AfterASaveThatChangedTheFiles_TheWordsAreStale_AndAreWrittenAgainByThemselves()
    {
        var id = await NewScript();
        await Save(id);
        await Refresh(id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent = async _ => { await gate.Task; return Words("Says hello twice."); };

        await Write(id, "main.js", Main + "log('again');\n");
        await Save(id);

        // Until the new pass ends, the old words stay and say they are stale.
        var meanwhile = await Explain(id);
        Assert.True(meanwhile["stale"]!.GetValue<bool>());
        Assert.True(meanwhile["working"]!.GetValue<bool>());
        Assert.Equal("Says hello and backs up photos.", meanwhile["words"]!["description"]!.GetValue<string>());

        gate.SetResult();
        await _explain.IdleAsync(id).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var after = await Explain(id);
        Assert.False(after["stale"]!.GetValue<bool>());
        Assert.Equal("Says hello twice.", after["words"]!["description"]!.GetValue<string>());
        Assert.Equal(2, Passes);
    }

    [Fact]
    public async Task ASaveOfAScriptThatNeverHadWords_StartsNoPass()
    {
        var id = await NewScript();
        await Save(id);
        await Write(id, "main.js", Main + "log('again');\n");
        await Save(id);
        await _explain.IdleAsync(id);

        Assert.Equal(0, Passes);
        Assert.False(_explain.IsWorking(id));
        Assert.Null((await Explain(id))["words"]);
    }

    [Fact]
    public async Task OnePassAtATime_ASecondRefreshWhileItRuns_AnswersWorking_AndStartsNoOther()
    {
        var id = await NewScript();
        await Save(id);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _agent = async _ => { await gate.Task; return Words(); };

        var first = await Call("scripts.explainRefresh", new JsonObject { ["id"] = id });
        var second = await Call("scripts.explainRefresh", new JsonObject { ["id"] = id });
        Assert.True(first["working"]!.GetValue<bool>());
        Assert.True(second["working"]!.GetValue<bool>());
        await WaitFor(() => Passes == 1);

        gate.SetResult();
        await _explain.IdleAsync(id).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(1, Passes);
        Assert.False((await Explain(id))["working"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ABadReply_KeepsTheEarlierWords_AndSaysWhy_UntilAGoodOne()
    {
        var id = await NewScript();
        await Save(id);
        await Refresh(id);

        _agent = _ => Task.FromResult("Sorry, I cannot help with that.");
        var bad = await Refresh(id);
        Assert.Equal("the agent's answer was not JSON", bad["error"]!.GetValue<string>());
        Assert.Equal("Says hello and backs up photos.", bad["words"]!["description"]!.GetValue<string>());

        _agent = _ => throw new RpcException("failed", "the claude run did not finish: timed out");
        Assert.Equal("the claude run did not finish: timed out", (await Refresh(id))["error"]!.GetValue<string>());

        _agent = _ => Task.FromResult(Words("Fresh words."));
        var good = await Refresh(id);
        Assert.Null(good["error"]);
        Assert.Equal("Fresh words.", good["words"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheWords_GoWithTheScript()
    {
        var id = await NewScript();
        await Save(id);
        await Refresh(id);
        Assert.Equal(1, Rows("SELECT COUNT(*) FROM script_explanations WHERE script_id = $s;", ("$s", id)));

        await Call("scripts.delete", new JsonObject { ["id"] = id });

        Assert.Equal(0, Rows("SELECT COUNT(*) FROM script_explanations;"));
    }

    [Fact]
    public async Task OnlyThePerson_AsksForWords_AnyoneReadsThem()
    {
        var id = await NewScript();
        await Save(id);
        foreach (var actor in new[] { new Actor(Actor.Agent, "Photos/Dev"), new Actor(Actor.Concierge, null), Actor.CloudViewer("visitor@example.test", "read") })
        {
            using var _ = Actor.Use(actor);
            await Assert.ThrowsAsync<RpcException>(() => Call("scripts.explainRefresh", new JsonObject { ["id"] = id }));
            Assert.Null((await Explain(id))["words"]);
        }
        Assert.Equal(0, Passes);
        Assert.Contains("scripts.explain", ScriptsRpc.Reads);
        Assert.Contains("scripts.explainRefresh", ScriptsRpc.Changes);
    }

    // ---------------------------------------------------------------- the reply's check

    private static readonly Dictionary<string, int> Lines = new() { ["main.js"] = 4, ["lib/util.js"] = 10 };

    private static JsonObject Checked(string reply)
    {
        var result = ScriptExplainWords.Check(reply, Lines);
        Assert.Null(result.Error);
        return result.Words!;
    }

    [Theory]
    [InlineData("", "the agent gave no answer")]
    [InlineData("not json at all", "the agent's answer was not JSON")]
    [InlineData("{ \"description\": ", "the agent's answer was not JSON")]
    [InlineData("[1, 2]", "the agent's answer was not JSON")]
    [InlineData("{}", "the agent's answer has no description")]
    [InlineData("{\"description\":\"x\"}", "the agent's answer has no summary")]
    [InlineData("{\"description\":\"x\",\"summary\":{}}", "the agent's summary has no what")]
    [InlineData("{\"description\":\"x\",\"summary\":{\"what\":\"w\"}}", "the agent's summary has no how (a list of steps)")]
    [InlineData("{\"description\":\"x\",\"summary\":{\"what\":\"w\",\"how\":[]}}", "the agent's summary has no wrong (a list)")]
    [InlineData("{\"description\":\"x\",\"summary\":{\"what\":\"w\",\"how\":[],\"wrong\":[]}}", "the agent's summary has no testRun")]
    [InlineData("{\"description\":\"x\",\"summary\":{\"what\":\"w\",\"how\":[],\"wrong\":[],\"testRun\":\"t\"}}", "the agent's answer has no steps (a list)")]
    [InlineData("{\"description\":\"x\",\"summary\":{\"what\":\"w\",\"how\":[],\"wrong\":[],\"testRun\":\"t\"},\"steps\":[]}", "the agent's answer has no walks (a list)")]
    [InlineData("{\"description\":42,\"summary\":{\"what\":\"w\",\"how\":[],\"wrong\":[],\"testRun\":\"t\"},\"steps\":[],\"walks\":[]}", "the agent's answer has no description")]
    [InlineData("{\"description\":\"  \",\"summary\":{\"what\":\"w\",\"how\":[],\"wrong\":[],\"testRun\":\"t\"},\"steps\":[],\"walks\":[]}", "the agent's answer has no description")]
    [InlineData("{\"description\":\"x\",\"summary\":{\"what\":\"w\",\"how\":\"one\",\"wrong\":[],\"testRun\":\"t\"},\"steps\":[],\"walks\":[]}", "the agent's summary has no how (a list of steps)")]
    [InlineData("{\"description\":\"x\",\"summary\":{\"what\":\"w\",\"how\":[],\"wrong\":[],\"testRun\":\"t\"},\"steps\":{},\"walks\":[]}", "the agent's answer has no steps (a list)")]
    public void AReplyThatIsNotTheWords_IsRefused_WithTheReason(string reply, string why)
    {
        var result = ScriptExplainWords.Check(reply, Lines);
        Assert.Null(result.Words);
        Assert.Equal(why, result.Error);
    }

    [Fact]
    public void AnOversizeReply_IsRefused_NotCut()
    {
        var huge = Words().Replace("Says hello", new string('x', ScriptExplainWords.MaxReplyChars), StringComparison.Ordinal);
        Assert.Equal("the agent's answer was too long to be the words of one script", ScriptExplainWords.Check(huge, Lines).Error);
    }

    [Fact]
    public void TheWords_InACodeFenceOrAfterProse_AreRead()
    {
        Assert.Equal("Says hello and backs up photos.", Checked("Here you are:\n```json\n" + Words() + "\n```\n")["description"]!.GetValue<string>());
    }

    [Fact]
    public void StepsAndWalkSteps_ThatAreNotARealLine_AreDropped_AndAWalkLeftEmptyGoes()
    {
        var reply = JsonNode.Parse(Words())!.AsObject();
        reply["steps"] = new JsonArray(
            new JsonObject { ["file"] = "main.js", ["line"] = 4, ["text"] = "kept" },
            new JsonObject { ["file"] = "main.js", ["line"] = 5, ["text"] = "past the last line" },
            new JsonObject { ["file"] = "main.js", ["line"] = 0, ["text"] = "line 0" },
            new JsonObject { ["file"] = "main.js", ["line"] = -1, ["text"] = "negative" },
            new JsonObject { ["file"] = "main.js", ["line"] = 2.5, ["text"] = "not whole" },
            new JsonObject { ["file"] = "main.js", ["line"] = "3", ["text"] = "a string line" },
            new JsonObject { ["file"] = "main.js", ["line"] = 9_999_999_999L, ["text"] = "overflow" },
            new JsonObject { ["file"] = "other.js", ["line"] = 1, ["text"] = "no such file" },
            new JsonObject { ["file"] = "../main.js", ["line"] = 1, ["text"] = "outside" },
            new JsonObject { ["file"] = "MAIN.JS", ["line"] = 1, ["text"] = "another case is another file" },
            new JsonObject { ["file"] = "lib\\util.js", ["line"] = 10, ["text"] = "a backslash path" },
            new JsonObject { ["file"] = "./main.js", ["line"] = 1, ["text"] = "a ./ path" },
            new JsonObject { ["file"] = "main.js", ["line"] = 4, ["text"] = "the same line twice" },
            new JsonObject { ["file"] = "main.js", ["line"] = 2 },
            new JsonObject { ["file"] = "main.js", ["line"] = 3, ["text"] = 7 },
            "not an object");
        reply["walks"] = new JsonArray(
            new JsonObject { ["name"] = "Nowhere", ["steps"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 99 }) },
            new JsonObject { ["name"] = "Somewhere", ["steps"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 99 }, new JsonObject { ["file"] = "main.js", ["line"] = 1 }) },
            new JsonObject { ["steps"] = new JsonArray(new JsonObject { ["file"] = "main.js", ["line"] = 1 }) });

        var words = Checked(reply.ToJsonString());

        var steps = words["steps"]!.AsArray().Select(s => (s!["file"]!.GetValue<string>(), s["line"]!.GetValue<int>(), s["text"]!.GetValue<string>())).ToList();
        Assert.Equal([("lib/util.js", 10, "a backslash path"), ("main.js", 1, "a ./ path"), ("main.js", 4, "kept")], steps);
        var walk = Assert.Single(words["walks"]!.AsArray())!;
        Assert.Equal("Somewhere", walk["name"]!.GetValue<string>());
        Assert.Equal(1, Assert.Single(walk["steps"]!.AsArray())!["line"]!.GetValue<int>());
    }

    [Fact]
    public void TextsAndLists_AreCutToTheirLimits_AndNothingElseTheAgentWroteIsKept()
    {
        var reply = JsonNode.Parse(Words())!.AsObject();
        reply["description"] = new string('d', 5_000);
        reply["summary"]!["how"] = new JsonArray([.. Enumerable.Range(1, 50).Select(i => (JsonNode?)JsonValue.Create($"step {i}"))]);
        reply["summary"]!["wrong"] = new JsonArray("", "  ", 3, "real");
        reply["summary"]!["secret"] = "sk-not-kept";
        reply["tokens"] = 12345;
        reply["steps"]![0]!["text"] = "bell\u0007 and\r\nnew line";
        reply["steps"]![0]!["extra"] = "not kept";
        reply["steps"]![1]!["reads"] = new JsonObject { ["not"] = "a string" };
        reply["walks"] = new JsonArray([.. Enumerable.Range(1, 9).Select(i => (JsonNode?)new JsonObject
        {
            ["name"] = new string('n', 500),
            ["steps"] = new JsonArray([.. Enumerable.Range(0, 250).Select(s => (JsonNode?)new JsonObject
                { ["file"] = "main.js", ["line"] = 1, ["note"] = s == 0 ? new string('o', 900) : "n" })]),
        })]);

        var words = Checked(reply.ToJsonString());

        var description = words["description"]!.GetValue<string>();
        Assert.Equal(ScriptExplainWords.MaxDescription, description.Length);
        Assert.EndsWith("…", description);
        Assert.Equal(ScriptExplainWords.MaxListItems, words["summary"]!["how"]!.AsArray().Count);
        Assert.Equal(["real"], words["summary"]!["wrong"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["what", "how", "wrong", "testRun"], words["summary"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["description", "summary", "steps", "walks"], words.Select(p => p.Key));
        var first = words["steps"]![0]!.AsObject();
        Assert.Equal("bell and\nnew line", first["text"]!.GetValue<string>());
        Assert.DoesNotContain("extra", first.Select(p => p.Key));
        Assert.Null(words["steps"]![1]!["reads"]);
        Assert.Equal(ScriptExplainWords.MaxWalks, words["walks"]!.AsArray().Count);
        var walk = words["walks"]![0]!;
        Assert.Equal(ScriptExplainWords.MaxWalkName, walk["name"]!.GetValue<string>().Length);
        Assert.Equal(ScriptExplainWords.MaxWalkSteps, walk["steps"]!.AsArray().Count);
        Assert.Equal(ScriptExplainWords.MaxNote, walk["steps"]![0]!["note"]!.GetValue<string>().Length);
        Assert.DoesNotContain("sk-not-kept", words.ToJsonString());
    }

    [Fact]
    public void ManySteps_AreCutToTheMost()
    {
        var reply = JsonNode.Parse(Words())!.AsObject();
        reply["steps"] = new JsonArray([.. Enumerable.Range(1, 600).Select(i => (JsonNode?)new JsonObject { ["file"] = "big.js", ["line"] = i, ["text"] = "x" })]);
        var words = ScriptExplainWords.Check(reply.ToJsonString(), new Dictionary<string, int> { ["big.js"] = 1000 }).Words!;
        Assert.Equal(ScriptExplainWords.MaxSteps, words["steps"]!.AsArray().Count);
    }

    [Fact]
    public void ThePrompt_NumbersEachLine_AndALastLineBreakStartsNoLine()
    {
        Assert.Equal(["a", "b"], ScriptExplain.Lines("a\nb\n"));
        Assert.Equal(["a", "", "b"], ScriptExplain.Lines("a\n\nb"));
        Assert.Empty(ScriptExplain.Lines(""));
        var prompt = ScriptExplainPrompt.Build("Photo \"sorter\"", "Sorts\nphotos", [("main.js", "one\ntwo\n"), ("lib/a.js", "x")]);
        Assert.Contains("--- main.js\n    1| one\n    2| two\n", prompt);
        Assert.Contains("--- lib/a.js\n    1| x\n", prompt);
        Assert.Contains("\"Photo 'sorter'\"", prompt);
        Assert.Contains("Sorts photos", prompt);
        Assert.Contains("\"walks\"", prompt);
    }

    private static async Task WaitFor(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("the condition did not come true");
            await Task.Delay(20, Ct);
        }
    }
}
