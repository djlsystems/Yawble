using System.Text.Json.Nodes;
using Yawble.Core.Connections;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Card 1056, verify of card 1042 (tasks.alwaysAllow). Bypass inputs first (on/key shapes, a key from another entry,
/// another team, an entry still waiting for its request, a cloud viewer on an entry only an agent defined), then the
/// asks-again parts AlwaysAllowSwitchTests does not reach through the switch: the Connection's shown name, commit pin mode,
/// a re-save of the same definition, and the switch turned off on an entry that was never on.
/// </summary>
[Trait("Speed", "Slow")]
public class AlwaysAllowSwitchVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Call(long teamId, string name = "build", JsonNode? on = null, JsonNode? key = null, bool withOn = false, bool withKey = false)
    {
        var p = new JsonObject { ["teamId"] = teamId, ["name"] = name };
        if (on is not null || withOn) p["on"] = on;
        if (key is not null || withKey) p["key"] = key;
        return p;
    }

    private static async Task<JsonNode> Switch(HostTaskRpc rpc, JsonObject p, Actor? actor = null)
    {
        using var _ = Actor.Use(actor ?? Actor.Window);
        return (await rpc.DispatchAsync("tasks.alwaysAllow", p, Ct))!;
    }

    private static async Task<string> Key(HostTaskRpc rpc, long teamId, string name = "build", Actor? actor = null) =>
        (await Switch(rpc, Call(teamId, name), actor))["key"]!.GetValue<string>();

    private static Task<string> State(TaskFixture f, string name = "build") => f.Svc.ApprovalStateAsync(f.Svc.Store.Task(f.TeamId, name)!, Ct);

    private static ApprovalRow? Approval(TaskFixture f, string name = "build") => f.Svc.Store.Approval(f.Svc.Store.Task(f.TeamId, name)!.Id);

    [Fact]
    public async Task BypassShapesOfOnAndKey_AreBadParams_AndStoreNothing()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def("build"));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var key = await Key(rpc, f.TeamId);

        JsonObject[] bad =
        [
            Call(f.TeamId, on: "true", key: key),           // a string, not a bool
            Call(f.TeamId, on: 1, key: key),                // a number
            Call(f.TeamId, on: new JsonArray(true), key: key),
            Call(f.TeamId, on: new JsonObject { ["on"] = true }, key: key),
            Call(f.TeamId, on: true),                       // no key
            Call(f.TeamId, on: true, key: ""),
            Call(f.TeamId, on: true, key: 1),               // key not a string
            Call(f.TeamId, on: true, key: new JsonArray(key)),
            Call(f.TeamId, on: true, withKey: true),        // key: null
            Call(f.TeamId, "nope", on: true, key: key),     // no such entry
            Call(f.TeamId, "BUILD ", on: true, key: key),
            Call(f.TeamId + 999, on: true, key: key),       // no such team
        ];
        foreach (var p in bad)
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => Switch(rpc, p));
            Assert.Equal("bad_params", e.Code);
            Assert.Null(Approval(f));
        }

        // "on": null is the look, not a switch: nothing stored.
        var look = await Switch(rpc, Call(f.TeamId, withOn: true));
        Assert.False(look["on"]!.GetValue<bool>());
        Assert.Null(Approval(f));

        // A key that differs only in case, white space or a truncated part does not turn it on.
        foreach (var k in new[] { key.ToUpperInvariant() == key ? key.ToLowerInvariant() : key.ToUpperInvariant(), key + " ", " " + key, key[..^1], key.Split(':')[0], key.Split(':')[0] + ":" })
        {
            var a = await Switch(rpc, Call(f.TeamId, on: true, key: k));
            Assert.False(a["on"]!.GetValue<bool>());
            Assert.True(a["changed"]!.GetValue<bool>());
            Assert.Equal(key, a["key"]!.GetValue<string>());
            Assert.Null(Approval(f));
        }

        // The allowed call still passes.
        Assert.True((await Switch(rpc, Call(f.TeamId, on: true, key: key)))["on"]!.GetValue<bool>());
        Assert.Equal("always", await State(f));
    }

    [Fact]
    public async Task AKeyFromAnotherEntry_TurnsOnOnlyWhenItCoversTheSameThing_AndOnlyTheNamedEntry()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def("build"));
        await f.SaveAsync(f.Def("other", args: a => a.Add("--other")));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var otherKey = await Key(rpc, f.TeamId, "other");

        var a = await Switch(rpc, Call(f.TeamId, "build", on: true, key: otherKey));
        Assert.False(a["on"]!.GetValue<bool>());
        Assert.True(a["changed"]!.GetValue<bool>());
        Assert.Null(Approval(f, "build"));
        Assert.Null(Approval(f, "other"));

        await Switch(rpc, Call(f.TeamId, "build", on: true, key: await Key(rpc, f.TeamId, "build")));
        Assert.Equal("always", await State(f, "build"));
        Assert.Equal("asks", await State(f, "other"));
        await Switch(rpc, Call(f.TeamId, "other", on: false));
        Assert.Equal("always", await State(f, "build")); // turning another entry off leaves this one on
    }

    [Fact]
    public async Task AnEntryStillWaitingForItsRequest_IsRefused_LookAndOn_AndStaysWaiting()
    {
        using var f = new TaskFixture();
        var asked = await f.Svc.RequestProgramAsync(f.TeamId,
            new ProgramRequest(StandInTask.ProgramName, [StandInTask.ScriptArgument, f.ScriptPath], null, null, "Build it."), "Alpha/Manager", "manager", 1, 7, Ct);
        Assert.Equal(RequestKind.Asked, asked.Kind);
        var entry = Assert.Single(f.Svc.Store.Tasks(f.TeamId));
        Assert.False(entry.Allowed);
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);

        foreach (var p in new[] { Call(f.TeamId, entry.Def.Name), Call(f.TeamId, entry.Def.Name, on: true, key: "x:y") })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => Switch(rpc, p));
            Assert.Equal("bad_params", e.Code);
        }
        Assert.False(f.Svc.Store.Task(f.TeamId, entry.Def.Name)!.Allowed);
        Assert.Null(f.Svc.Store.Approval(entry.Id));
        Assert.Single(f.Svc.Store.PendingAsks(f.TeamId));
    }

    [Fact]
    public async Task ACloudViewer_OnAnEntryNotAllowedOnTheComputer_IsRefusedUnlessHostProgramsIsOn_TheWindowIsNot()
    {
        using var f = new TaskFixture();
        // An entry an agent asked for, allowed over the Cloud Link only: allowed, never confirmed on the computer.
        await f.Svc.RequestProgramAsync(f.TeamId,
            new ProgramRequest(StandInTask.ProgramName, [StandInTask.ScriptArgument, f.ScriptPath], null, null, "Build it.") { Name = "build" }, "Alpha/Manager", "manager", 1, 7, Ct);
        var id = f.Svc.Store.Task(f.TeamId, "build")!.Id;
        f.Svc.Store.MarkAllowed(id, here: false);
        foreach (var a in f.Svc.Store.PendingAsks(f.TeamId)) f.Svc.WithdrawAsk(a.Id, "test");
        Assert.NotNull(f.Svc.Store.Task(f.TeamId, "build"));
        Assert.False(f.Svc.Store.Task(f.TeamId, "build")!.Confirmed, "fixture: the entry must be allowed but not confirmed");
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var viewer = Actor.CloudViewer("remote@example.com");
        var key = await Key(rpc, f.TeamId);

        f.Svc.CloudMayDefine = () => false;
        var e = await Assert.ThrowsAsync<RpcException>(() => Switch(rpc, Call(f.TeamId, on: true, key: key), viewer));
        Assert.Equal("bad_params", e.Code);
        Assert.Null(f.Svc.Store.Approval(id));

        f.Svc.CloudMayDefine = () => true;
        Assert.True((await Switch(rpc, Call(f.TeamId, on: true, key: key), viewer))["on"]!.GetValue<bool>());
        Assert.Equal(Actor.Cloud, f.Svc.Store.Approval(id)!.Via);
        Assert.False(f.Svc.Store.Task(f.TeamId, "build")!.Confirmed); // a cloud viewer does not make it "allowed on the computer"
    }

    [Fact]
    public async Task TheConnectionsShownName_AnAgentsSameCommandAfterARename_AsksAgain_AReplacedValueDoesNot()
    {
        using var f = new TaskFixture(withConnections: true);
        ConnectionField[] fields = [new("token", "Token", true, null)];
        var conn = f.Conns!.Save(null, "Release keys", fields, new Dictionary<string, string> { ["token"] = "first-value-0123456789" }).Id;
        await f.SaveAsync(f.Def("build") with { EnvFromConnections = [new EnvBinding("GH_TOKEN", conn.ToString(), "token", "")] });
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        await Switch(rpc, Call(f.TeamId, on: true, key: await Key(rpc, f.TeamId)));
        Assert.Equal("always", await State(f));
        ProgramRequest Same(string connection) =>
            new(StandInTask.ProgramName, [StandInTask.ScriptArgument, f.ScriptPath], null, null, "Build it.") { Secret = (connection, "token", "GH_TOKEN") };

        // A value replaced: still on, and an agent's request for the same command finds the entry and runs at once.
        f.Conns.Save(conn, "Release keys", fields, new Dictionary<string, string> { ["token"] = "second-value-9876543210" });
        Assert.Equal("always", await State(f));
        var ran = await f.Svc.RequestProgramAsync(f.TeamId, Same("Release keys"), "Alpha/Manager", "manager", 1, 7, Ct);
        Assert.Equal(RequestKind.Started, ran.Kind);
        await f.Finish(ran);
        Assert.Single(f.Svc.Store.Tasks(f.TeamId));

        // The Connection renamed: the same command now names a place the person was not shown, so it asks.
        f.Conns.Save(conn, "Signing keys", fields, new Dictionary<string, string> { ["token"] = "second-value-9876543210" });
        var asked = await f.Svc.RequestProgramAsync(f.TeamId, Same("Signing keys"), "Alpha/Manager", "manager", 1, 7, Ct);
        Assert.Equal(RequestKind.Asked, asked.Kind);
        Assert.Single(f.Svc.Store.RecentRuns(f.TeamId, 10)); // only the run before the rename

        // The entry saved again with the new name: its approval goes, the cover shows the new name and no value.
        await f.SaveAsync(f.Def("build") with { EnvFromConnections = [new EnvBinding("GH_TOKEN", conn.ToString(), "token", "")] });
        Assert.Equal("Signing keys", f.Svc.Store.Task(f.TeamId, "build")!.Def.EnvFromConnections[0].ConnectionName);
        Assert.Equal("asks", await State(f));
        var cover = await Switch(rpc, Call(f.TeamId));
        Assert.Contains(cover["covers"]!["lines"]!.AsArray(), l => l!.GetValue<string>().Contains("Connection 'Signing keys'"));
        Assert.DoesNotContain("value-", cover.ToJsonString());
    }

    [Fact]
    public async Task CommitPinMode_TheCoverSaysAnyNewCommitAsks_AndANewCommitOfAnUnpinnedFileAsksAgain()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def("build", pinMode: PinModes.Commit));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        var shown = await Switch(rpc, Call(f.TeamId));
        Assert.Contains(shown["covers"]!["lines"]!.AsArray(), l => l!.GetValue<string>().StartsWith("Any new commit on main", StringComparison.Ordinal));
        await Switch(rpc, Call(f.TeamId, on: true, key: shown["key"]!.GetValue<string>()));
        Assert.Equal("always", await State(f));
        Assert.Equal(f.G("rev-parse", "HEAD").Trim(), Approval(f)!.CommitSha);

        f.Write("other.txt", "not pinned but a new commit");
        f.Commit("unpinned");
        Assert.NotEqual("always", await State(f));
        // The old key no longer turns it on.
        var again = await Switch(rpc, Call(f.TeamId, on: true, key: shown["key"]!.GetValue<string>()));
        Assert.False(again["on"]!.GetValue<bool>());
        Assert.True(again["changed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task OffOnAnEntryNeverOn_ChangesNothing_AndAFilesModeUnpinnedCommitStaysCovered()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def("build"));
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        Assert.False((await Switch(rpc, Call(f.TeamId, on: false)))["on"]!.GetValue<bool>());
        Assert.Equal("asks", await State(f));
        Assert.Single(f.Svc.Store.Tasks(f.TeamId));

        await Switch(rpc, Call(f.TeamId, on: true, key: await Key(rpc, f.TeamId)));
        f.Write("other.txt", "unpinned change");
        f.Commit("unpinned");
        Assert.Equal("always", await State(f)); // files mode: only the pinned files count
        Assert.Empty(f.Svc.Store.RecentRuns(f.TeamId, 10));
    }
}
