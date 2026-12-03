using System.Text.Json.Nodes;
using Yawble.Core.Connections;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// The Always allow switch of an entry in Programs agents may run (tasks.alwaysAllow): what it covers is shown first and
/// nothing is stored; confirming turns it on without a run, recorded as an Always allow answer on a request is; turning
/// it off asks each time again. A change to the command, the script, the extra files or a secret's place asks again;
/// replacing a value inside a Connection does not. A Visitor is refused, a full viewer is not, an agent never.
/// Fakes only: the temp checkout and stand-in task of <see cref="TaskFixture"/>, an in-memory credential store.
/// </summary>
[Trait("Speed", "Slow")]
public class AlwaysAllowSwitchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Token = "switch-token-value-0123456789";
    private const string ConnName = "Release keys";

    private static long AddConnection(TaskFixture f, string name = ConnName, string value = Token) =>
        f.Conns!.Save(null, name, [new ConnectionField("token", "Token", true, null), new ConnectionField("key", "Key", true, null)],
            new Dictionary<string, string> { ["token"] = value, ["key"] = "key-" + value }).Id;

    private static void ReplaceToken(TaskFixture f, long id, string value) =>
        f.Conns!.Save(id, f.Conns.Get(id)!.Name, [new ConnectionField("token", "Token", true, null), new ConnectionField("key", "Key", true, null)],
            new Dictionary<string, string> { ["token"] = value, ["key"] = "key-" + value });

    private static EnvBinding Bind(long id, string name = "GH_TOKEN", string field = "token") => new(name, id.ToString(), field, "");

    private static HostTaskDef Bound(TaskFixture f, long id, string name = "build") => f.Def(name, watch: ["other.txt"]) with { EnvFromConnections = [Bind(id)] };

    private static JsonObject Call(TaskFixture f, string name = "build", bool? on = null, string? key = null)
    {
        var p = new JsonObject { ["teamId"] = f.TeamId, ["name"] = name };
        if (on is not null) p["on"] = on;
        if (key is not null) p["key"] = key;
        return p;
    }

    private static async Task<JsonNode> Switch(HostTaskRpc rpc, JsonObject p, Actor? actor = null)
    {
        using var _ = Actor.Use(actor ?? Actor.Window);
        return (await rpc.DispatchAsync("tasks.alwaysAllow", p, Ct))!;
    }

    /// <summary>Shows the cover, then confirms it: the switch turned on as the person does it.</summary>
    private static async Task<JsonNode> TurnOn(TaskFixture f, HostTaskRpc rpc, string name = "build", Actor? actor = null)
    {
        var shown = await Switch(rpc, Call(f, name), actor);
        return await Switch(rpc, Call(f, name, on: true, key: shown["key"]!.GetValue<string>()), actor);
    }

    private static Task<string> State(TaskFixture f, string name = "build") => f.Svc.ApprovalStateAsync(f.Svc.Store.Task(f.TeamId, name)!, Ct);

    [Fact]
    public async Task ShowingTheCoverStoresNothing_ConfirmingTurnsItOnWithoutARun_AndOffAsksEachTimeAgain()
    {
        using var f = new TaskFixture(withConnections: true);
        var id = AddConnection(f);
        await f.SaveAsync(Bound(f, id));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);

        var shown = await Switch(rpc, Call(f));
        Assert.False(shown["on"]!.GetValue<bool>());
        Assert.Null(f.Svc.Store.Approval(f.Svc.Store.Task(f.TeamId, "build")!.Id)); // showing it changes nothing
        Assert.Equal("asks", await State(f));

        var on = await Switch(rpc, Call(f, on: true, key: shown["key"]!.GetValue<string>()));
        Assert.True(on["on"]!.GetValue<bool>());
        Assert.False(on["changed"]!.GetValue<bool>());
        Assert.Equal("always", await State(f));
        Assert.Empty(f.Svc.Store.RecentRuns(f.TeamId, 10)); // nothing ran
        Assert.Empty(f.Wakes);

        // An agent's request now runs at once, as after an Always allow answer.
        var started = await f.Request();
        Assert.Equal(RequestKind.Started, started.Kind);
        await f.Finish(started);

        var off = await Switch(rpc, Call(f, on: false));
        Assert.False(off["on"]!.GetValue<bool>());
        Assert.Equal("asks", await State(f));
        Assert.Single(f.Svc.Store.Tasks(f.TeamId)); // still on the list
        Assert.Equal(RequestKind.Asked, (await f.Request()).Kind);

        // Neither a cover nor any record holds the secret's value.
        Assert.DoesNotContain(Token, shown.ToJsonString());
    }

    [Fact]
    public async Task TheCoverSaysTheCommand_TheScriptAndItsCommit_TheExtraFiles_AndEachSecretsPlace()
    {
        using var f = new TaskFixture(withConnections: true);
        var id = AddConnection(f);
        await f.SaveAsync(f.Def("build", watch: ["other.txt"]) with { EnvFromConnections = [Bind(id), Bind(id, "SIGNING_KEY", "key")] });
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var commit = f.G("rev-parse", "HEAD").Trim();
        var shortCommit = commit[..8];

        var covers = (await Switch(rpc, Call(f)))["covers"]!;
        var lines = covers["lines"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        var task = f.Svc.Store.Task(f.TeamId, "build")!;
        Assert.Equal(new[]
        {
            $"The command: {HostTaskRpc.CommandLine(task.Def)}",
            $"Where: the repository main, on main at commit {shortCommit}",
            $"The script: {f.ScriptPath} as it is at commit {shortCommit}",
            $"Extra files: other.txt as they are at commit {shortCommit}",
            $"A secret: GH_TOKEN from the field token of your Connection '{ConnName}'",
            $"A secret: SIGNING_KEY from the field key of your Connection '{ConnName}'",
            "A change to any of these asks you again. Replacing a value inside a Connection does not.",
        }, lines);
        Assert.Equal(commit, covers["commit"]!.GetValue<string>());
        Assert.Equal(new[] { f.ScriptPath }, covers["scripts"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(new[] { "other.txt" }, covers["files"]!.AsArray().Select(n => n!.GetValue<string>()));
        var secret = covers["secrets"]![0]!;
        Assert.Equal(("GH_TOKEN", ConnName, "token"), (secret["env"]!.GetValue<string>(), secret["connection"]!.GetValue<string>(), secret["field"]!.GetValue<string>()));
        Assert.DoesNotContain(Token, covers.ToJsonString());
    }

    [Fact]
    public async Task TurningItOn_IsRecordedAsAnAlwaysAllowAnswerIs_WhoHowAndWhen_AndTheAuditKeepsTheCallNotTheLook()
    {
        using var f = new TaskFixture(withConnections: true);
        await f.SaveAsync(f.Def("build"));
        await f.SaveAsync(f.Def("answered"));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);

        // The switch, and an Always allow answer on a request, both at the window.
        await TurnOn(f, rpc);
        var ask = await f.Request("answered");
        using (Actor.Use(Actor.Window)) await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        var bySwitch = f.Svc.Store.Approval(f.Svc.Store.Task(f.TeamId, "build")!.Id)!;
        var byAnswer = f.Svc.Store.Approval(f.Svc.Store.Task(f.TeamId, "answered")!.Id)!;
        Assert.Equal((byAnswer.ApprovedBy, byAnswer.Via), (bySwitch.ApprovedBy, bySwitch.Via));
        Assert.Equal(Actor.App, bySwitch.Via);
        Assert.Equal(Actor.Window.User, bySwitch.ApprovedBy);
        Assert.False(string.IsNullOrEmpty(bySwitch.ApprovedAt));

        // The audit, as the dispatcher writes it: turning on and off are kept with the team and the entry; looking is not.
        Assert.True(AuditLog.IsReadOnly("tasks.alwaysAllow", Call(f)));
        Assert.False(AuditLog.IsReadOnly("tasks.alwaysAllow", Call(f, on: true, key: "k")));
        Assert.False(AuditLog.IsReadOnly("tasks.alwaysAllow", Call(f, on: false)));
        var audit = new AuditLog(f.Db.ConnectionString);
        foreach (var p in new[] { Call(f), Call(f, on: true, key: "k"), Call(f, on: false) })
            audit.Record(Actor.Window, "tasks.alwaysAllow", p, "done");
        var rows = audit.Recent().Where(r => r.Method == "tasks.alwaysAllow").ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Contains("name=build", r.Target));
        Assert.All(rows, r => Assert.Contains("team=Alpha", r.Target));
        Assert.All(rows, r => Assert.DoesNotContain("key=", r.Target)); // the cover's key is not what the call was about
    }

    [Fact]
    public async Task AChangedCommand_Script_ExtraFile_OrSecretsPlace_AsksAgain_AReplacedValueDoesNot()
    {
        using var f = new TaskFixture(withConnections: true);
        var id = AddConnection(f);
        var other = AddConnection(f, "Another", "another-token-value-987654321");
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        await f.SaveAsync(Bound(f, id));

        async Task On()
        {
            await TurnOn(f, rpc);
            Assert.Equal("always", await State(f));
        }
        async Task NotCovered(string what) => Assert.True(await State(f) != "always", $"{what}: Always allow still covers it");

        // A value replaced inside the Connection: still covered, an agent's request runs at once and gets the new value.
        await On();
        ReplaceToken(f, id, "renewed-token-value-abcdefghijklmnop");
        Assert.Equal("always", await State(f));
        var again = await f.Request();
        Assert.Equal(RequestKind.Started, again.Kind);
        await f.Finish(again);

        // The script changed on the base branch: an agent's request asks the person again.
        f.Write(f.ScriptPath, "print changed");
        f.Commit("script");
        await NotCovered("script");
        Assert.Equal(RequestKind.Asked, (await f.Request()).Kind);
        foreach (var a in f.Svc.Store.PendingAsks(f.TeamId)) f.Svc.WithdrawAsk(a.Id, "test");

        // An extra file changed.
        await On();
        f.Write("other.txt", "changed");
        f.Commit("extra file");
        await NotCovered("extra file");

        // The command changed.
        await On();
        await f.SaveAsync(Bound(f, id) with { Args = [.. Bound(f, id).Args, "more"] });
        await NotCovered("command");

        // A secret's place: another Connection, another field, another variable, one more secret.
        foreach (var moved in new EnvBinding[][] { [Bind(other)], [Bind(id, field: "key")], [Bind(id, "GITHUB_TOKEN")], [Bind(id), Bind(other, "SECOND")] })
        {
            await f.SaveAsync(Bound(f, id));
            await On();
            await f.SaveAsync(Bound(f, id) with { EnvFromConnections = moved });
            await NotCovered($"secret place {string.Join(", ", moved.Select(b => b.Name + "/" + b.ConnectionId + "/" + b.Field))}");
        }
        Assert.Equal(RequestKind.Asked, (await f.Request()).Kind);

        // The switch stores the places through the one rule: the approval's definition holds TaskPinning.SecretPlaces.
        foreach (var a in f.Svc.Store.PendingAsks(f.TeamId)) f.Svc.WithdrawAsk(a.Id, "test");
        await f.SaveAsync(Bound(f, id));
        await On();
        var t = f.Svc.Store.Task(f.TeamId, "build")!;
        var given = System.Text.Json.Nodes.JsonNode.Parse(f.Svc.Store.Approval(t.Id)!.DefinitionJson)!;
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(TaskPinning.SecretPlaces(t.Def), given["env_from_connections"]));
    }

    [Fact]
    public void TheSwitchUsesTaskPinningsRule_APlaceIsTheVariable_TheConnection_ItsShownName_AndTheField_NotTheOrder()
    {
        var def = HostTaskDef.Make("x", "npm", ["test"]) with { EnvFromConnections = [new("A", "1", "token", "One"), new("B", "2", "key", "Two")] };

        Assert.False(TaskPinning.SecretPlaceChanged(def, def with { EnvFromConnections = [new("B", "2", "key", "Two"), new("A", "1", "token", "One")] }));
        Assert.True(TaskPinning.SecretPlaceChanged(def, def with { EnvFromConnections = [new("A", "3", "token", "One"), new("B", "2", "key", "Two")] }));
        Assert.True(TaskPinning.SecretPlaceChanged(def, def with { EnvFromConnections = [new("A", "1", "user", "One"), new("B", "2", "key", "Two")] }));
        Assert.True(TaskPinning.SecretPlaceChanged(def, def with { EnvFromConnections = [new("C", "1", "token", "One"), new("B", "2", "key", "Two")] }));
        Assert.True(TaskPinning.SecretPlaceChanged(def, def with { EnvFromConnections = [new("A", "1", "token", "Renamed"), new("B", "2", "key", "Two")] }));
        Assert.True(TaskPinning.SecretPlaceChanged(def, def with { EnvFromConnections = [new("A", "1", "token", "One")] }));
        Assert.False(TaskPinning.SecretPlaceChanged(def with { EnvFromConnections = [] }, def with { EnvFromConnections = [] }));
        Assert.True(TaskPinning.SecretPlaceChanged(def with { EnvFromConnections = [] }, def));
    }

    [Fact]
    public async Task ConfirmingWhatChangedSinceItWasShown_StoresNothing_AndShowsTheNewCover()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def("build"));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var shown = await Switch(rpc, Call(f));
        f.Write(f.ScriptPath, "print changed meanwhile");
        f.Commit("meanwhile");

        var answer = await Switch(rpc, Call(f, on: true, key: shown["key"]!.GetValue<string>()));
        Assert.False(answer["on"]!.GetValue<bool>());
        Assert.True(answer["changed"]!.GetValue<bool>());
        Assert.NotEqual(shown["key"]!.GetValue<string>(), answer["key"]!.GetValue<string>());
        Assert.Equal("asks", await State(f));
        await Switch(rpc, Call(f, on: true, key: answer["key"]!.GetValue<string>()));
        Assert.Equal("always", await State(f));

        foreach (var bad in new JsonObject[] { Call(f, on: true), Call(f, on: true, key: ""), new() { ["teamId"] = f.TeamId, ["name"] = "build", ["on"] = "yes" }, Call(f, "nope") })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => Switch(rpc, bad));
            Assert.Equal("bad_params", e.Code);
        }
    }

    [Fact]
    public async Task AVisitorIsRefused_AFullViewerIsAllowed_AndNoAgentEverReachesIt()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def("build"));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);

        // The Cloud Link's check before the call reaches the core: a Visitor is refused looking, turning on and turning off.
        foreach (var p in new[] { Call(f), Call(f, on: true, key: "k"), Call(f, on: false) })
        {
            Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("tasks.alwaysAllow", p, CloudAllows.None, RemoteAccess.Read));
            Assert.Null(RemoteAccess.Refusal("tasks.alwaysAllow", p, CloudAllows.None, RemoteAccess.Full));
        }
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["tasks.alwaysAllow"]);

        // A full viewer turns it on and off; the record says it was over the Cloud Link.
        var viewer = Actor.CloudViewer("remote@example.com");
        var on = await TurnOn(f, rpc, actor: viewer);
        Assert.True(on["on"]!.GetValue<bool>());
        var approval = f.Svc.Store.Approval(f.Svc.Store.Task(f.TeamId, "build")!.Id)!;
        Assert.Equal((Actor.Cloud, "remote@example.com"), (approval.Via, approval.ApprovedBy));
        await Switch(rpc, Call(f, on: false), viewer);
        Assert.Equal("asks", await State(f));

        // An agent, the Concierge, a trigger or the host: refused, nothing stored.
        foreach (var actor in new[] { new Actor(Actor.Agent, null), new Actor(Actor.Concierge, "me"), new Actor(Actor.Trigger, null), new Actor(Actor.Host, null) })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => Switch(rpc, Call(f, on: true, key: on["key"]!.GetValue<string>()), actor));
            Assert.Equal("forbidden", e.Code);
        }
        Assert.Equal("asks", await State(f));
    }
}
