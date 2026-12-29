using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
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
/// teams.delete with deleteScripts, through the dispatcher the window uses: only the scripts the person picked go, and
/// only those the team used and no other team does when the team is deleted; what stays is named with why; who may ask
/// for it; what is refused before anything is deleted; the audit row. A temporary database, a real bus and scripts over
/// a local git, fake launchers: no agent, no Node.js, no sandbox.
/// </summary>
public sealed class TeamDeleteScriptsTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly Launcher _launcher = new();
    private readonly RunRegistry _registry = new();
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptRunner _runner = null!;
    private ScriptsRpc _scripts = null!;
    private AuditLog _audit = null!;
    private RpcDispatcher _rpc = null!;
    private long _photos, _ops;

    /// <summary>What a script's own Concierge does in its turn.</summary>
    private Func<Task> _turn = () => Task.CompletedTask;
    /// <summary>Whether a team has an integration a script names; a test puts what happens meanwhile here.</summary>
    private Func<bool> _hasIntegration = () => true;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _photos = await _bus.CreateTeamAsync("Photos", ct: Ct);
        _ops = await _bus.CreateTeamAsync("Ops", ct: Ct);
        _store = new ScriptStore(_db.ConnectionString);
        ScriptTestKit.OffsetUseIds(_db);
        var events = new AppEvents();
        var folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = new ScriptRunner(_store, folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _scripts = new ScriptsRpc(_bus, _store, folders, _runner, events, (_, _) => _hasIntegration())
        {
            Code = new ScriptCodeConcierge(_store, new ScriptCodeStore(_db.ConnectionString), folders, async (_, _) =>
                {
                    await _turn();
                    return new LaunchOutcome("r-code", RunEnd.Completed, null, null, []);
                }, _registry, events, member => Path.Combine(_db.Dir, "teams", ConciergeService.Team, "members", member),
                _ => Task.FromResult("claude"), () => "# The scripts skill"),
        };
        var terminals = new TerminalHub(events);
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(Path.Combine(_db.Dir, "data"), Path.Combine(_db.Dir, "install"), Path.Combine(_db.Dir, "home")),
            new FakeModelCredentials(), new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384) { Scripts = _scripts };
        _audit = new AuditLog(_db.ConnectionString);
        _rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui, audit: _audit);
    }

    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<JsonNode> Call(string method, JsonObject p, Actor? actor = null) => (await _rpc.DispatchAsAsync(actor ?? Actor.Window, method, p, Ct))!;

    private Task<JsonNode> Delete(JsonNode? scripts, Actor? actor = null, string confirm = "Photos") =>
        Call("teams.delete", new JsonObject { ["teamId"] = _photos, ["confirm"] = confirm, ["deleteScripts"] = scripts }, actor);

    /// <summary>A script made at the window: enabled on Photos, or used by no team.</summary>
    private async Task<ScriptRow> NewScript(string name, bool enabled = true)
    {
        var p = new JsonObject { ["name"] = name };
        if (enabled) p["teamId"] = _photos;
        return _store.Get((await Call("scripts.create", p))["id"]!.GetValue<long>())!;
    }

    private Task Enable(ScriptRow s, long team) => Call("scripts.enable", new JsonObject { ["id"] = s.Id, ["teamId"] = team });

    private string Folder(ScriptRow s) => Path.Combine(_db.Dir, "scripts", s.Key);

    private async Task<bool> PhotosIsThere() => (await _bus.TeamsAsync(Ct)).Any(t => t.Name == "Photos");

    private static string[] Deleted(JsonNode answer) => [.. answer["scriptsDeleted"]!.AsArray().Select(n => n!.GetValue<string>())];

    private static (string Name, string Why)[] Kept(JsonNode answer) =>
        [.. answer["scriptsKept"]!.AsArray().Select(k => (k!["name"]!.GetValue<string>(), k["why"]!.GetValue<string>()))];

    private void AssertStays(params ScriptRow[] scripts) => Assert.All(scripts, s =>
    {
        Assert.NotNull(_store.Get(s.Id));
        Assert.True(File.Exists(Path.Combine(Folder(s), "main.js")));
    });

    [Fact]
    public async Task APickedScriptGoesWithItsTeam_WithItsFilesVersionsAndChat_AndOneNotPickedStays()
    {
        var sorter = await NewScript("Sorter");
        var other = await NewScript("Mail filer");
        await Call("scripts.save", new JsonObject { ["id"] = sorter.Id });
        _store.SetBreakpoints(sorter.Id, "main.js", [1]);
        var chat = new ScriptCodeStore(_db.ConnectionString);
        chat.AddUser(sorter.Id, "skip the small ones");

        var answer = await Delete(new JsonArray(sorter.Id, sorter.Id));
        Assert.Equal("Photos", answer["deleted"]!.GetValue<string>());
        Assert.Empty(answer["left"]!.AsArray());
        Assert.Equal(["Sorter"], Deleted(answer));
        Assert.Empty(Kept(answer));
        Assert.False(await PhotosIsThere());
        Assert.Null(_store.Get(sorter.Id));
        Assert.Empty(_store.Breakpoints(sorter.Id));
        Assert.Empty(chat.Messages(sorter.Id));
        Assert.False(Directory.Exists(Folder(sorter)));
        AssertStays(other);
        Assert.Empty(_store.UsesOf(other.Id)); // Unassigned now
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task WithoutPickedScripts_EveryScriptStays_AndBothListsAreThereAndEmpty(string? given)
    {
        var sorter = await NewScript("Sorter");
        var p = new JsonObject { ["teamId"] = _photos, ["confirm"] = "Photos" };
        if (given is not null) p["deleteScripts"] = JsonNode.Parse(given);
        var answer = await Call("teams.delete", p);
        Assert.Empty(Deleted(answer));
        Assert.Empty(Kept(answer));
        Assert.False(await PhotosIsThere());
        AssertStays(sorter);
        Assert.Equal("done", _audit.Recent().Single(r => r.Method == "teams.delete").Outcome);
    }

    [Fact]
    public async Task AScriptEnabledOnAnotherTeamMeanwhile_Stays_AndTheAnswerNamesThatTeam()
    {
        var sorter = await NewScript("Sorter");
        await Enable(sorter, _ops); // after the person ticked it
        var answer = await Delete(new JsonArray(sorter.Id));
        Assert.Empty(Deleted(answer));
        Assert.Equal([("Sorter", "it is enabled on Ops")], Kept(answer));
        Assert.False(await PhotosIsThere());
        AssertStays(sorter);
        Assert.Equal("Ops", _store.UsesOf(sorter.Id).Single().Team);
        Assert.Equal("done", _audit.Recent().Single(r => r.Method == "teams.delete").Outcome); // nothing says a script was deleted
    }

    [Fact]
    public async Task AScriptTheTeamDidNotUse_AndAnIdOfNoScript_DeleteNothing()
    {
        var draft = await NewScript("Draft", enabled: false);
        var opsOnly = await NewScript("Ops only", enabled: false);
        await Enable(opsOnly, _ops);
        var answer = await Delete(new JsonArray(draft.Id, opsOnly.Id, 987_654));
        Assert.Empty(Deleted(answer));
        Assert.Equal([("Draft", "the deleted team did not use it"), ("Ops only", "the deleted team did not use it")], Kept(answer));
        AssertStays(draft, opsOnly);
        Assert.Single(_store.UsesOf(opsOnly.Id));
    }

    [Fact]
    public async Task TheRowGoesOnlyWhileNoTeamUsesIt_InOneStatement()
    {
        var sorter = await NewScript("Sorter");
        Assert.False(_store.DeleteUnused(sorter.Id));
        Assert.Single(_store.UsesOf(sorter.Id)); // the use is not taken with it
        await Call("scripts.disable", new JsonObject { ["id"] = sorter.Id, ["teamId"] = _photos });
        Assert.True(_store.DeleteUnused(sorter.Id));
        Assert.Null(_store.Get(sorter.Id));
        Assert.False(_store.DeleteUnused(sorter.Id));
    }

    [Fact]
    public async Task EnablingAScriptThatIsDeletedMeanwhile_IsRefused_AndLeavesNoMemberBehind()
    {
        var draft = await NewScript("Draft", enabled: false);
        await Call("scripts.write", new JsonObject
        {
            ["id"] = draft.Id, ["path"] = ScriptManifest.File, ["text"] = (ScriptManifest.New("Draft", "") with { Integrations = ["Support Inbox"] }).ToJson(),
        });
        var before = (await _bus.AgentCardsAsync(_ops, Ct)).Select(c => c.Member.Name).ToList();
        // The script was read and is deleted before its use is recorded.
        _hasIntegration = () =>
        {
            Assert.True(_store.DeleteUnused(draft.Id));
            return true;
        };
        var refused = await Assert.ThrowsAsync<RpcException>(() => Enable(draft, _ops));
        Assert.Equal(("refused", "Draft was deleted meanwhile. Nothing was changed."), (refused.Code, refused.Message));
        Assert.Equal(before, (await _bus.AgentCardsAsync(_ops, Ct)).Select(c => c.Member.Name));
        Assert.Empty(_store.AllUses());
    }

    [Fact]
    public async Task ARefusedTeamDelete_DeletesNoScript()
    {
        var sorter = await NewScript("Sorter");
        Assert.Equal("not_confirmed", (await Assert.ThrowsAsync<RpcException>(() => Delete(new JsonArray(sorter.Id), confirm: "Photo"))).Code);

        await _bus.AddMemberAsync("Photos", "Ada", ct: Ct);
        await _bus.PersonTellAsync("Photos", "Ada", "sort them", ct: Ct); // the bus is not started: the instruction waits
        Assert.Equal("not_quiet", (await Assert.ThrowsAsync<RpcException>(() => Delete(new JsonArray(sorter.Id)))).Code);
        Assert.True(await PhotosIsThere());
        AssertStays(sorter);
        Assert.Single(_store.UsesOf(sorter.Id));
    }

    [Theory]
    [InlineData("7")]
    [InlineData("\"7\"")]
    [InlineData("true")]
    [InlineData("{\"id\":7}")]
    [InlineData("[\"7\"]")]
    [InlineData("[1.5]")]
    [InlineData("[null]")]
    [InlineData("[[7]]")]
    public async Task AnythingButAListOfIds_IsRefusedBeforeAnythingIsDeleted(string given)
    {
        var sorter = await NewScript("Sorter");
        Assert.Equal("invalid_params", (await Assert.ThrowsAsync<RpcException>(() => Delete(JsonNode.Parse(given)))).Code);
        // One bad entry refuses the whole call, the good ones too.
        Assert.Equal("invalid_params", (await Assert.ThrowsAsync<RpcException>(() => Delete(new JsonArray(sorter.Id, "x")))).Code);
        Assert.True(await PhotosIsThere());
        AssertStays(sorter);
    }

    public static TheoryData<string> NotThePerson => ["concierge", "concierge with a yes", "program", "program with a yes", "agent", "trigger", "visitor"];

    [Theory]
    [MemberData(nameof(NotThePerson))]
    public async Task OnlyThePersonDeletesScripts_AnyoneElseIsRefusedBeforeTheTeamIsTouched(string who)
    {
        var actor = who switch
        {
            "concierge" => new Actor(Actor.Concierge, "pat"),
            "concierge with a yes" => new Actor(Actor.Concierge, "pat") { ApprovedBy = "pat" },
            "program" => Actor.ExternalClient("Helper"),
            "program with a yes" => Actor.ExternalClient("Helper") with { ApprovedBy = "pat" },
            "agent" => new Actor(Actor.Agent, "Ops/Ada"),
            "trigger" => new Actor(Actor.Trigger, null),
            _ => Actor.CloudViewer("viewer@example.com", "read"),
        };
        var sorter = await NewScript("Sorter");
        Assert.Equal("refused", (await Assert.ThrowsAsync<RpcException>(() => Delete(new JsonArray(sorter.Id), actor))).Code);
        Assert.True(await PhotosIsThere());
        AssertStays(sorter);
        Assert.Single(_store.UsesOf(sorter.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheConciergesAndAProgramsTeamDelete_WithoutScripts_WorksAsBefore(bool concierge)
    {
        var sorter = await NewScript("Sorter");
        var answer = await Call("teams.delete", new JsonObject { ["teamId"] = _photos, ["confirm"] = "Photos" },
            concierge ? new Actor(Actor.Concierge, "pat") : Actor.ExternalClient("Helper"));
        Assert.Empty(Deleted(answer));
        Assert.False(await PhotosIsThere());
        AssertStays(sorter);
    }

    [Fact]
    public async Task AFullCloudViewer_DeletesScriptsWithTheTeam_AndTheAuditRowSaysWhich()
    {
        var sorter = await NewScript("Sorter");
        var filer = await NewScript("Mail filer");
        var shared = await NewScript("Shared");
        await Enable(shared, _ops);
        // The screens are told to read again once the call is over, with the scripts gone by then.
        var told = new List<int>();
        _rpc.Changed = () => told.Add(_store.List().Count);
        var answer = await Delete(new JsonArray(sorter.Id, filer.Id, shared.Id), Actor.CloudViewer("viewer@example.com"));
        Assert.Equal(["Sorter", "Mail filer"], Deleted(answer));
        Assert.Equal("Shared", Assert.Single(Kept(answer)).Name);
        Assert.Equal([1], told);
        var row = _audit.Recent().Single(r => r.Method == "teams.delete");
        Assert.Equal((Actor.Cloud, "done; 2 scripts deleted: Sorter, Mail filer"), (row.Via, row.Outcome));
        Assert.Contains("team=Photos", row.Target);
    }

    [Fact]
    public async Task AScriptWhoseOwnConciergeIsWorking_Stays_AndTheTeamStillGoes()
    {
        var sorter = await NewScript("Sorter");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _turn = async () =>
        {
            started.SetResult();
            await release.Task;
        };
        await Call("scripts.codeSend", new JsonObject { ["id"] = sorter.Id, ["text"] = "a long job" });
        try
        {
            await started.Task.WaitAsync(Wait.DefaultTimeout, Ct);
            var answer = await Delete(new JsonArray(sorter.Id));
            Assert.Equal([("Sorter", "its own Concierge is working on it")], Kept(answer));
            Assert.Empty(Deleted(answer));
            Assert.False(await PhotosIsThere());
            AssertStays(sorter);
        }
        finally { release.SetResult(); }
        await Wait.UntilAsync(() => Task.FromResult(!_scripts.Code!.IsWorking(sorter.Id)), "the turn over");
    }

    [Fact]
    public async Task AScriptWithARunStillGoing_Stays_AndTheTeamStillGoes()
    {
        var sorter = await NewScript("Sorter");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launcher.Before = release.Task;
        Assert.True((await Call("scripts.run", new JsonObject { ["id"] = sorter.Id }))["started"]!.GetValue<bool>());
        try
        {
            var answer = await Delete(new JsonArray(sorter.Id));
            Assert.Equal([("Sorter", "a run of it was still going")], Kept(answer));
            Assert.False(await PhotosIsThere());
            AssertStays(sorter);
        }
        finally { release.SetResult(); }
        await _runner.WhenIdleAsync();
    }

    [Fact]
    public async Task AScriptThatCannotBeRemoved_IsReported_AndTheNextOneStillGoes()
    {
        var stuck = await NewScript("Stuck");
        var sorter = await NewScript("Sorter");
        using (var c = Db.Open(_db.ConnectionString))
            c.Exec($"CREATE TRIGGER stuck BEFORE DELETE ON scripts WHEN OLD.id = {stuck.Id} BEGIN SELECT RAISE(ABORT, 'no room'); END;");
        var answer = await Delete(new JsonArray(stuck.Id, sorter.Id));
        var kept = Assert.Single(Kept(answer));
        Assert.Equal("Stuck", kept.Name);
        Assert.StartsWith("it could not be deleted: ", kept.Why);
        Assert.Equal(["Sorter"], Deleted(answer));
        Assert.False(await PhotosIsThere());
        AssertStays(stuck);
    }

    [Fact]
    public async Task AScriptWhoseFilesAreInUse_IsDeleted_AndItsFolderIsNamedInLeft()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "only Windows keeps a file that is open");
        var sorter = await NewScript("Sorter");
        using (new FileStream(Path.Combine(Folder(sorter), "main.js"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var answer = await Delete(new JsonArray(sorter.Id));
            Assert.Equal(["Sorter"], Deleted(answer));
            Assert.Empty(Kept(answer));
            Assert.StartsWith(Folder(sorter) + ": ", Assert.Single(answer["left"]!.AsArray())!.GetValue<string>());
        }
        Assert.Null(_store.Get(sorter.Id));
    }

    [Fact]
    public async Task ATeamsScriptList_CarriesEveryTeamThatUsesEachScript()
    {
        var sorter = await NewScript("Sorter");
        var shared = await NewScript("Shared");
        await Enable(shared, _ops);
        var uid = (await _bus.TeamKeysForScreenAsync(Ct)).Single(k => k.Name == "Photos").Uid;
        var rows = (await Call("scripts.list", new JsonObject { ["teamId"] = uid })).AsArray();
        string[] TeamsOf(ScriptRow s) => [.. rows.Single(r => r!["id"]!.GetValue<long>() == s.Id)!["teams"]!.AsArray().Select(t => t!["team"]!.GetValue<string>())];
        Assert.Equal(2, rows.Count);
        Assert.Equal(["Photos"], TeamsOf(sorter));
        Assert.Equal(["Ops", "Photos"], TeamsOf(shared));
    }

    private sealed class Launcher : IScriptLauncher
    {
        /// <summary>What a run waits for before it ends.</summary>
        public Task Before { get; set; } = Task.CompletedTask;

        public async Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
        {
            await Before;
            return new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []);
        }

        public bool Stop(string runKey) => false;
    }
}
