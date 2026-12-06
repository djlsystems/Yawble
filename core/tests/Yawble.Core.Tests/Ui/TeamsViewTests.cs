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
/// The Teams page's view (tiles or details) kept on the computer (app.teamsView, app.setTeamsView), over the real UiRpc
/// dispatcher as the screens call it: tiles at first, each view kept and read back (also by a new engine on the same
/// database, as after a restart), every refused input leaving the kept view as it was, a stored text that is no view,
/// and how the audit log and the Cloud Link see both methods.
/// </summary>
public sealed class TeamsViewTests : IAsyncLifetime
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

    private Task<JsonNode?> Call(string method, JsonObject? args = null) => _rpc.DispatchAsync(method, args, Ct);

    private async Task<string> View() => (await Call("app.teamsView"))!["view"]!.GetValue<string>();

    private static JsonObject Set(JsonNode? view) => new() { ["view"] = view };

    [Fact]
    public async Task TilesAtFirst_EachViewKept_AndItSurvivesARestart()
    {
        Assert.Equal("tiles", await View());

        Assert.Equal("details", (await Call("app.setTeamsView", Set("details")))!["view"]!.GetValue<string>());
        Assert.Equal("details", await View());

        // A restart: a new engine on the same database reads what was kept.
        await _bus.DisposeAsync();
        (_bus, _rpc) = await StartAsync();
        Assert.Equal("details", await View());

        Assert.Equal("tiles", (await Call("app.setTeamsView", Set("tiles")))!["view"]!.GetValue<string>());
        Assert.Equal("tiles", await View());
        await _bus.DisposeAsync();
        (_bus, _rpc) = await StartAsync();
        Assert.Equal("tiles", await View());
    }

    public static TheoryData<string> Refused => new()
    {
        "missing", "null", "number", "bool", "object", "array", "empty", "padded", "upper", "capitalised", "list", "no params",
    };

    private static JsonObject? RefusedArgs(string kind) => kind switch
    {
        "missing" => new JsonObject(),
        "null" => Set(null),
        "number" => Set(1),
        "bool" => Set(true),
        "object" => Set(new JsonObject { ["view"] = "tiles" }),
        "array" => Set(new JsonArray("tiles")),
        "empty" => Set(""),
        "padded" => Set(" details "),
        "upper" => Set("DETAILS"),
        "capitalised" => Set("Tiles"),
        "list" => Set("list"),
        "no params" => null,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task ARefusedView_ThrowsAnRpcError_AndChangesNothing(string kind)
    {
        // Kept details first, so a refusal that fell back to the default would show.
        await Call("app.setTeamsView", Set("details"));
        var e = await Assert.ThrowsAsync<RpcException>(() => Call("app.setTeamsView", RefusedArgs(kind)));
        Assert.Equal(ArgErrors.BadParams, e.Code);
        Assert.Equal("details", await View());
        using var store = new BusStore(_db.ConnectionString);
        Assert.Equal("details", store.TeamsView());
    }

    [Fact]
    public void AStoredTextThatIsNoView_ReadsAsTiles()
    {
        using var store = new BusStore(_db.ConnectionString);
        foreach (var text in new[] { "", "DETAILS", " details", "details ", "list", "Tiles", "1" })
        {
            using (var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString))
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;";
                cmd.Parameters.AddWithValue("@k", BusStore.TeamsViewKey);
                cmd.Parameters.AddWithValue("@v", text);
                cmd.ExecuteNonQuery();
            }
            Assert.Equal("tiles", store.TeamsView());
        }
    }

    [Fact]
    public async Task TheEngineRefusesAViewOutsideTheTwo_AndChangesNothing()
    {
        await _bus.SetTeamsViewAsync("details", Ct);
        foreach (var bad in new[] { "", "Details", " tiles", "list" })
            await Assert.ThrowsAsync<BusRefusal>(() => _bus.SetTeamsViewAsync(bad, Ct));
        Assert.Equal("details", await _bus.TeamsViewAsync(Ct));
    }

    [Fact]
    public void TheReadIsNotAudited_TheSetIs_AndACloudVisitorMayOnlyRead()
    {
        Assert.True(AuditLog.IsReadOnly("app.teamsView", new JsonObject()));
        Assert.False(AuditLog.IsReadOnly("app.setTeamsView", Set("details")));
        // A full viewer reads and keeps it with no group turned on; a Visitor reads it only.
        Assert.Null(RemoteAccess.Refusal("app.teamsView", null, CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.setTeamsView", Set("details"), CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.teamsView", null, CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setTeamsView", Set("details"), CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setTeamsView", Set("tiles"), CloudAllows.None, RemoteAccess.Read));
    }
}
