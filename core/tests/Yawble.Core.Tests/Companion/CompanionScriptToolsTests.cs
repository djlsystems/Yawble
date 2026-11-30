using System.Text.Json.Nodes;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Scripts;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Companion;

/// <summary>
/// The script tools offered to a paired companion client. Reads at read; working-file changes and Test runs at act, at
/// once; creating a script, saving one, a live run, a trigger turned on and settings at destructive, each a request the
/// window approves (bound to the call's key: files changed since are a new request). See <see cref="ScriptChatRig"/>.
/// </summary>
public sealed class CompanionScriptToolsTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ScriptChatRig _r = null!;
    private CompanionClientStore _clients = null!;
    private AuditLog _audit = null!;
    private CompanionService _service = null!;

    public async ValueTask InitializeAsync()
    {
        _r = await ScriptChatRig.StartAsync();
        _clients = new CompanionClientStore(_r.Db.ConnectionString);
        _audit = new AuditLog(_r.Db.ConnectionString);
        _service = new CompanionService(_r.Bus, new ConciergeStore(_r.Db.ConnectionString), _r.Route, (_, _) => null, _clients, _audit, new AppEvents());
    }

    public async ValueTask DisposeAsync()
    {
        await _service.DisposeAsync();
        await _r.DisposeAsync();
    }

    private CompanionClient Client(CompanionLevel level, string name = "cc") => _clients.Add(name, level, "tester", out _);

    private static JsonObject Of(string script = "Sorter", string team = "Photos") => new() { ["team"] = team, ["script"] = script };

    private static JsonObject With(JsonObject args, string key, JsonNode? value)
    {
        var copy = args.DeepClone().AsObject();
        copy[key] = value;
        return copy;
    }

    private static JsonObject Every(bool? enabled = null)
    {
        var args = Of();
        args["name"] = "Each ten minutes";
        args["schedule"] = new JsonObject { ["kind"] = "every", ["intervalSec"] = 600 };
        if (enabled is { } on) args["enabled"] = on;
        return args;
    }

    private async Task<CompanionResult> Call(CompanionClient c, string tool, JsonObject args) => await _service.CallAsync(c, tool, args.DeepClone().AsObject(), Ct);

    private async Task<string> Ok(CompanionClient c, string tool, JsonObject args)
    {
        var r = await Call(c, tool, args);
        Assert.False(r.IsError, r.Text);
        Assert.Null(r.RequestId);
        return r.Text;
    }

    /// <summary>A call that becomes a request the window decides: nothing ran, and its id is answered.</summary>
    private async Task<(string Id, string Text)> Requested(CompanionClient c, string tool, JsonObject args)
    {
        var r = await Call(c, tool, args);
        Assert.False(r.IsError, r.Text);
        Assert.NotNull(r.RequestId);
        Assert.StartsWith($"NOT DONE: waiting for the person's approval in the Yawble window (request {r.RequestId}): ", r.Text);
        return (r.RequestId!, r.Text);
    }

    private async Task<ActionStatus> Decide(string id, bool approve)
    {
        ActionStatus s;
        using (Actor.Use(Actor.Window)) s = await _service.DecideActionAsync(id, approve, Ct);
        return s.State == ActionState.Running && _service.RunOf(id) is { } run ? await run.WaitAsync(TimeSpan.FromSeconds(60), Ct) : s;
    }

    [Fact]
    public void TheToolsAreOfferedByLevel_WithNoConfirmAndNoTokenWording()
    {
        static HashSet<string> Names(CompanionLevel level) => [.. CompanionTools.Definitions(level).Select(d => d!["name"]!.GetValue<string>())];
        foreach (var name in ScriptChatTools.Reads)
        {
            Assert.Equal(CompanionLevel.Read, CompanionTools.LevelOf(name, Of()));
            Assert.Contains(name, Names(CompanionLevel.Read));
        }
        foreach (var name in ScriptChatTools.Changes)
        {
            Assert.Equal(CompanionLevel.Act, CompanionTools.LevelOf(name, Of()));
            Assert.DoesNotContain(name, Names(CompanionLevel.Read));
            Assert.Contains(name, Names(CompanionLevel.Act));
        }
        foreach (var name in ScriptChatTools.NeedYes)
        {
            Assert.Equal(CompanionLevel.Destructive, CompanionTools.LevelOf(name, Every(enabled: false)));
            Assert.DoesNotContain(name, Names(CompanionLevel.Act));
            Assert.Contains(name, Names(CompanionLevel.Destructive));
        }
        foreach (var def in CompanionTools.Definitions(CompanionLevel.Destructive).OfType<JsonObject>().Where(d => ScriptChatTools.Handles(d["name"]!.GetValue<string>())))
        {
            var text = def.ToJsonString();
            Assert.False(def["inputSchema"]!["properties"]!.AsObject().ContainsKey("confirm"), def["name"] + " offers confirm");
            Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("confirm", text, StringComparison.OrdinalIgnoreCase);
            if (ScriptChatTools.NeedYes.Contains(def["name"]!.GetValue<string>())) Assert.Contains("request_status", def["description"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task AReadClientReads_AnActClientWritesAndTestRuns_AndNeitherSavesCreatesOrRuns()
    {
        var script = await _r.SavedScript();
        var reader = Client(CompanionLevel.Read, "reader");
        Assert.Contains("- Sorter (key sorter):", await Ok(reader, "scripts_list", []));
        Assert.Contains("--- main.js ---", await Ok(reader, "script_get", With(Of(), "files", new JsonArray("main.js"))));
        Assert.Contains("no problems", await Ok(reader, "script_check", Of()));
        Assert.Contains("no runs yet", await Ok(reader, "script_runs", Of()));
        foreach (var tool in ScriptChatTools.Changes)
        {
            var refused = await Call(reader, tool, With(Of(), "files", new JsonObject { ["notes.md"] = "x" }));
            Assert.True(refused.IsError);
            Assert.Contains("needs the act level", refused.Text);
        }

        var actor = Client(CompanionLevel.Act, "actor");
        Assert.StartsWith("ok: wrote notes.md", await Ok(actor, "script_write", With(Of(), "files", new JsonObject { ["notes.md"] = "x" })));
        Assert.Equal("x", _r.Read(script, "notes.md"));
        Assert.Contains("is not a path inside the script", (await Call(actor, "script_write", With(Of(), "files", new JsonObject { ["../x"] = "x" }))).Text);
        Assert.Matches(@"^Sorter: Test run \d+ succeeded\.", await Ok(actor, "script_test_run", Of()));
        var testRun = Assert.Single(_r.Store.Runs(_r.Use(script).Id, 10));
        Assert.Equal((true, "test:program:actor"), (testRun.Test, testRun.StartedBy)); // the run says which program test-ran it
        foreach (var (tool, args) in new[] { ("script_create", new JsonObject { ["team"] = "Photos", ["name"] = "Another" }), ("script_save", Of()), ("script_run", Of()),
                     ("script_trigger_set", Every(enabled: false)), ("script_settings_set", With(Of(), "max_tells", 3)) })
        {
            var refused = await Call(actor, tool, args);
            Assert.True(refused.IsError);
            Assert.Contains("needs the destructive level", refused.Text);
        }
        Assert.Single(_r.Store.List());
        Assert.Equal(script.SavedCommit, _r.Store.Get(script.Id)!.SavedCommit);
        Assert.Single(_r.Store.Runs(_r.Use(script).Id, 10));
        Assert.Empty(await _r.Bus.TriggersAsync(_r.Photos, Ct));
        Assert.Equal(0, _service.PendingCount);
        lock (_r.Calls) Assert.Empty(_r.Calls);
    }

    [Fact]
    public async Task ASave_IsARequest_NothingIsSavedUntilApproved_ThenItIsSavedAsShown_WithWhoApproved()
    {
        var script = await _r.NewScript(main: ScriptChatRig.BadMain);
        var cc = Client(CompanionLevel.Destructive);

        // Files that fail the check are answered at once: there is nothing to approve.
        Assert.StartsWith("not saved. Sorter's working files have 1 problem(s)", await Ok(cc, "script_save", Of()));
        Assert.Equal(0, _service.PendingCount);

        await Ok(cc, "script_write", With(Of(), "files", new JsonObject { ["main.js"] = ScriptChatRig.GoodMain }));
        var (denied, text) = await Requested(cc, "script_save", Of());
        Assert.Contains("Save the working files of the script \"Sorter\" as its saved version. From then on, on team Photos,", text);
        Assert.Equal(1, _service.PendingCount);
        Assert.Null(_r.Store.Get(script.Id)!.SavedCommit);
        Assert.Equal(ActionState.Denied, (await Decide(denied, approve: false)).State);
        Assert.Null(_r.Store.Get(script.Id)!.SavedCommit);
        Assert.Equal(0, _r.Count("scripts.save"));

        var (id, _) = await Requested(cc, "script_save", Of());
        var done = await Decide(id, approve: true);
        Assert.Equal(ActionState.Done, done.State);
        Assert.StartsWith("ok: saved Sorter as version ", done.Result);
        Assert.NotNull(_r.Store.Get(script.Id)!.SavedCommit);
        Assert.Equal([("concierge", $"{Actor.LocalUser} (asked by cc)")], await _r.History(script));
        Assert.StartsWith("nothing to save", await Ok(cc, "script_save", Of()));
    }

    [Fact]
    public async Task ASaveApprovedAfterTheFilesChanged_SavesNothing_AndBecomesANewRequest()
    {
        var script = await _r.SavedScript();
        var cc = Client(CompanionLevel.Destructive);
        await Ok(cc, "script_write", With(Of(), "files", new JsonObject { ["main.js"] = ScriptChatRig.GoodMain + "log('two');\n" }));
        var (id, _) = await Requested(cc, "script_save", Of());

        await Ok(cc, "script_write", With(Of(), "files", new JsonObject { ["main.js"] = ScriptChatRig.GoodMain + "log('three');\n" }));
        var changed = await Decide(id, approve: true);
        Assert.Equal(ActionState.Changed, changed.State);
        Assert.NotNull(changed.NextId);
        Assert.Equal(script.SavedCommit, _r.Store.Get(script.Id)!.SavedCommit);
        Assert.Single(await _r.History(script));

        Assert.Equal(ActionState.Done, (await Decide(changed.NextId!, approve: true)).State);
        Assert.NotEqual(script.SavedCommit, _r.Store.Get(script.Id)!.SavedCommit);
        Assert.Contains("log('three')", _r.Read(script, "main.js"));
    }

    [Fact]
    public async Task Create_ALiveRun_ATriggerTurnedOn_AndSettings_AreRequests_ThatRunOnceApproved()
    {
        var cc = Client(CompanionLevel.Destructive);
        var (create, plan) = await Requested(cc, "script_create", new JsonObject { ["team"] = "Photos", ["name"] = "Sorter", ["files"] = new JsonObject { ["main.js"] = ScriptChatRig.GoodMain } });
        Assert.Contains("Create the script \"Sorter\" and enable it on team Photos", plan);
        Assert.Empty(_r.Store.List());
        Assert.Equal(ActionState.Done, (await Decide(create, approve: true)).State);
        var script = Assert.Single(_r.Store.List());
        Assert.Null(script.SavedCommit);
        Assert.Equal(ScriptChatRig.GoodMain, _r.Read(script, "main.js"));

        // Not saved yet: a live run is refused before anything is asked.
        var unsaved = await Call(cc, "script_run", Of());
        Assert.True(unsaved.IsError);
        Assert.Contains("has no saved version yet", unsaved.Text);
        Assert.Equal(ActionState.Done, (await Decide((await Requested(cc, "script_save", Of())).Id, approve: true)).State);

        var (run, _) = await Requested(cc, "script_run", Of());
        Assert.Equal(0, _r.Launcher.Count);
        var ran = await Decide(run, approve: true);
        Assert.Equal(ActionState.Done, ran.State);
        Assert.Contains("started a live run", ran.Result);
        var row = Assert.Single(_r.Store.Runs(_r.Use(script).Id, 10));
        Assert.Equal((false, false, "program:cc"), (row.Test, row.Working, row.StartedBy));

        var (trigger, _) = await Requested(cc, "script_trigger_set", Every());
        Assert.Empty(await _r.Bus.TriggersAsync(_r.Photos, Ct));
        Assert.Equal(ActionState.Done, (await Decide(trigger, approve: true)).State);
        var saved = Assert.Single(await _r.Bus.TriggersAsync(_r.Photos, Ct));
        Assert.Equal((_r.Use(script).MemberId, true), (saved.MemberId, saved.Enabled));
        // Turning it off runs at once.
        Assert.Contains("off, it does not fire", await Ok(cc, "script_trigger_set", With(Every(enabled: false), "id", saved.Id)));

        var (settings, _) = await Requested(cc, "script_settings_set", With(Of(), "max_tells", 3));
        Assert.Equal(20, _r.Use(script).MaxTells);
        Assert.Equal(ActionState.Done, (await Decide(settings, approve: true)).State);
        Assert.Equal(3, _r.Use(script).MaxTells);
        Assert.Equal(0, _service.PendingCount);
    }
}
