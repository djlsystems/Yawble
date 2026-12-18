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
        ScriptTestKit.OffsetUseIds(_db);
        var folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = new ScriptRunner(_store, folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _rpc = new ScriptsRpc(_bus, _store, folders, _runner, _events, (team, name) => team == "Photos" && name == "Support Inbox");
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

    /// <summary>A script no team uses.</summary>
    private async Task<long> Unassigned(string name = "Draft") =>
        (await Call("scripts.create", new JsonObject { ["name"] = name }))["id"]!.GetValue<long>();

    /// <summary>The team's use of a script (Photos' unless another team is given).</summary>
    private ScriptUse Use(long id, long? team = null) => _store.UseOf(id, team ?? _team)!;

    private static string[] Teams(JsonNode script) => [.. script["teams"]!.AsArray().Select(t => t!["team"]!.GetValue<string>())];

    private string Folder(string key) => Path.Combine(_db.Dir, "scripts", key);

    [Fact]
    public async Task ANewScript_IsAMemberOfItsTeam_WithAStarterMain_AndIsListed()
    {
        var id = await NewScript();
        var script = await Call("scripts.get", new JsonObject { ["id"] = id });
        Assert.Equal(("smoke-session-logger", "Photos", false, true, false), (script["key"]!.GetValue<string>(), Teams(script).Single(),
            script["saved"]!.GetValue<bool>(), script["unsaved"]!.GetValue<bool>(), script["running"]!.GetValue<bool>()));
        Assert.Equal((_team, "Smokesessionlogger", 20), (script["use"]!["teamId"]!.GetValue<long>(), script["use"]!["member"]!.GetValue<string>(), script["use"]!["maxTells"]!.GetValue<int>()));
        Assert.True(Directory.Exists(Path.Combine(Folder("smoke-session-logger"), ".git"))); // its folder is the script's own, under no team
        Assert.Equal(["main.js", "script.json"], script["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        Assert.Equal("Smoke session logger", script["manifest"]!["name"]!.GetValue<string>());
        Assert.Contains("from 'yawble'", (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "main.js" }))["text"]!.GetValue<string>());
        Assert.True(_store.IsScriptMember(script["teams"]![0]!["memberId"]!.GetValue<long>()));
        Assert.Single((await Call("scripts.list")).AsArray());
        Assert.Single((await Call("scripts.list", new JsonObject { ["teamId"] = _team })).AsArray());

        // A second script of the same name is refused by the team (the member's name is taken), and nothing is left behind.
        await Assert.ThrowsAsync<RpcException>(() => NewScript());
        Assert.Single((await Call("scripts.list")).AsArray());
        Assert.False(Directory.Exists(Folder("smoke-session-logger-2")));
    }

    [Fact]
    public async Task AWriteThatSaysWhatItRead_IsRefusedWhenTheFileChangedSince_AndOverwritesOnlyWithoutIt()
    {
        var id = await NewScript();
        JsonObject File(string text, string? baseHash = null)
        {
            var p = new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = text };
            if (baseHash is not null) p["baseHash"] = baseHash;
            return p;
        }
        async Task<JsonNode> Read() => await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "main.js" });

        // The editor reads the file, and writes on what it read: the answer carries the hash to write on next.
        var read = await Read();
        var seen = read["hash"]!.GetValue<string>();
        Assert.Equal(64, seen.Length);
        var first = await Call("scripts.write", File("// mine 1\n", seen));
        var mine = first["hash"]!.GetValue<string>();
        Assert.NotEqual(seen, mine);
        Assert.Equal(mine, (await Read())["hash"]!.GetValue<string>());

        // Someone else writes the file (a tool caller passes no check value, and is never refused).
        var theirs = (await Call("scripts.write", File("// theirs\n")))["hash"]!.GetValue<string>();

        // The editor's next write is on what it last saw: refused, and nothing is written.
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.write", File("// mine 2\n", mine)));
        Assert.Equal(ScriptsRpc.ChangedCode, refused.Code);
        Assert.Contains("main.js changed since it was read", refused.Message);
        Assert.Equal(("// theirs\n", theirs), ((await Read())["text"]!.GetValue<string>(), (await Read())["hash"]!.GetValue<string>()));

        // The person's choice: overwrite (a write without the check value), or reload and write on what is there.
        await Call("scripts.write", File("// mine 2\n"));
        Assert.Equal("// mine 2\n", (await Read())["text"]!.GetValue<string>());
        var reloaded = (await Read())["hash"]!.GetValue<string>();
        await Call("scripts.write", File("// mine 3\n", reloaded.ToUpperInvariant())); // the hash's case does not matter
        Assert.Equal("// mine 3\n", (await Read())["text"]!.GetValue<string>());

        // A file that was not there has the empty hash: a new file is written on it, and refused once it exists.
        JsonObject Fresh(string text) => new() { ["id"] = id, ["path"] = "lib/new.js", ["text"] = text, ["baseHash"] = "" };
        await Call("scripts.write", Fresh("export const a = 1;\n"));
        Assert.Equal(ScriptsRpc.ChangedCode, (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.write", Fresh("export const a = 2;\n")))).Code);
        // A file deleted under the editor is a change too.
        await Call("scripts.deleteFile", new JsonObject { ["id"] = id, ["path"] = "main.js" });
        Assert.Equal(ScriptsRpc.ChangedCode, (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.write", File("// mine 4\n", reloaded)))).Code);
    }

    [Fact]
    public async Task EveryChangeToAScriptsWorkingFiles_IsPushed_WithTheFilesHashWhenItIsOneFile()
    {
        var id = await NewScript();
        var pushed = new List<(string Name, JsonNode? Data)>();
        using var subscription = Subscribe(pushed);
        List<(string? Path, string? Hash)> Files()
        {
            lock (pushed) return [.. pushed.Where(e => e.Name == ScriptsRpc.FilesEvent && e.Data!["id"]!.GetValue<long>() == id)
                .Select(e => (e.Data!["path"]?.GetValue<string>(), e.Data!["hash"]?.GetValue<string>()))];
        }

        var written = (await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "// one\n" }))["hash"]!.GetValue<string>();
        await Wait.UntilAsync(() => Files().Count == 1, "the write's event");
        Assert.Equal(("main.js", written), Files()[0]);

        await Call("scripts.newFolder", new JsonObject { ["id"] = id, ["path"] = "lib" });
        await Call("scripts.renameFile", new JsonObject { ["id"] = id, ["path"] = "main.js", ["to"] = "lib/main.js" });
        await Call("scripts.deleteFile", new JsonObject { ["id"] = id, ["path"] = "lib/main.js" });
        await Wait.UntilAsync(() => Files().Count == 4, "the folder's, the rename's and the delete's events");
        Assert.All(Files().Skip(1), f => Assert.Equal((null, null), f));

        // A refused write changes nothing, so nothing is pushed.
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "script.json", ["text"] = "{}", ["baseHash"] = "not-it" }));
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "b.js", ["text"] = "" });
        await Wait.UntilAsync(() => Files().Count == 5, "the last write's event");
        Assert.Equal("b.js", Files()[4].Path);
    }

    [Fact]
    public async Task AScriptSaysWhetherItEverRanForReal_ATestRunAndASkippedRunDoNotCount()
    {
        var id = await NewScript();
        async Task<bool> RanLive() => (await Call("scripts.get", new JsonObject { ["id"] = id }))["use"]!["ranLive"]!.GetValue<bool>();
        Assert.False(await RanLive());
        var use = Use(id).Id;

        _runner.Start(use, "test:concierge", new JsonObject { ["kind"] = "person" }, new ScriptRunOptions(Test: true, Working: true));
        await _runner.WhenIdleAsync();
        Assert.False(await RanLive());
        Assert.False(_store.HasLiveRun(use));

        // A run that was skipped never ran: it does not count either.
        var skipped = _store.StartRun(use, "trigger:1", null, null, test: false, working: false);
        _store.EndRun(skipped, ScriptRunStatus.Skipped, null, "it was already running");
        Assert.False(_store.HasLiveRun(use));

        await Call("scripts.run", new JsonObject { ["id"] = id });
        Assert.True(await RanLive()); // from the moment it starts
        await _runner.WhenIdleAsync();
        Assert.True(await RanLive());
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

        // Every event names the run as its identifier (ENG-S7) and the team by its uid, never the numbers.
        var uid = (await _bus.TeamKeysForScreenAsync(Ct)).Single().Uid;
        var runNumber = start["runId"]!.GetValue<long>();
        lock (pushed)
        {
            foreach (var e in pushed.Where(e => e.Name is ScriptsRpc.OutputEvent or ScriptsRpc.RunEvent))
            {
                var named = e.Name == ScriptsRpc.RunEvent ? e.Data!["id"] : e.Data!["runId"];
                Assert.True(named!.AsValue().TryGetValue<string>(out var text), $"{e.Name} names its run as text");
                Assert.Equal(runNumber, Yawble.Core.Teams.Ident.Read(text)!.Number);
                Assert.Equal(Yawble.Core.Teams.IdentKind.ScriptRun, Yawble.Core.Teams.Ident.Read(text)!.Kind ?? Yawble.Core.Teams.IdentKind.ScriptRun);
            }
            Assert.All(pushed.Where(e => e.Name == ScriptsRpc.RunEvent), e => Assert.Equal(uid, e.Data!["teamId"]!.GetValue<string>()));
        }

        // The window starts no Test run: a call that asks for one is refused and runs nothing, and what a Test run
        // is given (an input, setting values, made-up replies) is not taken by a real run.
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.run", new JsonObject { ["id"] = id, ["test"] = true, ["input"] = new JsonObject { ["kind"] = "folder" } }));
        Assert.Equal(("refused", ScriptsRpc.NoTestRunHere), (refused.Code, refused.Message));
        Assert.Single((await Call("scripts.runs", new JsonObject { ["id"] = id })).AsArray());
        var plain = await Call("scripts.run", new JsonObject { ["id"] = id, ["input"] = new JsonObject { ["kind"] = "folder" }, ["tellReplies"] = new JsonObject { ["Dev"] = "ok" } });
        await _runner.WhenIdleAsync();
        var plainRun = await Call("scripts.runGet", new JsonObject { ["runId"] = plain["runId"]!.GetValue<long>() });
        Assert.Equal((false, "person", "person"), (plainRun["test"]!.GetValue<bool>(), plainRun["startedBy"]!.GetValue<string>(), plainRun["input"]!["kind"]!.GetValue<string>()));
    }

    [Fact]
    public async Task SettingsAndLimitsAreKept_AndDeleteRemovesTheScriptItsMemberAndItsFolder()
    {
        var id = await NewScript();
        var changed = await Call("scripts.settings", new JsonObject { ["id"] = id, ["values"] = new JsonObject { ["threshold"] = 0.6 }, ["timeoutMin"] = 30, ["maxTells"] = 5 });
        Assert.Equal((30, 5), (changed["teams"]![0]!["timeoutMin"]!.GetValue<int>(), changed["teams"]![0]!["maxTells"]!.GetValue<int>()));
        Assert.Equal(0.6, (await Call("scripts.get", new JsonObject { ["id"] = id }))["use"]!["settings"]!["threshold"]!.GetValue<double>());
        var none = await Call("scripts.settings", new JsonObject { ["id"] = id, ["timeoutMin"] = null });
        Assert.Null(none["teams"]![0]!["timeoutMin"]);
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.settings", new JsonObject { ["id"] = id, ["timeoutMin"] = 0 }));

        var member = changed["teams"]![0]!["memberId"]!.GetValue<long>();
        var deleted = await Call("scripts.delete", new JsonObject { ["id"] = id });
        Assert.True(deleted["deleted"]!.GetValue<bool>());
        Assert.Equal(["Photos"], deleted["teams"]!.AsArray().Select(t => t!.GetValue<string>())); // the teams it was removed from
        Assert.Empty((await Call("scripts.list")).AsArray());
        Assert.False(_store.IsScriptMember(member));
        Assert.DoesNotContain(await _bus.AgentCardsAsync(_team, Ct), c => c.Member.Id == member);
        Assert.False(Directory.Exists(Folder("smoke-session-logger")));
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.get", new JsonObject { ["id"] = id }));
    }

    [Fact]
    public async Task TellingOtherTeams_IsOnUntilThePersonTurnsItOff_AndAVisitorOnlyReadsIt()
    {
        Assert.True((await Call("scripts.appSettings"))["tellOtherTeams"]!.GetValue<bool>());
        Assert.True(_store.TellOtherTeams());

        Assert.False((await Call("scripts.setAppSettings", new JsonObject { ["tellOtherTeams"] = false }))["tellOtherTeams"]!.GetValue<bool>());
        Assert.False(_store.TellOtherTeams());
        Assert.False(new ScriptStore(_db.ConnectionString).TellOtherTeams()); // kept in the database
        Assert.False((await Call("scripts.appSettings"))["tellOtherTeams"]!.GetValue<bool>());

        // Nothing given changes nothing; a value that is not true or false is refused.
        Assert.False((await Call("scripts.setAppSettings", []))["tellOtherTeams"]!.GetValue<bool>());
        Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.setAppSettings", new JsonObject { ["tellOtherTeams"] = "yes" }))).Code);

        using (Actor.Use(Actor.CloudViewer("visitor@example.test", "read")))
        {
            Assert.False((await Call("scripts.appSettings"))["tellOtherTeams"]!.GetValue<bool>());
            await Assert.ThrowsAsync<RpcException>(() => Call("scripts.setAppSettings", new JsonObject { ["tellOtherTeams"] = true }));
        }
        Assert.True((await Call("scripts.setAppSettings", new JsonObject { ["tellOtherTeams"] = true }))["tellOtherTeams"]!.GetValue<bool>());
        Assert.True(_store.TellOtherTeams());
    }

    [Fact]
    public async Task TheRunLimit_IsEightUntilThePersonSetsIt_From1To32_AndAVisitorOnlyReadsIt()
    {
        Assert.Equal(8, ScriptStore.DefaultRunLimit);
        Assert.Equal(8, (await Call("scripts.appSettings"))["runLimit"]!.GetValue<int>());
        Assert.Equal(ScriptStore.DefaultRunLimit, _store.RunLimit());

        Assert.Equal(9, (await Call("scripts.setAppSettings", new JsonObject { ["runLimit"] = 9 }))["runLimit"]!.GetValue<int>());
        Assert.Equal(9, new ScriptStore(_db.ConnectionString).RunLimit()); // kept in the database
        // The other setting is left as it is, and nothing given changes nothing.
        Assert.True((await Call("scripts.setAppSettings", []))["tellOtherTeams"]!.GetValue<bool>());
        Assert.Equal(9, _store.RunLimit());

        foreach (JsonNode bad in new JsonNode[] { 0, 33, -1, "many", 2.5 })
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.setAppSettings", new JsonObject { ["runLimit"] = bad.DeepClone() }))).Code);
        Assert.Equal(9, _store.RunLimit());
        Assert.Throws<ArgumentException>(() => _store.SetRunLimit(33));

        using (Actor.Use(Actor.CloudViewer("visitor@example.test", "read")))
        {
            Assert.Equal(9, (await Call("scripts.appSettings"))["runLimit"]!.GetValue<int>());
            await Assert.ThrowsAsync<RpcException>(() => Call("scripts.setAppSettings", new JsonObject { ["runLimit"] = 2 }));
        }
        Assert.Equal(1, (await Call("scripts.setAppSettings", new JsonObject { ["runLimit"] = 1 }))["runLimit"]!.GetValue<int>());
        Assert.Equal(32, (await Call("scripts.setAppSettings", new JsonObject { ["runLimit"] = 32 }))["runLimit"]!.GetValue<int>());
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
                Assert.Equal("a script is changed, saved, enabled on a team and run by the person, on the Scripts page", refused.Message);
            }
            Assert.Equal("a script is changed, saved, enabled on a team and run by the person, on the Scripts page",
                (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.export", new JsonObject { ["id"] = id }))).Message);
            Assert.Single((await Call("scripts.list")).AsArray());
            Assert.Contains("from 'yawble'", (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "main.js" }))["text"]!.GetValue<string>());
            Assert.NotEmpty((await Call("scripts.starters")).AsArray());
            Assert.Empty((await Call("scripts.integrations")).AsArray()); // a read; this test's core was given no integrations
        }
        Assert.Empty(_launcher.Requests);
        using (Actor.Use(Actor.CloudViewer("owner@example.test")))
            await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "notes.md", ["text"] = "x" });
    }

    [Fact]
    public async Task EachStarter_MakesAScriptThatSaves_AndUsesOnlyWhatTheYawbleModuleHas()
    {
        var starters = (await Call("scripts.starters")).AsArray();
        Assert.Equal(["blank", "watch-folder", "poll-page", "ask-agent", "daily-report"], starters.Select(s => s!["id"]!.GetValue<string>()));
        Assert.All(starters, s => Assert.True(s!["name"]!.GetValue<string>().Length > 0 && s["description"]!.GetValue<string>().Length > 0));

        var module = File.ReadAllText(Path.Combine(Yawble.Core.Tests.Gateway.Binaries.RepoRoot, "core", "src", "Yawble.Core", "Scripts", "Module", "yawble", "index.js"));
        var exported = System.Text.RegularExpressions.Regex.Matches(module, @"^export (?:const|function|async function) (\w+)", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToHashSet();
        Assert.Contains("tell", exported);

        foreach (var starter in ScriptStarters.All)
        {
            var id = (await Call("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = "From " + starter.Id, ["starter"] = starter.Id }))["id"]!.GetValue<long>();
            var main = (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "main.js" }))["text"]!.GetValue<string>();
            Assert.Equal(starter.Main, main);
            var saved = await Call("scripts.save", new JsonObject { ["id"] = id });
            Assert.True(saved["saved"]!.GetValue<bool>(), starter.Id + ": " + saved["problems"]?.ToJsonString());

            var imports = System.Text.RegularExpressions.Regex.Matches(main, @"import \{([^}]*)\} from '([^']+)'");
            Assert.All(imports, m => Assert.True(m.Groups[2].Value == "yawble" || m.Groups[2].Value.StartsWith("node:", StringComparison.Ordinal), starter.Id + " imports " + m.Groups[2].Value));
            var used = imports.Where(m => m.Groups[2].Value == "yawble").SelectMany(m => m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            Assert.All(used, name => Assert.True(exported.Contains(name), $"{starter.Id} imports {name}, which the yawble module does not have"));

            // What the starter's settings and triggers declare is in its script.json.
            var manifest = (await Call("scripts.get", new JsonObject { ["id"] = id }))["manifest"]!;
            Assert.Equal(starter.Settings.Select(x => x.Name), manifest["settings"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
            Assert.Equal(starter.Triggers, manifest["triggers"]!.AsArray().Select(x => x!.GetValue<string>()));
            // Each setting a starter reads is one it declares.
            var read = System.Text.RegularExpressions.Regex.Matches(main, @"settings\.(\w+)").Select(m => m.Groups[1].Value).Distinct();
            Assert.All(read, name => Assert.Contains(name, starter.Settings.Select(x => x.Name)));
        }

        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = "Other", ["starter"] = "no-such" }));
        Assert.Equal("there is no starter 'no-such'", refused.Message);
    }

    [Fact]
    public async Task ANewFolder_IsListedAmongTheFiles()
    {
        var id = await NewScript();
        await Call("scripts.newFolder", new JsonObject { ["id"] = id, ["path"] = "lib/parts" });
        var files = (await Call("scripts.get", new JsonObject { ["id"] = id }))["files"]!.AsArray();
        Assert.Equal([("lib", true), ("lib/parts", true), ("main.js", false), ("script.json", false)], files.Select(f => (f!["path"]!.GetValue<string>(), f["folder"]!.GetValue<bool>())));
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.newFolder", new JsonObject { ["id"] = id, ["path"] = "../out" }));
    }

    [Fact]
    public async Task ADuplicate_IsANewSeparateScript_OfTheSavedVersion_UsedByNoTeamOrEnabledOnOne()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript();
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "lib/pipes.js", ["text"] = "export const pipes = 3;\n" });
        await Call("scripts.save", new JsonObject { ["id"] = id });
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "unsaved.js", ["text"] = "// not saved\n" });

        // With no team: a script of its own that no team uses, saved at once.
        var copied = await Call("scripts.duplicate", new JsonObject { ["id"] = id });
        Assert.True(copied["saved"]!.GetValue<bool>());
        Assert.Empty(copied["problems"]!.AsArray());
        var copy = copied["script"]!;
        Assert.Equal(("Smoke session logger copy", "smoke-session-logger-copy", true), (copy["name"]!.GetValue<string>(), copy["key"]!.GetValue<string>(), copy["saved"]!.GetValue<bool>()));
        Assert.Empty(Teams(copy));
        var copyId = copy["id"]!.GetValue<long>();
        Assert.NotEqual(id, copyId);
        var got = await Call("scripts.get", new JsonObject { ["id"] = copyId });
        // The saved version only: the unsaved working file is not copied. Its script.json carries its own name.
        Assert.Equal(["lib", "lib/pipes.js", "main.js", "script.json"], got["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        Assert.False(got["unsaved"]!.GetValue<bool>());
        Assert.Equal("Smoke session logger copy", got["manifest"]!["name"]!.GetValue<string>());
        Assert.Single((await Call("scripts.history", new JsonObject { ["id"] = copyId })).AsArray());
        Assert.Equal(["Photos"], Teams(await Call("scripts.get", new JsonObject { ["id"] = id }))); // the first is as it was

        // Nothing links the two: a change to the duplicate leaves the first as it is.
        await Call("scripts.write", new JsonObject { ["id"] = copyId, ["path"] = "lib/pipes.js", ["text"] = "export const pipes = 4;\n" });
        Assert.Contains("= 3", (await Call("scripts.read", new JsonObject { ["id"] = id, ["path"] = "lib/pipes.js" }))["text"]!.GetValue<string>());

        // With a team and a name: enabled on that team in the same step. A second duplicate gets a free name.
        var forOps = (await Call("scripts.duplicate", new JsonObject { ["id"] = id, ["teamId"] = ops, ["name"] = "Ops logger" }))["script"]!;
        Assert.Equal(("Ops logger", "ops-logger", "Ops"), (forOps["name"]!.GetValue<string>(), forOps["key"]!.GetValue<string>(), Teams(forOps).Single()));
        Assert.True(_store.IsScriptMember(forOps["teams"]![0]!["memberId"]!.GetValue<long>()));
        Assert.Equal("Smoke session logger copy 2", (await Call("scripts.duplicate", new JsonObject { ["id"] = id }))["script"]!["name"]!.GetValue<string>());

        // A script that was never saved is duplicated from its working files, and stays unsaved only when they do not check.
        var draft = await Unassigned();
        await Call("scripts.write", new JsonObject { ["id"] = draft, ["path"] = "main.js", ["text"] = "const = 1;\n" });
        var broken = await Call("scripts.duplicate", new JsonObject { ["id"] = draft });
        Assert.False(broken["saved"]!.GetValue<bool>());
        Assert.Equal("main.js", broken["problems"]!.AsArray().Single()!["file"]!.GetValue<string>());

        // A script that names an integration the team lacks is duplicated for it as unsaved working files, and the answer says so.
        var second = await NewScript("Inbox sorter");
        var manifest = ScriptManifest.New("Inbox sorter", "") with { Integrations = ["Support Inbox"] };
        await Call("scripts.write", new JsonObject { ["id"] = second, ["path"] = "script.json", ["text"] = manifest.ToJson() });
        Assert.True((await Call("scripts.save", new JsonObject { ["id"] = second }))["saved"]!.GetValue<bool>());
        var lacking = await Call("scripts.duplicate", new JsonObject { ["id"] = second, ["teamId"] = ops });
        Assert.False(lacking["saved"]!.GetValue<bool>());
        Assert.Equal("Ops has no integration 'Support Inbox'", lacking["problems"]!.AsArray().Single()!["message"]!.GetValue<string>());
        Assert.False(lacking["script"]!["saved"]!.GetValue<bool>());
        // scripts.copy is gone.
        Assert.Equal("unknown_method", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.copy", new JsonObject { ["id"] = id, ["teamId"] = ops }))).Code);
    }

    [Fact]
    public async Task AScriptNoTeamUses_IsEditedCheckedAndSaved_ButNeverRun_UntilItIsEnabledOnATeam()
    {
        var id = await Unassigned();
        var script = await Call("scripts.get", new JsonObject { ["id"] = id });
        Assert.Equal(("draft", false, true), (script["key"]!.GetValue<string>(), script["saved"]!.GetValue<bool>(), script["unsaved"]!.GetValue<bool>()));
        Assert.Empty(Teams(script));
        Assert.Null(script["use"]);
        Assert.DoesNotContain(await _bus.AgentCardsAsync(_team, Ct), c => c.Member.Name == "Draft");
        // It is on the list of all scripts, and on no team's.
        Assert.Single((await Call("scripts.list")).AsArray());
        Assert.Empty((await Call("scripts.list", new JsonObject { ["teamId"] = _team })).AsArray());

        // Edited and saved like any other.
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "import { log } from 'yawble';\nlog('hi');\n" });
        var saved = await Call("scripts.save", new JsonObject { ["id"] = id });
        Assert.True(saved["saved"]!.GetValue<bool>());

        // A run has no sandbox without a team: Run, Debug and the settings are refused with what to do.
        foreach (var method in new[] { "scripts.run", "scripts.debugStart", "scripts.settings" })
        {
            var refused = await Assert.ThrowsAsync<RpcException>(() => Call(method, new JsonObject { ["id"] = id, ["values"] = new JsonObject() }));
            Assert.Equal(("refused", ScriptsRpc.NotEnabledAnywhere("Draft")), (refused.Code, refused.Message));
        }
        Assert.Contains("enable it on a team first", ScriptsRpc.NotEnabledAnywhere("Draft"));
        Assert.Empty(_launcher.Requests);
        Assert.Empty((await Call("scripts.runs", new JsonObject { ["id"] = id })).AsArray());

        // Enabled on a team, it runs there.
        var enabled = await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = _team });
        Assert.Equal(["Photos"], Teams(enabled));
        Assert.True((await Call("scripts.run", new JsonObject { ["id"] = id }))["started"]!.GetValue<bool>());
        await _runner.WhenIdleAsync();
        Assert.Equal(("Photos", "Draft"), (_launcher.Requests.Single().Team, _launcher.Requests.Single().Member));

        // A team that is deleted leaves the script used by no team; its files and versions stay.
        await _bus.DeleteTeamAsync("Photos", Ct);
        var after = await Call("scripts.get", new JsonObject { ["id"] = id });
        Assert.Empty(Teams(after));
        Assert.True(after["saved"]!.GetValue<bool>());
    }

    [Fact]
    public async Task EnablingAScriptOnATeam_MakesItsMemberThere_AndIsRefusedForAnIntegrationTheTeamLacksOrANameItHas()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript("Inbox sorter");
        var manifest = ScriptManifest.New("Inbox sorter", "") with { Integrations = ["Support Inbox", "Billing"] };
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "script.json", ["text"] = manifest.ToJson() });

        // Ops has neither integration: refused with their names, and nothing is made.
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops }));
        Assert.Equal("refused", refused.Code);
        Assert.StartsWith("Ops has no integration 'Support Inbox', 'Billing', which Inbox sorter calls", refused.Message);
        Assert.Null(_store.UseOf(id, ops));
        Assert.DoesNotContain(await _bus.AgentCardsAsync(ops, Ct), c => c.Member.Name == "Inbox sorter");

        // Without them it is enabled: Ops has a member for it, with its own limits.
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "script.json", ["text"] = ScriptManifest.New("Inbox sorter", "").ToJson() });
        var enabled = await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        Assert.Equal(["Ops", "Photos"], Teams(enabled));
        var use = Use(id, ops);
        Assert.Equal(("Ops", "Inboxsorter", 20), (use.Team, use.Member, use.MaxTells));
        Assert.True(_store.IsScriptMember(use.MemberId));
        Assert.Contains(await _bus.AgentCardsAsync(ops, Ct), c => c.Member.Id == use.MemberId);
        Assert.Equal(2, (await Call("scripts.list")).AsArray().Single()!["teams"]!.AsArray().Count);
        Assert.Single((await Call("scripts.list", new JsonObject { ["teamId"] = ops })).AsArray());

        // Twice is refused; so is a team that already has a member of the script's name; so is a team that is not there.
        Assert.Contains("already enabled on Ops", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops }))).Message);
        var qa = await _bus.CreateTeamAsync("QA", ct: Ct);
        await _bus.AddMemberAsync(qa, "Inbox sorter", "claude", Ct);
        await Assert.ThrowsAsync<RpcException>(() => Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = qa }));
        Assert.Null(_store.UseOf(id, qa));
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = 999 }))).Code);

        // Once saved, it is the saved version's script.json that a team must be able to run.
        await Call("scripts.disable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "script.json", ["text"] = (ScriptManifest.New("Inbox sorter", "") with { Integrations = ["Support Inbox"] }).ToJson() });
        Assert.True((await Call("scripts.save", new JsonObject { ["id"] = id }))["saved"]!.GetValue<bool>());
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "script.json", ["text"] = ScriptManifest.New("Inbox sorter", "").ToJson() }); // unsaved: not what runs
        Assert.StartsWith("Ops has no integration 'Support Inbox', which Inbox sorter calls",
            (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops }))).Message);
    }

    [Fact]
    public async Task TwoTeamsRunTheSameScript_EachAsItself_WithItsOwnSettingsAndRuns_AtTheSameTime()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript("Sorter");
        await Call("scripts.save", new JsonObject { ["id"] = id });
        await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops });

        // Setting values and limits are each team's own.
        await Call("scripts.settings", new JsonObject { ["id"] = id, ["teamId"] = _team, ["values"] = new JsonObject { ["folder"] = "photos-in" }, ["maxTells"] = 2 });
        await Call("scripts.settings", new JsonObject { ["id"] = id, ["teamId"] = ops, ["values"] = new JsonObject { ["folder"] = "ops-in" }, ["timeoutMin"] = 9 });
        var forPhotos = (await Call("scripts.get", new JsonObject { ["id"] = id, ["teamId"] = _team }))["use"]!;
        var forOps = (await Call("scripts.get", new JsonObject { ["id"] = id, ["teamId"] = ops }))["use"]!;
        Assert.Equal(("photos-in", 2, null), (forPhotos["settings"]!["folder"]!.GetValue<string>(), forPhotos["maxTells"]!.GetValue<int>(), forPhotos["timeoutMin"]?.GetValue<int>()));
        Assert.Equal(("ops-in", 20, 9), (forOps["settings"]!["folder"]!.GetValue<string>(), forOps["maxTells"]!.GetValue<int>(), forOps["timeoutMin"]?.GetValue<int>()));

        // With two teams a call that means one must say which; scripts.get then gives no use.
        Assert.Null((await Call("scripts.get", new JsonObject { ["id"] = id }))["use"]);
        Assert.Contains("used by more than one team", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.run", new JsonObject { ["id"] = id }))).Message);
        Assert.Contains("not enabled on that team", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.run", new JsonObject { ["id"] = id, ["teamId"] = 999 }))).Message);

        // Both run at once: one run per team's use, each launched as its own team's member.
        var release = new TaskCompletionSource();
        _launcher.Run = async (_, _) =>
        {
            await release.Task;
            return new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []);
        };
        var first = await Call("scripts.run", new JsonObject { ["id"] = id, ["teamId"] = _team });
        var second = await Call("scripts.run", new JsonObject { ["id"] = id, ["teamId"] = ops });
        Assert.True(first["started"]!.GetValue<bool>() && second["started"]!.GetValue<bool>());
        await Wait.UntilAsync(() => { lock (_launcher.Requests) return _launcher.Requests.Count == 2; }, "both runs to launch");
        Assert.Equal(["Ops", "Photos"], _launcher.Requests.Select(r => r.Team).Order());
        var listed = (await Call("scripts.get", new JsonObject { ["id"] = id }))["teams"]!.AsArray();
        Assert.All(listed, t => Assert.True(t!["running"]!.GetValue<bool>()));
        // A second run as the same team is skipped while its run goes.
        Assert.False((await Call("scripts.run", new JsonObject { ["id"] = id, ["teamId"] = ops }))["started"]!.GetValue<bool>());
        release.SetResult();
        await _runner.WhenIdleAsync();

        // Each team has its own runs; the script's list has both, each with the team it ran as.
        var photosRuns = (await Call("scripts.runs", new JsonObject { ["id"] = id, ["teamId"] = _team })).AsArray();
        var opsRuns = (await Call("scripts.runs", new JsonObject { ["id"] = id, ["teamId"] = ops })).AsArray();
        Assert.Equal([first["runId"]!.GetValue<long>()], photosRuns.Select(r => r!["id"]!.GetValue<long>()));
        Assert.Equal(2, opsRuns.Count); // the run and the skipped one
        Assert.All(opsRuns, r => Assert.Equal(("Ops", ops, id), (r!["team"]!.GetValue<string>(), r["teamId"]!.GetValue<long>(), r["scriptId"]!.GetValue<long>())));
        Assert.Equal(3, (await Call("scripts.runs", new JsonObject { ["id"] = id })).AsArray().Count);
        Assert.Equal(2, (await Call("scripts.runs", new JsonObject { ["teamId"] = ops })).AsArray().Count);
    }

    [Fact]
    public async Task DisablingAScriptOnATeam_RemovesThatTeamsMemberTriggersValuesAndRuns_AndNothingOfTheOthers()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript("Sorter");
        await Call("scripts.save", new JsonObject { ["id"] = id });
        await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        var (photos, other) = (Use(id), Use(id, ops));
        foreach (var use in new[] { photos, other })
        {
            _store.SetSettings(use.MemberId, new JsonObject { ["folder"] = use.Team });
            _store.SavedSet(use.Id, "seen", JsonValue.Create(1), test: false);
            _store.EndRun(_store.StartRun(use.Id, "person", null, "c", false, false), ScriptRunStatus.Succeeded, 0, null);
            _store.SetFolderQueue(use.Id, "[]");
            await _bus.SaveTriggerAsync(new TriggerDraft(null, use.MemberId, "Hourly", new Yawble.Core.Triggers.TriggerSchedule(Yawble.Core.Triggers.TriggerKinds.Every, 3600, null, null, null), "run", true, true), Ct);
        }

        // While its run goes on that team it is not disabled.
        var release = new TaskCompletionSource();
        _launcher.Run = async (_, _) =>
        {
            await release.Task;
            return new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []);
        };
        await Call("scripts.run", new JsonObject { ["id"] = id, ["teamId"] = ops });
        Assert.Equal("Sorter is running on Ops; stop it first", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.disable", new JsonObject { ["id"] = id, ["teamId"] = ops }))).Message);
        release.SetResult();
        await _runner.WhenIdleAsync();

        var after = await Call("scripts.disable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        Assert.Equal(["Photos"], Teams(after));
        Assert.Null(_store.UseOf(id, ops));
        Assert.False(_store.IsScriptMember(other.MemberId));
        Assert.DoesNotContain(await _bus.AgentCardsAsync(ops, Ct), c => c.Member.Id == other.MemberId);
        Assert.Empty(await _bus.TriggersAsync(ops, Ct));
        Assert.Empty(_store.Runs(other.Id, 10));
        Assert.Empty(_store.SavedAll(other.Id, false));
        Assert.Null(_store.FolderQueue(other.Id));
        Assert.Empty((await Call("scripts.runs", new JsonObject { ["teamId"] = ops })).AsArray());

        // Photos' use, the script and its saved version are as they were.
        Assert.Single(await _bus.TriggersAsync(_team, Ct));
        Assert.Single(_store.Runs(photos.Id, 10));
        Assert.Single(_store.SavedAll(photos.Id, false));
        Assert.Equal("Photos", _store.Settings(photos.MemberId)["folder"]!.GetValue<string>());
        Assert.NotNull(_store.FolderQueue(photos.Id));
        Assert.True(after["saved"]!.GetValue<bool>());
        Assert.Contains("not enabled on that team", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.disable", new JsonObject { ["id"] = id, ["teamId"] = ops }))).Message);

        // Enabled again, it starts afresh on that team.
        await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        Assert.Empty(_store.Settings(Use(id, ops).MemberId));
        Assert.Empty(_store.Runs(Use(id, ops).Id, 10));
    }

    [Fact]
    public async Task ASaveThatWouldBreakATeam_IsNotMade_UntilThePersonSavesAndDisablesItThere()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript("Inbox sorter");
        var first = (await Call("scripts.save", new JsonObject { ["id"] = id }))["commit"]!.GetValue<string>();
        await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        var opsMember = Use(id, ops).MemberId;

        // The script now names an integration Photos has and Ops does not.
        var manifest = ScriptManifest.New("Inbox sorter", "") with { Integrations = ["Support Inbox"] };
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "script.json", ["text"] = manifest.ToJson() });
        var refused = await Call("scripts.save", new JsonObject { ["id"] = id });
        Assert.False(refused["saved"]!.GetValue<bool>());
        Assert.Empty(refused["problems"]!.AsArray()); // the files themselves are fine
        var broken = refused["breaks"]!.AsArray().Single()!;
        Assert.Equal((ops, "Ops", "Support Inbox"), (broken["teamId"]!.GetValue<long>(), broken["team"]!.GetValue<string>(), broken["integrations"]!.AsArray().Single()!.GetValue<string>()));
        // Nothing was saved and nothing was disabled: both teams still run the version before.
        Assert.Equal(first, _store.Get(id)!.SavedCommit);
        Assert.Equal(["Ops", "Photos"], Teams(await Call("scripts.get", new JsonObject { ["id"] = id })));

        // Files that do not check are refused as before, whatever the person chose for the teams.
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "const = 1;\n" });
        var both = await Call("scripts.save", new JsonObject { ["id"] = id, ["disableBroken"] = true });
        Assert.False(both["saved"]!.GetValue<bool>());
        Assert.Single(both["problems"]!.AsArray());
        Assert.NotNull(_store.UseOf(id, ops));
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "main.js", ["text"] = "import { log } from 'yawble';\nlog('hi');\n" });

        // "Save and disable on those teams": Ops' use goes, then the version is saved. Photos runs the new one.
        var saved = await Call("scripts.save", new JsonObject { ["id"] = id, ["disableBroken"] = true });
        Assert.True(saved["saved"]!.GetValue<bool>());
        Assert.Equal(["Ops"], saved["disabled"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Equal(["Photos"], Teams(saved["script"]!));
        Assert.NotEqual(first, _store.Get(id)!.SavedCommit);
        Assert.Null(_store.UseOf(id, ops));
        Assert.False(_store.IsScriptMember(opsMember));

        // A save that breaks no team says so with an empty list, and a script no team uses has no team to break.
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "notes.md", ["text"] = "x" });
        Assert.Empty((await Call("scripts.save", new JsonObject { ["id"] = id }))["disabled"]!.AsArray());
        var draft = await Unassigned();
        await Call("scripts.write", new JsonObject { ["id"] = draft, ["path"] = "script.json", ["text"] = (ScriptManifest.New("Draft", "") with { Integrations = ["Nowhere"] }).ToJson() });
        Assert.True((await Call("scripts.save", new JsonObject { ["id"] = draft }))["saved"]!.GetValue<bool>());
    }

    [Fact]
    public async Task DeletingAScriptUsedByTeams_NamesThem_AndRemovesEveryUseWithIt()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript("Sorter");
        await Call("scripts.save", new JsonObject { ["id"] = id });
        await Call("scripts.enable", new JsonObject { ["id"] = id, ["teamId"] = ops });
        var members = new[] { Use(id).MemberId, Use(id, ops).MemberId };
        var run = _store.StartRun(Use(id, ops).Id, "person", null, "c", false, false);
        _store.EndRun(run, ScriptRunStatus.Succeeded, 0, null);
        _store.SetBreakpoints(id, "main.js", [1]);

        // A run going on any team stops the delete, and nothing is removed.
        var release = new TaskCompletionSource();
        _launcher.Run = async (_, _) =>
        {
            await release.Task;
            return new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []);
        };
        await Call("scripts.run", new JsonObject { ["id"] = id, ["teamId"] = ops });
        Assert.Equal("Sorter is running on Ops; stop it first", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.delete", new JsonObject { ["id"] = id }))).Message);
        Assert.Equal(2, _store.UsesOf(id).Count);
        release.SetResult();
        await _runner.WhenIdleAsync();

        var deleted = await Call("scripts.delete", new JsonObject { ["id"] = id });
        Assert.Equal(["Ops", "Photos"], deleted["teams"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.Empty((await Call("scripts.list")).AsArray());
        Assert.Empty(_store.AllUses());
        Assert.All(members, m => Assert.False(_store.IsScriptMember(m)));
        Assert.DoesNotContain(await _bus.AgentCardsAsync(ops, Ct), c => members.Contains(c.Member.Id));
        Assert.DoesNotContain(await _bus.AgentCardsAsync(_team, Ct), c => members.Contains(c.Member.Id));
        Assert.Null(_store.Run(run));
        Assert.Empty(_store.Breakpoints(id));
        Assert.False(Directory.Exists(Folder("sorter")));
    }

    [Fact]
    public async Task AScriptExportedAsAFile_IsImportedAsUnsavedWorkingFiles_UnderTheSamePathRules()
    {
        var ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        var id = await NewScript();
        Assert.Contains("no saved version", (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.export", new JsonObject { ["id"] = id }))).Message);
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "lib/pipes.js", ["text"] = "export const pipes = 3;\n" });
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "data.bin", ["text"] = "a\0b" });
        await Call("scripts.save", new JsonObject { ["id"] = id });
        await Call("scripts.write", new JsonObject { ["id"] = id, ["path"] = "unsaved.js", ["text"] = "// not saved\n" });

        var file = (JsonObject)await Call("scripts.export", new JsonObject { ["id"] = id });
        Assert.Equal((ScriptsRpc.FileFormat, "Smoke session logger", "smoke-session-logger.yawble-script.json"),
            (file["yawbleScript"]!.GetValue<int>(), file["name"]!.GetValue<string>(), file["fileName"]!.GetValue<string>()));
        Assert.Equal(["lib/pipes.js", "main.js", "script.json"], file["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        Assert.Equal("export const pipes = 3;\n", file["files"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(["data.bin"], file["skipped"]!.AsArray().Select(f => f!.GetValue<string>()));
        // The export leaves nothing beside the scripts' folders.
        Assert.Equal(["smoke-session-logger"], Directory.EnumerateDirectories(Path.Combine(_db.Dir, "scripts")).Select(Path.GetFileName));

        // Imported from the file's text, as a browser reads it.
        var made = await Call("scripts.import", new JsonObject { ["teamId"] = ops, ["file"] = file.ToJsonString() });
        Assert.Equal(("Ops", "Smoke session logger", "smoke-session-logger-2", false), (Teams(made).Single(), made["name"]!.GetValue<string>(), made["key"]!.GetValue<string>(), made["saved"]!.GetValue<bool>()));
        var got = await Call("scripts.get", new JsonObject { ["id"] = made["id"]!.GetValue<long>() });
        Assert.Equal(["lib", "lib/pipes.js", "main.js", "script.json"], got["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()));
        Assert.True(got["unsaved"]!.GetValue<bool>());
        Assert.Empty((await Call("scripts.history", new JsonObject { ["id"] = made["id"]!.GetValue<long>() })).AsArray());
        Assert.True(_store.IsScriptMember(made["teams"]![0]!["memberId"]!.GetValue<long>()));
        // Without a team the imported script is used by none.
        var loose = (JsonObject)file.DeepClone();
        loose["files"]!.AsArray().Remove(loose["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "script.json"));
        loose["name"] = "Loose logger";
        var unassigned = await Call("scripts.import", new JsonObject { ["file"] = loose });
        Assert.Equal(("Loose logger", 0), (unassigned["name"]!.GetValue<string>(), unassigned["teams"]!.AsArray().Count));

        // A path that leaves the script is refused, and nothing of the import is left behind.
        var outside = (JsonObject)file.DeepClone();
        outside["name"] = "Escaper";
        outside["files"]!.AsArray().Remove(outside["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "script.json"));
        outside["files"]!.AsArray().Add(new JsonObject { ["path"] = "../escaped.js", ["text"] = "x" });
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call("scripts.import", new JsonObject { ["teamId"] = ops, ["file"] = outside }));
        Assert.Contains("not a path inside the script", refused.Message);
        Assert.Single((await Call("scripts.list", new JsonObject { ["teamId"] = ops })).AsArray());
        Assert.False(Directory.Exists(Folder("escaper")));
        Assert.False(File.Exists(Folder("escaped.js")));
        Assert.DoesNotContain(await _bus.AgentCardsAsync(ops, Ct), c => c.Member.Name == "Escaper");

        // What is not a script file is refused in plain words.
        foreach (var (bad, says) in new (JsonNode, string)[]
                 {
                     (JsonValue.Create("not json"), "not JSON"), (new JsonObject { ["name"] = "x" }, "not a script file"),
                     (new JsonObject { ["yawbleScript"] = 1, ["name"] = "x", ["files"] = new JsonArray() }, "holds no files"),
                     (new JsonObject { ["yawbleScript"] = 99, ["name"] = "x", ["files"] = new JsonArray(new JsonObject { ["path"] = "main.js", ["text"] = "" }) }, "newer Yawble"),
                     (new JsonObject { ["yawbleScript"] = 1, ["files"] = new JsonArray(new JsonObject { ["path"] = "main.js", ["text"] = "" }) }, "does not name its script"),
                 })
            Assert.Contains(says, (await Assert.ThrowsAsync<RpcException>(() => Call("scripts.import", new JsonObject { ["teamId"] = ops, ["file"] = bad }))).Message);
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
