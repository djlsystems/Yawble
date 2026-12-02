using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// The Teams list's tile size kept on the computer (app.teamTiles, app.setTeamTiles), over the real UiRpc dispatcher as
/// the screens call it: none kept at first, a kept size read back (also by a new engine on the same database, as after
/// a restart), reset, refusals that change nothing, and how the audit log and the Cloud Link see both methods.
/// </summary>
public sealed class TeamTilesTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private RpcDispatcher _rpc = null!;

    public async ValueTask InitializeAsync() => (_bus, _rpc) = await StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<(BusEngine, RpcDispatcher)> StartAsync()
    {
        var bus = new BusEngine(new BusStore(_db.ConnectionString), new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await bus.StartAsync(Ct);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, bus), terminals, 16_384);
        return (bus, new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui));
    }

    private async Task<JsonNode?> Call(string method, object? args = null) =>
        await _rpc.DispatchAsync(method, args is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(args)!.AsObject(), Ct);

    private async Task<JsonNode?> Size() => (await Call("app.teamTiles"))!["size"];

    [Fact]
    public async Task NoneKept_ThenKept_SurvivesARestart_AndResets()
    {
        Assert.Null(await Size());
        var answer = await Call("app.setTeamTiles", new { w = 400, h = 350 });
        Assert.Equal(400, answer!["size"]!["w"]!.GetValue<int>());
        Assert.Equal(350, answer["size"]!["h"]!.GetValue<int>());
        Assert.Equal(400, (await Size())!["w"]!.GetValue<int>());

        // A restart: a new engine on the same database reads what was kept.
        await _bus.DisposeAsync();
        (_bus, _rpc) = await StartAsync();
        Assert.Equal(350, (await Size())!["h"]!.GetValue<int>());

        Assert.Null((await Call("app.setTeamTiles", new { reset = true }))!["size"]);
        Assert.Null(await Size());
    }

    [Fact]
    public async Task ASizeOutsideTheLimits_OrNotANumber_IsRefused_AndChangesNothing()
    {
        await Call("app.setTeamTiles", new { w = 500, h = 300 });
        foreach (var bad in new object[] { new { w = 279, h = 300 }, new { w = 4097, h = 300 }, new { w = 500, h = 199 }, new { w = 500, h = 641 },
                     new { w = "wide", h = 300 }, new { w = 500 }, new { w = 500.5, h = 300 } })
            await Assert.ThrowsAsync<RpcException>(() => Call("app.setTeamTiles", bad));
        var size = await Size();
        Assert.Equal(500, size!["w"]!.GetValue<int>());
        Assert.Equal(300, size["h"]!.GetValue<int>());
        // The limits themselves are kept.
        await Call("app.setTeamTiles", new { w = 280, h = 640 });
        Assert.Equal(280, (await Size())!["w"]!.GetValue<int>());
        await Call("app.setTeamTiles", new { w = 4096, h = 200 });
        Assert.Equal(4096, (await Size())!["w"]!.GetValue<int>());
    }

    [Fact]
    public void AStoredTextThatIsNoSize_ReadsAsNone()
    {
        using var store = new BusStore(_db.ConnectionString);
        foreach (var text in new[] { "", "400", "400,350,1", "-400,350", "400 ,350", "1,1", "400,9999", "abc,def" })
        {
            using (var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString))
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;";
                cmd.Parameters.AddWithValue("@k", BusStore.TeamTilesKey);
                cmd.Parameters.AddWithValue("@v", text);
                cmd.ExecuteNonQuery();
            }
            Assert.Null(store.TeamTiles());
        }
    }

    [Fact]
    public void TheReadIsNotAudited_TheSetIs_AndACloudVisitorMayOnlyRead()
    {
        Assert.True(AuditLog.IsReadOnly("app.teamTiles", new JsonObject()));
        Assert.False(AuditLog.IsReadOnly("app.setTeamTiles", new JsonObject { ["w"] = 400, ["h"] = 350 }));
        var set = new JsonObject { ["w"] = 400, ["h"] = 350 };
        // A full viewer reads and keeps it with no group turned on; a Visitor reads it only.
        Assert.Null(RemoteAccess.Refusal("app.teamTiles", null, CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.setTeamTiles", set, CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.teamTiles", null, CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setTeamTiles", set, CloudAllows.None, RemoteAccess.Read));
    }
}
