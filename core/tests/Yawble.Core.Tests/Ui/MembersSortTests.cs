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
/// The member list's table sort kept on the computer (app.membersSort, app.setMembersSort), over the real UiRpc
/// dispatcher as the screens call it: none at first, each key and direction kept and read back (also by a new engine
/// on the same database, as after a restart), null forgetting it, every refused input leaving the kept sort as it
/// was, a stored text that is no sort, and how the audit log and the Cloud Link see both methods.
/// </summary>
public sealed class MembersSortTests : IAsyncLifetime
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

    private async Task<string?> Sort() => Text(await Call("app.membersSort"));

    private static JsonObject Set(string key, string dir) => new() { ["sort"] = new JsonObject { ["key"] = key, ["dir"] = dir } };

    private static JsonObject Clear() => new() { ["sort"] = null };

    [Fact]
    public async Task NoneAtFirst_EachSortKept_NullForgetsIt_AndItSurvivesARestart()
    {
        Assert.Null(await Sort());
        using (var store = new BusStore(_db.ConnectionString)) Assert.Null(store.MembersSort());

        foreach (var key in new[] { "name", "role", "report", "agent", "status", "activity" })
            foreach (var dir in new[] { "asc", "desc" })
            {
                Assert.Equal($"{key} {dir}", Text(await Call("app.setMembersSort", Set(key, dir))));
                Assert.Equal($"{key} {dir}", await Sort());
            }

        Assert.Equal("role desc", Text(await Call("app.setMembersSort", Set("role", "desc"))));
        // A restart: a new engine on the same database reads what was kept.
        await _bus.DisposeAsync();
        (_bus, _rpc) = await StartAsync();
        Assert.Equal("role desc", await Sort());

        Assert.Null(Text(await Call("app.setMembersSort", Clear())));
        Assert.Null(await Sort());
        await _bus.DisposeAsync();
        (_bus, _rpc) = await StartAsync();
        Assert.Null(await Sort());
    }

    public static TheoryData<string> Refused => new()
    {
        "no params", "missing", "number", "text", "bool", "array", "empty object", "no key", "no dir", "key null", "dir null",
        "key number", "dir bool", "key empty", "dir empty", "unknown key", "state", "padded key", "upper key", "upper dir",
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
        "state" => Set("state", "asc"),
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
        await Call("app.setMembersSort", Set("activity", "desc"));
        var e = await Assert.ThrowsAsync<RpcException>(() => Call("app.setMembersSort", RefusedArgs(kind)));
        Assert.Equal(ArgErrors.BadParams, e.Code);
        Assert.Equal("activity desc", await Sort());
        using var store = new BusStore(_db.ConnectionString);
        Assert.Equal(new MembersTableSort("activity", "desc"), store.MembersSort());
    }

    [Fact]
    public void AStoredTextThatIsNoSort_ReadsAsNone()
    {
        using var store = new BusStore(_db.ConnectionString);
        foreach (var text in new[] { "", "name", "name asc desc", "name  asc", " name asc", "name asc ", "NAME asc", "name DESC", "state asc", "last asc", "queued asc", "asc name", "name\tasc" })
        {
            using (var c = Yawble.Core.Storage.Db.Open(_db.ConnectionString))
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO app_meta (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = @v;";
                cmd.Parameters.AddWithValue("@k", BusStore.MembersSortKey);
                cmd.Parameters.AddWithValue("@v", text);
                cmd.ExecuteNonQuery();
            }
            Assert.Null(store.MembersSort());
        }
    }

    [Fact]
    public async Task TheEngineRefusesASortOutsideTheTable_AndChangesNothing()
    {
        await _bus.SetMembersSortAsync(new MembersTableSort("status", "asc"), Ct);
        foreach (var bad in new[] { new MembersTableSort("", "asc"), new MembersTableSort("Name", "asc"), new MembersTableSort("name", "Asc"),
                     new MembersTableSort("name asc", "desc"), new MembersTableSort("state", "desc"), new MembersTableSort("last", "asc"),
                     new MembersTableSort("name", "up") })
            await Assert.ThrowsAsync<BusRefusal>(() => _bus.SetMembersSortAsync(bad, Ct));
        Assert.Equal(new MembersTableSort("status", "asc"), await _bus.MembersSortAsync(Ct));
        Assert.Null(await _bus.SetMembersSortAsync(null, Ct));
        Assert.Null(await _bus.MembersSortAsync(Ct));
    }

    [Fact]
    public void TheReadIsNotAudited_TheSetIs_AndACloudVisitorMayOnlyRead()
    {
        Assert.True(AuditLog.IsReadOnly("app.membersSort", new JsonObject()));
        Assert.False(AuditLog.IsReadOnly("app.setMembersSort", Set("name", "asc")));
        Assert.False(AuditLog.IsReadOnly("app.setMembersSort", Clear()));
        // A full viewer reads and keeps it; a Visitor reads it only.
        Assert.Null(RemoteAccess.Refusal("app.membersSort", null, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.setMembersSort", Set("name", "asc"), RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.setMembersSort", Clear(), RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal("app.membersSort", null, RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setMembersSort", Set("name", "asc"), RemoteAccess.Read));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("app.setMembersSort", Clear(), RemoteAccess.Read));
    }
}
