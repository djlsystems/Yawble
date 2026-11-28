using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// The Concierge's script tools through its dispatcher: every tool's class (a read, a change with no yes, a change that
/// needs the person's yes), what each refuses, that nothing happens before the yes, that a turn over the Cloud Link and a
/// review turn only read, and that a save records the Concierge and who said yes. See <see cref="ScriptChatRig"/>.
/// </summary>
public sealed class ScriptChatToolsTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private ScriptChatRig _r = null!;

    public async ValueTask InitializeAsync() => _r = await ScriptChatRig.StartAsync();

    public async ValueTask DisposeAsync() => await _r.DisposeAsync();

    private async Task<string> Ok(string tool, JsonObject args, ConciergeTools? tools = null)
    {
        var (text, isError) = await (tools ?? _r.Tools()).CallToolAsync(tool, args.DeepClone().AsObject(), Ct);
        Assert.False(isError, text);
        return text;
    }

    private async Task<string> Refused(string tool, JsonObject args, ConciergeTools? tools = null)
    {
        var (text, isError) = await (tools ?? _r.Tools()).CallToolAsync(tool, args.DeepClone().AsObject(), Ct);
        Assert.True(isError, text);
        return text;
    }

    private static string Token(string text) => Regex.Match(text, "confirm=\"([0-9a-f]+)\"").Groups[1].Value;

    private static JsonObject With(JsonObject args, string key, JsonNode? value)
    {
        var copy = args.DeepClone().AsObject();
        copy[key] = value;
        return copy;
    }

    /// <summary>The plan in one turn, then the person's yes: the same call with the token in a later turn.</summary>
    private async Task<string> WithYes(string tool, JsonObject args)
    {
        var shown = await Ok(tool, args);
        Assert.StartsWith("NOT DONE", shown);
        return await Ok(tool, With(args, "confirm", Token(shown)));
    }

    private static JsonObject Of(string script = "Sorter", string team = "Photos") => new() { ["team"] = team, ["script"] = script };

    private static JsonObject Every(string name = "Each ten minutes", bool? enabled = null)
    {
        var args = Of();
        args["name"] = name;
        args["schedule"] = new JsonObject { ["kind"] = "every", ["intervalSec"] = 600 };
        if (enabled is { } on) args["enabled"] = on;
        return args;
    }

    // ------------------------------------------------------------------ the list

    [Fact]
    public async Task ToolsList_OffersEveryScriptTool_AndTheListsClassifyThem()
    {
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/list" }.ToJsonString());
        var reply = await _r.Tools().HandleAsync(body, Ct);
        var offered = JsonNode.Parse(reply.Json!)!["result"]!["tools"]!.AsArray().OfType<JsonObject>().ToDictionary(t => t["name"]!.GetValue<string>());

        string[] reads = ["scripts_list", "script_get", "script_runs", "script_run_get", "script_check"];
        string[] changes = ["script_write", "script_test_run"];
        string[] needYes = ["script_create", "script_save", "script_run", "script_trigger_set", "script_settings_set"];
        Assert.Equal(reads, ScriptChatTools.Reads);
        Assert.Equal(changes, ScriptChatTools.Changes);
        Assert.Equal(needYes, ScriptChatTools.NeedYes);
        Assert.Equal([.. reads, .. changes, .. needYes], ScriptChatTools.Names);
        foreach (var name in ScriptChatTools.Names)
        {
            Assert.Contains(name, offered.Keys);
            Assert.Contains(name, ConciergeTools.ToolNames);
            // A yes is a token in a later call: only the tools that need one take it.
            Assert.Equal(needYes.Contains(name), offered[name]["inputSchema"]!["properties"]!.AsObject().ContainsKey("confirm"));
        }
        foreach (var name in reads)
        {
            Assert.DoesNotContain(name, ConciergeTools.Acting);
            Assert.DoesNotContain(name, ConciergeTools.LocalOnly);
            Assert.Equal(ScriptToolClass.Read, ScriptChatTools.ClassOf(name));
        }
        foreach (var name in changes.Concat(needYes))
        {
            Assert.Contains(name, ConciergeTools.Acting);
            Assert.Contains(name, ConciergeTools.LocalOnly);
        }
        Assert.All(changes, n => Assert.Equal(ScriptToolClass.Change, ScriptChatTools.ClassOf(n)));
        Assert.All(needYes, n => Assert.Equal(ScriptToolClass.NeedsYes, ScriptChatTools.ClassOf(n)));
        // No tool deletes a script or answers a Manager's proposal: those are the person's alone.
        Assert.DoesNotContain(offered.Keys, n => n.StartsWith("script", StringComparison.Ordinal) && (n.Contains("delete") || n.Contains("proposal")));
        // The workflow tools stay as they are.
        Assert.Contains("workflow_trigger_set", offered.Keys);
    }

    // ------------------------------------------------------------------ reads

    [Fact]
    public async Task TheReads_ListScripts_ShowOne_ItsRuns_AndCheckIt()
    {
        Assert.Equal("There are no scripts yet.", await Ok("scripts_list", []));
        var saved = await _r.SavedScript();
        await _r.NewScript("Reporter", _r.Ops, ScriptChatRig.BadMain);

        var all = await Ok("scripts_list", []);
        Assert.Contains("- Photos/Sorter: Sorts new photos. Saved (version ", all);
        Assert.Contains("- Ops/Reporter: Sorts new photos. Not saved yet", all);
        Assert.Contains("No runs yet.", all);
        var one = await Ok("scripts_list", new JsonObject { ["team"] = "ops" });
        Assert.DoesNotContain("Sorter", one);
        Assert.Contains("there is no team 'Nowhere'", await Refused("scripts_list", new JsonObject { ["team"] = "Nowhere" }));

        var get = await Ok("script_get", With(Of(), "files", new JsonArray("main.js", "missing.js")));
        Assert.Contains("Photos/Sorter (key sorter, member Sorter)", get);
        Assert.Contains("saved: yes, version " + saved.SavedCommit![..7] + "; the working files are the same", get);
        Assert.Contains("\"main\":\"main.js\"", get);
        Assert.Contains("- main.js (", get);
        Assert.Contains("--- main.js ---\n" + ScriptChatRig.GoodMain, get);
        Assert.Contains("--- missing.js: there is no file missing.js", get);
        Assert.Contains("Photos has no script named 'Nothing'. Its scripts: Sorter.", await Refused("script_get", Of("Nothing")));

        Assert.Equal("ok: Sorter's working files have no problems; they can be saved.", await Ok("script_check", Of()));
        var problems = await Ok("script_check", Of("reporter", "Ops"));
        Assert.Contains("1 problem(s)", problems);
        Assert.Contains("- main.js:1: ", problems);

        Assert.Equal("Photos/Sorter has no runs yet.", await Ok("script_runs", Of()));
        var ran = await Ok("script_test_run", Of());
        var runId = long.Parse(Regex.Match(ran, @"Test run (\d+)").Groups[1].Value);
        Assert.Contains($"- run {runId}: succeeded (a Test run of the working files), started by test", await Ok("script_runs", Of()));
        var run = await Ok("script_run_get", new JsonObject { ["id"] = runId });
        Assert.Contains($"Sorter: Test run {runId} succeeded.", run);
        Assert.Contains("Last lines of its output:\nsorting 3 photos\ndone", run);
        Assert.Contains("there is no script run 9999", await Refused("script_run_get", new JsonObject { ["id"] = 9999 }));
        Assert.Contains($"Last run {runId}: succeeded", await Ok("scripts_list", new JsonObject { ["team"] = "Photos" }));
    }

    [Fact]
    public async Task ScriptGet_CapsTheTextItReturns()
    {
        var script = await _r.NewScript();
        _r.Folders.Write(script.TeamId, script.Key, "big.js", new string('a', 50_000));
        _r.Folders.Write(script.TeamId, script.Key, "more.js", new string('b', 50_000));
        _r.Folders.Write(script.TeamId, script.Key, "last.js", "c");
        var get = await Ok("script_get", With(Of(), "files", new JsonArray("big.js", "more.js", "last.js")));
        Assert.Contains(new string('a', 50_000), get);
        Assert.Contains("--- more.js (the first 10000 of 50000 characters) ---", get);
        Assert.DoesNotContain(new string('b', 10_001), get);
        Assert.Contains("--- last.js: not shown", get);
    }

    [Fact]
    public async Task OverTheCloudLink_AndInAReviewTurn_TheReadsWork_AndEveryChangeIsRefused()
    {
        var script = await _r.SavedScript();
        _r.Folders.Write(script.TeamId, script.Key, "main.js", ScriptChatRig.GoodMain + "// more\n");
        var calls = new (string Tool, JsonObject Args)[]
        {
            ("script_write", With(Of(), "files", new JsonObject { ["notes.md"] = "x" })),
            ("script_test_run", Of()),
            ("script_create", new JsonObject { ["team"] = "Photos", ["name"] = "Another" }),
            ("script_save", Of()),
            ("script_run", Of()),
            ("script_trigger_set", Every()),
            ("script_trigger_set", Every(enabled: false)),
            ("script_settings_set", With(Of(), "max_tells", 3)),
        };
        foreach (var (remote, byPerson, why) in new[] { (true, true, "only for the person at this computer, not over the Cloud Link"), (false, false, "not started by a message from the person") })
        {
            foreach (var read in new[] { ("scripts_list", new JsonObject()), ("script_get", With(Of(), "files", new JsonArray("main.js"))), ("script_runs", Of()), ("script_check", Of()) })
                await Ok(read.Item1, read.Item2, _r.Tools(remote, byPerson));
            foreach (var (tool, args) in calls)
            {
                var refused = await Refused(tool, args, _r.Tools(remote, byPerson));
                Assert.Contains(why, refused);
                Assert.DoesNotContain("confirm=", refused);
            }
        }
        // Nothing was written, made, saved, run or scheduled, and no call reached the app's methods.
        Assert.DoesNotContain(_r.Folders.Files(script.TeamId, script.Key), f => f.Path == "notes.md");
        Assert.Single(_r.Store.List());
        Assert.Equal(script.SavedCommit, _r.Store.Get(script.Id)!.SavedCommit);
        Assert.True(await _r.Folders.HasUnsavedAsync(script.TeamId, script.Key, Ct));
        Assert.Equal(0, _r.Launcher.Count);
        Assert.Empty(_r.Store.Runs(script.Id, 10));
        Assert.Empty(await _r.Bus.TriggersAsync(_r.Photos, Ct));
        Assert.Equal(20, _r.Store.Get(script.Id)!.MaxTells);
        lock (_r.Calls) Assert.Empty(_r.Calls);
    }

    // ------------------------------------------------------------------ changes with no yes

    [Fact]
    public async Task ScriptWrite_ChangesTheWorkingFilesAtOnce_ByThePathRules_AndLeavesTheSavedVersion()
    {
        var script = await _r.SavedScript();
        var wrote = await Ok("script_write", With(With(Of(), "files", new JsonObject { ["lib/pipes.js"] = "export const n = 1;\n", ["notes.md"] = "x" }), "delete", new JsonArray("notes.md")));
        Assert.StartsWith("ok: wrote lib/pipes.js, wrote notes.md, deleted notes.md in the working files of Photos/Sorter.", wrote);
        Assert.Contains("Its saved version is unchanged", wrote);
        Assert.Equal("export const n = 1;\n", _r.Read(script, "lib/pipes.js"));
        Assert.DoesNotContain(_r.Folders.Files(script.TeamId, script.Key), f => f.Path == "notes.md");
        Assert.Equal(script.SavedCommit, _r.Store.Get(script.Id)!.SavedCommit);
        Assert.True(await _r.Folders.HasUnsavedAsync(script.TeamId, script.Key, Ct));
        Assert.Single(await _r.History(script));

        foreach (var path in new[] { "../outside.js", ".git/config", "C:/x.js", "a\\b.js", "/etc/x" })
        {
            var refused = await Refused("script_write", With(Of(), "files", new JsonObject { [path] = "x" }));
            Assert.Contains("is not a path inside the script", refused);
            Assert.Contains("Nothing was changed.", refused);
        }
        Assert.Contains("is not a path inside the script", await Refused("script_write", With(Of(), "delete", new JsonArray("../../scripts"))));
        Assert.Contains("give 'files'", await Refused("script_write", Of()));
        Assert.Contains("the file main.js needs its text", await Refused("script_write", With(Of(), "files", new JsonObject { ["main.js"] = 5 })));
        Assert.False(File.Exists(Path.Combine(_r.Db.Dir, "scripts", "outside.js")));
        // It asks no yes and calls none of the person's own methods.
        lock (_r.Calls) Assert.Empty(_r.Calls);
    }

    [Fact]
    public async Task ScriptTestRun_RunsTheWorkingFilesAsATest_WithItsInput_AndAnswersTheOutcome()
    {
        var script = await _r.NewScript(); // never saved: a Test run needs no saved version
        var args = Of();
        args["input"] = new JsonObject { ["kind"] = "folder", ["added"] = new JsonArray("a.jpg") };
        args["settings"] = new JsonObject { ["threshold"] = 0.6 };
        args["tell_replies"] = new JsonObject { ["Dev"] = "fine" };
        var ran = await Ok("script_test_run", args);

        Assert.Matches(@"^Sorter: Test run \d+ succeeded\. Tells, host tasks and changing integration calls were simulated\.", ran);
        Assert.Contains("Last lines of its output:\nsorting 3 photos\ndone", ran);
        var run = Assert.Single(_r.Store.Runs(script.Id, 10));
        Assert.Equal((true, true, "test", "folder"), (run.Test, run.Working, run.StartedBy, run.Input!["kind"]!.GetValue<string>()));
        Assert.Equal(1, _r.Launcher.Count);
        Assert.Null(_r.Store.Get(script.Id)!.SavedCommit);

        Assert.Contains("Photos has no script named 'Nothing'", await Refused("script_test_run", Of("Nothing")));
    }

    [Fact]
    public async Task ARunStillGoingAfterTheWait_IsSaidSo_WithHowToReadIt_AndASecondStartIsRefused()
    {
        var script = await _r.NewScript();
        _r.Bus.ScriptServices = _r.Bus.ScriptServices! with { RunWait = TimeSpan.FromMilliseconds(300) };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _r.Launcher.Run = async (_, _) =>
        {
            await release.Task;
            return ScriptChatRig.FakeLauncher.Completed;
        };
        try
        {
            var going = await Ok("script_test_run", Of());
            var id = Assert.Single(_r.Store.Runs(script.Id, 10)).Id;
            Assert.StartsWith($"Sorter: Test run {id} is still going after the wait. Read it later with script_run_get (id {id}); do not start it again.", going);
            Assert.Contains("is still going. Read it later", await Ok("script_run_get", new JsonObject { ["id"] = id }));
            Assert.Contains("Running now.", await Ok("scripts_list", []));
            Assert.Contains("Sorter is running now", await Refused("script_test_run", Of()));
        }
        finally { release.SetResult(); }
        await _r.Runner.WhenIdleAsync();
        Assert.Contains("succeeded", await Ok("script_run_get", new JsonObject { ["id"] = _r.Store.Runs(script.Id, 10).Last().Id }));
    }

    // ------------------------------------------------------------------ changes that need the person's yes

    [Fact]
    public async Task ScriptCreate_ShowsThePlan_MakesNothingBeforeTheYes_ThenMakesItUnsaved_ThroughTheWindowsOwnCreate()
    {
        var args = new JsonObject
        {
            ["team"] = "photos", ["name"] = "Smoke logger", ["description"] = "Logs sessions.",
            ["files"] = new JsonObject { ["main.js"] = ScriptChatRig.GoodMain, ["lib/a.js"] = "export const a = 1;\n", ["../escape.js"] = "x" },
        };
        var tools = _r.Tools();
        var shown = await Ok("script_create", args, tools);
        Assert.StartsWith("NOT DONE", shown);
        Assert.Contains("Create the script \"Smoke logger\" on team Photos: a new script member of that team, with unsaved working files", shown);
        Assert.Contains("lib/a.js (20 characters)", shown);
        Assert.Contains("Nothing runs it until it is saved", shown);
        Assert.Empty(_r.Store.List());
        Assert.Equal(0, _r.Count("scripts.create"));

        // The yes is the person's next message: the same turn cannot give it, and a made-up token gives only the plan again.
        var token = Token(shown);
        Assert.Contains("the person has not said yes yet", await Refused("script_create", With(args, "confirm", token), tools));
        Assert.StartsWith("NOT DONE", await Ok("script_create", With(args, "confirm", "0123456789abcdef")));
        Assert.Empty(_r.Store.List());

        var made = await Ok("script_create", With(args, "confirm", token));
        Assert.StartsWith("ok: created the script \"Smoke logger\" on team Photos with unsaved working files (lib/a.js, main.js, script.json).", made);
        Assert.Contains("Not written: ../escape.js: '../escape.js' is not a path inside the script.", made);
        Assert.Contains("Tell the person it is on the Scripts page.", made);
        var script = Assert.Single(_r.Store.List());
        Assert.Equal(("Smoke logger", "smoke-logger", "Logs sessions.", _r.Photos, null), (script.Name, script.Key, script.Description, script.TeamId, script.SavedCommit));
        Assert.True(_r.Store.IsScriptMember(script.MemberId));
        Assert.Equal(ScriptChatRig.GoodMain, _r.Read(script, "main.js"));
        Assert.Equal("Smoke logger", ScriptManifest.Parse(_r.Read(script, "script.json")).Name);
        Assert.True(await _r.Folders.HasUnsavedAsync(script.TeamId, script.Key, Ct));
        Assert.Empty(await _r.History(script));
        Assert.Equal(0, _r.Launcher.Count);
        // One create, made as the Concierge carrying the person's yes.
        (string Method, JsonObject Params, Actor? Actor) create;
        lock (_r.Calls) create = Assert.Single(_r.Calls, c => c.Method == "scripts.create");
        Assert.Equal((Actor.Concierge, Actor.LocalUser), (create.Actor!.Via, create.Actor.ApprovedBy));

        // Refused before any yes is asked: a name the team uses, a team that is not there, a name too long.
        Assert.Contains("Photos already has a script named smoke LOGGER", await Refused("script_create", With(args, "name", "smoke LOGGER")));
        Assert.Contains("Photos already has a member named Dev", await Refused("script_create", With(args, "name", "Dev")));
        Assert.Contains("there is no team 'Nowhere'", await Refused("script_create", With(args, "team", "Nowhere")));
        Assert.Contains("at most 80 characters", await Refused("script_create", With(args, "name", new string('n', 81))));
        Assert.Contains("'name' is required", await Refused("script_create", new JsonObject { ["team"] = "Photos" }));
        Assert.Single(_r.Store.List());
    }

    [Fact]
    public async Task AToolThatNeedsAYes_IsRefusedInAChatThatCannotTakeOne()
    {
        await _r.NewScript();
        var refused = await Refused("script_save", Of(), _r.Tools(withActions: false));
        Assert.Contains("script_save needs the person's yes, and this chat cannot take one", refused);
        Assert.Null(_r.Store.List().Single().SavedCommit);
    }

    [Fact]
    public async Task ScriptSave_AnswersTheProblemsWithoutAsking_ThenSavesOnlyAfterTheYes_AsTheConcierge()
    {
        var script = await _r.NewScript(main: ScriptChatRig.BadMain);
        var bad = await Ok("script_save", Of());
        Assert.StartsWith("not saved. Sorter's working files have 1 problem(s)", bad);
        Assert.Contains("- main.js:1: ", bad);
        Assert.DoesNotContain("confirm=", bad);

        await Ok("script_write", With(Of(), "files", new JsonObject { ["main.js"] = ScriptChatRig.GoodMain }));
        var shown = await Ok("script_save", Of());
        Assert.StartsWith("NOT DONE", shown);
        Assert.Contains("Save the working files of the script \"Sorter\" of team Photos as its saved version", shown);
        Assert.Contains("main.js (", shown);
        Assert.Contains("It has no saved version yet: this is its first.", shown);
        Assert.Null(_r.Store.Get(script.Id)!.SavedCommit);
        Assert.Empty(await _r.History(script));
        Assert.Equal(0, _r.Count("scripts.save"));

        var saved = await Ok("script_save", With(Of(), "confirm", Token(shown)));
        Assert.StartsWith("ok: saved Photos/Sorter as version ", saved);
        var now = _r.Store.Get(script.Id)!;
        Assert.NotNull(now.SavedCommit);
        Assert.False(await _r.Folders.HasUnsavedAsync(script.TeamId, script.Key, Ct));
        // The version says who saved it and from where: the Concierge, with the person who said yes.
        Assert.Equal([("concierge", Actor.LocalUser)], await _r.History(script));
        Assert.Contains("concierge", ScriptSaver.Kinds);

        Assert.StartsWith("nothing to save: the working files of Photos/Sorter are its saved version", await Ok("script_save", Of()));
        Assert.Single(await _r.History(script));
    }

    [Fact]
    public async Task AYesToASave_HoldsOnlyForTheFilesThatWereShown()
    {
        var script = await _r.SavedScript();
        await Ok("script_write", With(Of(), "files", new JsonObject { ["main.js"] = ScriptChatRig.GoodMain + "log('two');\n" }));
        var shown = await Ok("script_save", Of());
        Assert.Contains("It replaces the saved version " + script.SavedCommit![..7], shown);

        // The files change after the plan was shown: the earlier yes does not save them.
        await Ok("script_write", With(Of(), "files", new JsonObject { ["main.js"] = ScriptChatRig.GoodMain + "log('three');\n" }));
        var again = await Ok("script_save", With(Of(), "confirm", Token(shown)));
        Assert.StartsWith("NOT DONE. THE LIST CHANGED", again);
        Assert.Equal(script.SavedCommit, _r.Store.Get(script.Id)!.SavedCommit);
        Assert.Single(await _r.History(script));

        Assert.StartsWith("ok: saved", await Ok("script_save", With(Of(), "confirm", Token(again))));
        Assert.Equal([("concierge", Actor.LocalUser), ("person", Actor.LocalUser)], await _r.History(script));
    }

    [Fact]
    public async Task ScriptRun_RunsTheSavedVersionLive_OnlyAfterTheYes()
    {
        var unsaved = await _r.NewScript("Draft");
        Assert.Contains("Draft has no saved version yet", await Refused("script_run", Of("Draft")));
        Assert.Empty(_r.Store.Runs(unsaved.Id, 10));

        var script = await _r.SavedScript();
        var args = With(Of(), "input", new JsonObject { ["album"] = "Trip" });
        var shown = await Ok("script_run", args);
        Assert.StartsWith("NOT DONE", shown);
        Assert.Contains("Run the script \"Sorter\" of team Photos now, LIVE: its saved version " + script.SavedCommit![..7], shown);
        Assert.Contains("Input: {\"album\":\"Trip\"}", shown);
        Assert.Equal(0, _r.Launcher.Count);
        Assert.Empty(_r.Store.Runs(script.Id, 10));

        var ran = await Ok("script_run", With(args, "confirm", Token(shown)));
        Assert.Matches(@"^ok: started a live run\. Sorter: run \d+ succeeded\.", ran);
        Assert.DoesNotContain("simulated", ran);
        var run = Assert.Single(_r.Store.Runs(script.Id, 10));
        Assert.Equal((false, false, "concierge", script.SavedCommit, "Trip"), (run.Test, run.Working, run.StartedBy, run.Commit, run.Input!["input"]!["album"]!.GetValue<string>()));
        Assert.Equal(1, _r.Launcher.Count);

        // Another input is another plan: the first yes does not run it.
        var other = await Ok("script_run", With(With(args, "input", new JsonObject { ["album"] = "Other" }), "confirm", Token(shown)));
        Assert.StartsWith("NOT DONE", other);
        Assert.Equal(1, _r.Launcher.Count);
    }

    [Fact]
    public async Task ScriptTriggerSet_TurnsATriggerOnOnlyAfterTheYes_AimedAtTheScriptsMember_AndOffWithout()
    {
        var script = await _r.SavedScript();
        var shown = await Ok("script_trigger_set", Every());
        Assert.StartsWith("NOT DONE", shown);
        Assert.Contains("Turn on the trigger \"Each ten minutes\" of the script \"Sorter\" of team Photos (a new trigger): it fires every 10 minutes.", shown);
        Assert.Contains("Each fire runs the script's saved version (now " + script.SavedCommit![..7], shown);
        Assert.Empty(await _r.Bus.TriggersAsync(_r.Photos, Ct));
        Assert.Equal(0, _r.Count("triggers.save"));

        var saved = await Ok("script_trigger_set", With(Every(), "confirm", Token(shown)));
        Assert.Matches("^ok: saved trigger \\d+ \"Each ten minutes\" of the script Photos/Sorter: on, it fires every 10 minutes\\.", saved);
        var trigger = Assert.Single(await _r.Bus.TriggersAsync(_r.Photos, Ct));
        Assert.Equal((script.MemberId, true, "every", 600, ""), (trigger.MemberId, trigger.Enabled, trigger.Schedule.Kind, trigger.Schedule.IntervalSec ?? 0, trigger.Instruction));

        // Turning it off needs no yes; turning it on again does.
        var off = await Ok("script_trigger_set", With(Every(enabled: false), "id", trigger.Id));
        Assert.Contains("off, it does not fire until it is turned on", off);
        Assert.False(Assert.Single(await _r.Bus.TriggersAsync(_r.Photos, Ct)).Enabled);
        Assert.StartsWith("NOT DONE", await Ok("script_trigger_set", With(Every(), "id", trigger.Id)));
        Assert.False(Assert.Single(await _r.Bus.TriggersAsync(_r.Photos, Ct)).Enabled);

        // Refused, with nothing saved: another script's trigger, a schedule field that is not one, no schedule.
        var other = await _r.NewScript("Other");
        Assert.Contains($"trigger {trigger.Id} is not one of Photos/Other's triggers", await Refused("script_trigger_set", With(With(Every(), "script", "Other"), "id", trigger.Id)));
        Assert.Contains("'schedule' has no field 'hourly'", await Refused("script_trigger_set", With(Every(), "schedule", new JsonObject { ["kind"] = "every", ["hourly"] = true })));
        Assert.Contains("'schedule' is required", await Refused("script_trigger_set", With(Of(), "name", "x")));
        Assert.Single(await _r.Bus.TriggersAsync(_r.Photos, Ct));
        Assert.Null(other.SavedCommit);
    }

    [Fact]
    public async Task ScriptSettingsSet_ChangesValuesTimeoutAndTells_OnlyAfterTheYes()
    {
        var script = await _r.NewScript();
        var args = Of();
        args["values"] = new JsonObject { ["threshold"] = 0.6 };
        args["timeout_min"] = 30;
        args["max_tells"] = 5;
        var shown = await Ok("script_settings_set", args);
        Assert.StartsWith("NOT DONE", shown);
        Assert.Contains("Change the settings of the script \"Sorter\" of team Photos", shown);
        Assert.Contains("Setting values: {\"threshold\":0.6} (now {})", shown);
        Assert.Contains("Timeout: 30 minutes (now none)", shown);
        Assert.Contains("Most tells per run: 5 (now 20)", shown);
        Assert.Equal((null, 20), (_r.Store.Get(script.Id)!.TimeoutMin, _r.Store.Get(script.Id)!.MaxTells));
        Assert.Equal(0, _r.Count("scripts.settings"));

        var done = await Ok("script_settings_set", With(args, "confirm", Token(shown)));
        Assert.Contains("timeout 30 minutes; most tells per run 5", done);
        Assert.Equal((30, 5), (_r.Store.Get(script.Id)!.TimeoutMin, _r.Store.Get(script.Id)!.MaxTells));
        Assert.Equal(0.6, _r.Store.Settings(script.MemberId)["threshold"]!.GetValue<double>());

        // 0 takes the timeout away; only what is given changes.
        await WithYes("script_settings_set", With(Of(), "timeout_min", 0));
        Assert.Equal((null, 5), (_r.Store.Get(script.Id)!.TimeoutMin, _r.Store.Get(script.Id)!.MaxTells));
        Assert.Contains("give 'values', 'timeout_min' or 'max_tells'", await Refused("script_settings_set", Of()));
    }

    // ------------------------------------------------------------------ the window's calls

    [Fact]
    public async Task TheWindowsCalls_LetTheConciergeThrough_OnlyWithThePersonsYes_AndOnlyForWhatItsToolsDo()
    {
        var script = await _r.NewScript();
        Assert.Equal(["scripts.create", "scripts.save", "scripts.settings"], ScriptsRpc.WithThePersonsYes);
        var p = new JsonObject { ["id"] = script.Id, ["teamId"] = _r.Photos, ["name"] = "x", ["path"] = "main.js", ["text"] = "x", ["runId"] = 1, ["commit"] = "abcdef1", ["answer"] = "later" };

        // Without a yes, the Concierge and a paired program change nothing through the window's calls.
        foreach (var actor in new[] { new Actor(Actor.Concierge, Actor.LocalUser), Actor.ExternalClient("cc") })
        {
            using var acting = Actor.Use(actor);
            foreach (var method in ScriptsRpc.Changes)
                Assert.Equal("a script is changed, saved and run by the person, on the Scripts page",
                    (await Assert.ThrowsAsync<RpcException>(() => _r.Rpc.DispatchAsync(method, p.DeepClone().AsObject(), Ct))).Message);
        }
        // With one, only the calls their tools make pass: a delete, a run, a restore and a proposal's answer stay the person's.
        foreach (var actor in new[] { new Actor(Actor.Concierge, Actor.LocalUser) { ApprovedBy = "dana" }, Actor.ExternalClient("cc") with { ApprovedBy = "dana" } })
        {
            using var acting = Actor.Use(actor);
            foreach (var method in ScriptsRpc.Changes.Except(ScriptsRpc.WithThePersonsYes))
                Assert.Equal("a script is changed, saved and run by the person, on the Scripts page",
                    (await Assert.ThrowsAsync<RpcException>(() => _r.Rpc.DispatchAsync(method, p.DeepClone().AsObject(), Ct))).Message);
        }
        // An agent or a trigger is refused whatever it carries.
        using (Actor.Use(new Actor(Actor.Agent, "Photos/Dev") { ApprovedBy = "dana" }))
            await Assert.ThrowsAsync<RpcException>(() => _r.Rpc.DispatchAsync("scripts.save", new JsonObject { ["id"] = script.Id }, Ct));
        Assert.Single(_r.Store.List());
        Assert.Null(_r.Store.Get(script.Id)!.SavedCommit);

        using (Actor.Use(Actor.ExternalClient("cc") with { ApprovedBy = "dana" }))
            Assert.True((await _r.Rpc.DispatchAsync("scripts.save", new JsonObject { ["id"] = script.Id }, Ct))!["saved"]!.GetValue<bool>());
        Assert.Equal([("concierge", "dana (asked by cc)")], await _r.History(script));
    }
}
