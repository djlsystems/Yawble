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
/// The Teams page's table sort kept on the computer (app.teamsSort, app.setTeamsSort), over the real UiRpc dispatcher
/// as the screens call it: none at first, each key and direction kept and read back (also by a new engine on the same
/// database, as after a restart), null forgetting it, every refused input leaving the kept sort as it was, a stored
/// text that is no sort, and how the audit log and the Cloud Link see both methods.
/// </summary>
public sealed class TeamsSortTests : IAsyncLifetime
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

    /// <summary>The kept sort as "key dir", or null.</summary>
    private static string? Text(JsonNode? answer)
    {
        Assert.NotNull(answer);
        Assert.True(answer!.AsObject().ContainsKey("sort"), "the answer always carries sort");
        return answer["sort"] is { } s ? $"{s["key"]!.GetValue<string>()} {s["dir"]!.GetValue<string>()}" : null;
    }

    private async Task<string?> Sort() => Text(await Call("app.teamsSort"));

    private static JsonObject Set(string key, string dir) => new() { ["sort"] = new JsonObject { ["key"] = key, ["dir"] = dir } };

    private static JsonObject Clear() => new() { ["sort"] = null };

    [Fact]
    public async Task NoneAtFirst_EachSortKept_NullForgetsIt_AndItSurvivesARestart()
    {
        Assert.Null(await Sort());
        using (var store = new BusStore(_db.ConnectionString)) Assert.Null(store.TeamsSort());

        foreach (var key in new[] { "name", "state", "running", "queued", "last" })
            foreach (var dir in new[] { "asc", "desc" })
            {
                Assert.Equal($"{key} {dir}", Text(await Call("app.setTeamsSort", Set(key, dir))));
                Assert.Equal($"{key} {dir}", await Sort());
            }

        Assert.Equal("state desc", Text(await Call("app.setTeamsSort", Set("state", "desc"))));
        // A restart: a new engine on the same database reads what was kept.
        await _bus.DisposeAsync();
        (_bus, _rpc) = await StartAsync();
        Assert.Equal("state desc", await Sort());

        Assert.Null(Text(await Call("app.setTeamsSort", Clear())));
        Assert.Null(await Sort());
        await _bus.DisposeAsync();
        (_bus, _rpc) = await StartAsync();
        Assert.Null(await Sort());
    }

    public static TheoryData<string> Refused => new()
    {
        "no params", "missing", "number", "text", "bool", "array", "empty object", "no key", "no dir", "key null", "dir null",
        "key number", "dir bool", "key empty", "dir empty", "unknown key", "activity", "padded key", "upper key", "upper dir",
        "padded dir", "ascending", "flat",
    };

    private static JsonObject? RefusedArgs(string kind) => kind switch
    {
        "no params" => null,
        "missing" => new JsonObject(),
        "number" => new JsonObject { ["sort"] = 1 },
        "text" => new JsonObject { ["sort"] = "name asc" },
        "bool" => new JsonObject { ["sort"] = false },
        "array" => new JsonObject { ["sort"] = new JsonArray("name", "asc") },
        "empty object" => new JsonObject { ["sort"] = new JsonObject() },
        "no key" => new JsonObject { ["sort"] = new JsonObject { ["dir"] = "asc" } },
        "no dir" => new JsonObject { ["sort"] = new JsonObject { ["key"] = "name" } },
        "key null" => new JsonObject { ["sort"] = new JsonObject { ["key"] = null, ["dir"] = "asc" } },
        "dir null" => new JsonObject { ["sort"] = new JsonObject { ["key"] = "name", ["dir"] = null } },
        "key number" => new JsonObject { ["sort"] = new JsonObject { ["key"] = 1, ["dir"] = "asc" } },
        "dir bool" => new JsonObject { ["sort"] = new JsonObject { ["key"] = "name", ["dir"] = true } },
        "key empty" => Set("", "asc"),
        "dir empty" => Set("name", ""),
        "unknown key" => Set("members", "asc"),
        "activity" => Set("activity", "asc"),
        "padded key" => Set(" name ", "asc"),
        "upper key" => Set("NAME", "asc"),
        "upper dir" => Set("name", "DESC"),
        "padded dir" => Set("name", "asc "),
        "ascending" => Set("name", "ascending"),
        "flat" => new JsonObject { ["key"] = "name", ["dir"] = "asc" },
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task ARefusedSort_ThrowsAnRpcError_AndChangesNothing(string kind)
    {
        // A sort kept first, so a refusal that forgot it or fell back to none would show.
        await Call("app.setTeamsSort", Set("running", "desc"));
        var e = await Assert.ThrowsAsync<RpcException>(() => Call("app.setTeamsSort", RefusedArgs(kind)));
        Assert.Equal(ArgErrors.BadParams, e.Code);
        Assert.Equal("running desc", await Sort());
        using var store = new BusStore(_db.ConnectionString);
        Assert.Equal(new TeamsTableSort("running", "desc"), store.TeamsSort());
    }

    [Fact]
    public void AStoredTextThatIsNoSort_ReadsAsNone()
    {
        using var store = new BusStore(_db.ConnectionString);
        foreach (var text in new[] { "", "name", "name asc desc", "name  asc", " name asc", "name asc ", "NAME asc", "name DESC", "activity asc", "asc name", "name\tasc" })
        {
            using (var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString))
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;";
                cmd.Parameters.AddWithValue("@k", BusStore.TeamsSortKey);
                cmd.Parameters.AddWithValue("@v", text);
                cmd.ExecuteNonQuery();
            }
            Assert.Null(store.TeamsSort());
        }
    }

    [Fact]
    public async Task TheEngineRefusesASortOutsideTheTable_AndChangesNothing()
    {
        await _bus.SetTeamsSortAsync(new TeamsTableSort("last", "asc"), Ct);
        foreach (var bad in new[] { new TeamsTableSort("", "asc"), new TeamsTableSort("Name", "asc"), new TeamsTableSort("name", "Asc"),
                     new TeamsTableSort("name asc", "desc"), new TeamsTableSort("activity", "desc"), new TeamsTableSort("name", "up") })
            await Assert.ThrowsAsync<BusRefusal>(() => _bus.SetTeamsSortAsync(bad, Ct));
        Assert.Equal(new TeamsTableSort("last", "asc"), await _bus.TeamsSortAsync(Ct));
        Assert.Null(await _bus.SetTeamsSortAsync(null, Ct));
        Assert.Null(await _bus.TeamsSortAsync(Ct));
    }

    [Fact]
    public void TheReadIsNotAudited_TheSetIs_AndACloudVisitorMayOnlyRead()
    {
        Assert.True(AuditLog.IsReadOnly("app.teamsSort", new JsonObject()));
        Assert.False(AuditLog.IsReadOnly("app.setTeamsSort", Set("name", "asc")));
        Assert.False(AuditLog.IsReadOnly("app.setTeamsSort", Clear()));
        // A full viewer reads and keeps it with no group turned on; a Visitor reads it only.
        Assert.Null(RemoteAccess.Refusal("app.teamsSort", null, CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.setTeamsSort", Set("name", "asc"), CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.setTeamsSort", Clear(), CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.teamsSort", null, CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setTeamsSort", Set("name", "asc"), CloudAllows.None, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setTeamsSort", Clear(), CloudAllows.None, RemoteAccess.Read));
    }
}
