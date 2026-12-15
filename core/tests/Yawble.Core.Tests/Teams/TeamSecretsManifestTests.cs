using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Credentials;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// teams.secretsManifest (the names a team needs re-entered on another computer) and connections.uid (0103), through the
/// real RpcDispatcher and UiRpc: variable names without values, the Connections the team reaches with their field names and
/// uid, the agent CLIs of its members. A credential store that fails on every read proves the call reads nothing from it.
/// </summary>
public class TeamSecretsManifestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Secret = "sk-live-NEVER-SHOWN-123456";

    /// <summary>A store that fails on any read and counts how often one was tried.</summary>
    private sealed class FailOnReadStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _items = [];
        public bool Armed { get; set; }
        public int Reads { get; private set; }
        public string Kind => "memory";
        public string? Get(string key)
        {
            if (!Armed) return _items.GetValueOrDefault(key);
            Reads++;
            throw new CredentialStoreException("a read must not happen");
        }
        public void Set(string key, string value) => _items[key] = value;
        public bool Delete(string key) => _items.Remove(key);
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public FailOnReadStore Store { get; } = new();
        public ConnectionService Connections { get; private set; } = null!;
        public long Alpha { get; private set; }
        public long Beta { get; private set; }

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString), new ScriptedRunner(),
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            await rig.Engine.AddMemberAsync("Beta", "Bo", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var policies = new PolicyStore(rig.Db.ConnectionString);
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, policies, new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: new AuditLog(rig.Db.ConnectionString));
            rig.Connections = new ConnectionService(rig.Store, rig.Db.ConnectionString);
            var teams = await rig.Engine.TeamsAsync(Ct);
            rig.Alpha = teams.Single(t => t.Name == "Alpha").Id;
            rig.Beta = teams.Single(t => t.Name == "Beta").Id;
            return rig;
        }

        public async Task<JsonObject> Manifest(long teamId, Actor? actor = null) =>
            (await Rpc.DispatchAsAsync(actor ?? Actor.Window, "teams.secretsManifest", new JsonObject { ["teamId"] = teamId }, Ct))!.AsObject();

        public void Sql(string sql, params (string, object)[] args)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
            cmd.ExecuteNonQuery();
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static List<string> Names(JsonNode? list) => list!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    [Fact]
    public async Task ANewTeam_HasAnEmptyManifest()
    {
        await using var rig = await Rig.StartAsync();
        var m = await rig.Manifest(rig.Alpha);
        Assert.Empty(m["env"]!.AsArray());
        Assert.Empty(m["connections"]!.AsArray());
        Assert.Equal(["env", "connections", "agentClis"], m.Select(p => p.Key));
    }

    [Fact]
    public async Task Names_OfVariables_Connections_AndCliss_AreListed_AndNoValueAppears()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Engine.SetTeamEnvAsync("Alpha", [new("ZED", Secret), new("api_token", Secret)], Ct);
        var conn = rig.Connections.Save(null, "Billing", [new("token", "API key", true, null), new("user", "User", false, "billing-user-name")], new Dictionary<string, string> { ["token"] = Secret });
        var other = rig.Connections.Save(null, "Other", [new("token", "Key", true, null)], new Dictionary<string, string> { ["token"] = Secret });
        rig.Sql($"INSERT INTO apis (id, name, base_url, connection_id, created_at, updated_at) VALUES (1, 'bill', 'https://b.example', {conn.Id}, 'x', 'x'), (2, 'oth', 'https://o.example', {other.Id}, 'x', 'x');");
        rig.Sql($"INSERT INTO api_teams (api_id, team_id) VALUES (1, {rig.Alpha}), (2, {rig.Beta});");
        rig.Store.Armed = true;

        var m = await rig.Manifest(rig.Alpha);

        Assert.Equal(["api_token", "ZED"], Names(m["env"]));
        var c = Assert.Single(m["connections"]!.AsArray())!.AsObject();
        Assert.Equal("Billing", c["name"]!.GetValue<string>());
        Assert.Equal("secret", c["kind"]!.GetValue<string>());
        Assert.True(Guid.TryParse(c["uid"]!.GetValue<string>(), out var uid) && uid.Version == 7);
        var fields = c["fields"]!.AsArray().Select(f => f!.AsObject()).ToList();
        Assert.Equal(["token", "user"], fields.Select(f => f["key"]!.GetValue<string>()));
        Assert.Equal([true, false], fields.Select(f => f["secret"]!.GetValue<bool>()));
        Assert.All(m["agentClis"]!.AsArray(), n => Assert.False(string.IsNullOrEmpty(n!.GetValue<string>())));
        Assert.DoesNotContain(Secret, m.ToJsonString());
        Assert.DoesNotContain("billing-user-name", m.ToJsonString()); // not even a non-secret field's value
        // The other team reaches the other Connection only.
        Assert.Equal("Other", (await rig.Manifest(rig.Beta))["connections"]![0]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task AConnectionOfferedToEveryTeam_AndOneBoundToAHostTask_AreListed()
    {
        await using var rig = await Rig.StartAsync();
        var a = rig.Connections.Save(null, "Everyone", [new("token", "Key", true, null)], new Dictionary<string, string> { ["token"] = Secret });
        var b = rig.Connections.Save(null, "ByTask", [new("token", "Key", true, null)], new Dictionary<string, string> { ["token"] = Secret });
        rig.Sql($"INSERT INTO apis (id, name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES (1, 'all', 'https://a.example', {a.Id}, 1, 'x', 'x');");
        var host = await rig.Engine.TeamsAsync(Ct);
        rig.Sql($"INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, created_at, updated_at, env_from_connections) VALUES ({rig.Beta}, 't', 'r', 'p', '[]', '.', 60, '[]', '[]', 'files', 'x', 'x', '[{{\"name\":\"K\",\"connectionId\":{b.Id},\"field\":\"token\",\"connectionName\":\"ByTask\"}}]');");
        Assert.Equal(2, host.Count);
        var m0 = await rig.Manifest(rig.Beta);
        Assert.Equal(["ByTask", "Everyone"], m0["connections"]!.AsArray().Select(n => n!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task NoCredentialStoreReadHappens_ForAnyCaller()
    {
        await using var rig = await Rig.StartAsync();
        rig.Connections.Save(null, "Billing", [new("token", "API key", true, null)], new Dictionary<string, string> { ["token"] = Secret });
        rig.Sql($"INSERT INTO apis (id, name, base_url, connection_id, enabled_all, created_at, updated_at) VALUES (1, 'bill', 'https://b.example', (SELECT id FROM connections), 1, 'x', 'x');");
        rig.Store.Armed = true;
        foreach (var actor in new[] { Actor.Window, Actor.CloudViewer("vera", RemoteAccess.Read), Actor.CloudViewer("ines") })
        {
            var m = await rig.Manifest(rig.Alpha, actor);
            Assert.Equal("Billing", m["connections"]![0]!["name"]!.GetValue<string>());
        }
        Assert.Equal(0, rig.Store.Reads);
    }

    [Fact]
    public async Task ANewConnection_GetsAUid_AndEveryOneIsDistinct()
    {
        await using var rig = await Rig.StartAsync();
        rig.Connections.Save(null, "One", [new("token", "Key", true, null)], new Dictionary<string, string> { ["token"] = "a" });
        rig.Connections.Save(null, "Two", [new("token", "Key", true, null)], new Dictionary<string, string> { ["token"] = "b" });
        var uids = Uids(rig.Db.ConnectionString);
        Assert.Equal(2, uids.Count);
        Assert.Equal(2, uids.Distinct().Count());
        Assert.All(uids, u => Assert.Equal(16, u!.Length));
    }

    [Fact]
    public async Task TheBackfill_GivesEveryExistingConnectionAUid_AndKeepsOnesAlreadySet()
    {
        await using var rig = await Rig.StartAsync();
        rig.Connections.Save(null, "Kept", [new("token", "Key", true, null)], new Dictionary<string, string> { ["token"] = "a" });
        var keptUid = FirstUid(rig.Db.ConnectionString);
        rig.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Old1', 'k1', 'secret', '[]', '2025-03-01T10:00:00.0000000Z', 'x'), ('Old2', 'k2', 'secret', '[]', 'not a time', 'x');");
        var before = Uids(rig.Db.ConnectionString).Count(u => u is not null);
        Assert.Equal(1, before);

        using (var c = new SqliteConnection(rig.Db.ConnectionString))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            ConnectionUids.Backfill(c, tx);
            tx.Commit();
        }

        var uids = Uids(rig.Db.ConnectionString);
        Assert.Equal(3, uids.Count(u => u is { Length: 16 }));
        Assert.Equal(3, uids.Select(u => Convert.ToHexString(u!)).Distinct().Count());
        Assert.Equal(Convert.ToHexString(keptUid!), Convert.ToHexString(FirstUid(rig.Db.ConnectionString)!));
        Assert.Equal(7, ConnectionUids.Of(uids[1]!).Version);
    }

    [Fact]
    public void TheRouteIsARead_ForEveryViewer_AndAudited_AsAReadOnlyCall()
    {
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["teams.secretsManifest"]);
        Assert.Null(RemoteAccess.Refusal("teams.secretsManifest", new JsonObject { ["teamId"] = 1 }, RemoteAccess.Read));
        Assert.True(AuditLog.IsReadOnly("teams.secretsManifest"));
    }

    private static List<byte[]?> Uids(string cs)
    {
        using var c = new SqliteConnection(cs);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT uid FROM connections ORDER BY id;";
        using var r = cmd.ExecuteReader();
        var list = new List<byte[]?>();
        while (r.Read()) list.Add(r.IsDBNull(0) ? null : (byte[])r[0]);
        return list;
    }

    private static byte[]? FirstUid(string cs) => Uids(cs)[0];
}
