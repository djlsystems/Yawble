using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Two computers for the tests of creating and undoing: a source that is seeded with rows (as a team that is moved away uses them) and a target
/// (a real database, a Connection service over an in-memory credential store, the moved team). The request is made from what the source really writes
/// (<see cref="TeamLinkSetup.Collect"/> and <see cref="TeamLinks.Collect"/>), so the package is not hand-made.
/// </summary>
internal sealed class MoveRig : IAsyncDisposable
{
    public const string MoveId = "move-test-0001";
    public const string At = "'2026-01-01', '2026-01-01'";

    public readonly TempDb SourceDb = new(pooled: true), TargetDb = new(pooled: true);
    public readonly MemoryCredentialStore SourceStore = new(), TargetStore = new();
    public readonly string Dir = Directory.CreateTempSubdirectory("yawble-move-").FullName;
    public BusEngine SourceEngine = null!, TargetEngine = null!;
    public ConnectionService TargetConnections = null!;
    public TeamLinkCreate Create = null!;
    public IntegrationService TargetIntegrations = null!;
    public TeamMoveCreated Created = null!;
    public long SourceTeam, TargetTeam;

    public static async Task<MoveRig> Start(CancellationToken ct)
    {
        var r = new MoveRig();
        r.SourceEngine = new BusEngine(new BusStore(r.SourceDb.ConnectionString) { AppDataRoot = r.Dir }, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        r.SourceTeam = await r.SourceEngine.CreateTeamAsync("Alpha", ct: ct);
        r.TargetEngine = new BusEngine(new BusStore(r.TargetDb.ConnectionString) { AppDataRoot = r.Dir }, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        r.TargetTeam = await r.TargetEngine.CreateTeamAsync("Moved", ct: ct);
        r.TargetConnections = new ConnectionService(r.TargetStore, r.TargetDb.ConnectionString);
        r.TargetIntegrations = new IntegrationService(r.TargetDb.ConnectionString, r.TargetEngine, connections: r.TargetConnections);
        r.Create = new TeamLinkCreate(r.TargetDb.ConnectionString, r.TargetConnections, integrations: r.TargetIntegrations);
        r.Created = new TeamMoveCreated(r.TargetDb.ConnectionString, r.TargetConnections, cleanup: r.TargetIntegrations);
        return r;
    }

    public async ValueTask DisposeAsync()
    {
        await TargetIntegrations.DisposeAsync();
        await SourceEngine.DisposeAsync();
        await TargetEngine.DisposeAsync();
        SourceDb.Dispose();
        TargetDb.Dispose();
        try { Directory.Delete(Dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ---- raw SQL on either database

    public static long Sql(TempDb db, string sql, params (string, object?)[] args)
    {
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql + "; SELECT last_insert_rowid();";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return (long)cmd.ExecuteScalar()!;
    }

    public static long Scalar(TempDb db, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(db.ConnectionString);
        return c.ScalarLong(sql, args);
    }

    public long Source(string sql, params (string, object?)[] args) => Sql(SourceDb, sql, args);

    public long Target(string sql, params (string, object?)[] args) => Sql(TargetDb, sql, args);

    public long TargetCount(string sql, params (string, object?)[] args) => Scalar(TargetDb, sql, args);

    // ---- seeding

    public long Conn(TempDb db, string name, string kind = "secret", string? fields = null) =>
        Sql(db, $"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ($n, $s, $k, $f, {At})",
            ("$n", name), ("$s", Guid.NewGuid().ToString("N")), ("$k", kind), ("$f", fields ?? "[]"));

    public long SrcConn(string name, string kind = "secret", string? fields = null) => Conn(SourceDb, name, kind, fields);

    public long SrcApi(string name, string baseUrl, long? connection = null, string kind = "http", string? auth = null, bool team = true)
    {
        var id = Source($"INSERT INTO apis (name, base_url, kind, connection_id, auth, created_at, updated_at) VALUES ($n, $b, $k, $c, $a, {At})",
            ("$n", name), ("$b", baseUrl), ("$k", kind), ("$c", connection), ("$a", auth));
        if (team) Source("INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t)", ("$i", id), ("$t", SourceTeam));
        return id;
    }

    public void SrcAction(long api, string path, string method = "GET", string route = "/x", string cls = "readonly") =>
        Source("INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($a, $p, 's', $m, $r, '{\"type\":\"object\"}', $c, 'method', 'r', '2026-01-01', '2026-01-01')",
            ("$a", api), ("$p", path), ("$m", method), ("$r", route), ("$c", cls));

    public long SrcMailbox(string name, long? connection = null)
    {
        var id = Source($"INSERT INTO email_integrations (name, connection_id, created_at, updated_at) VALUES ($n, $c, {At})", ("$n", name), ("$c", connection));
        Source("INSERT INTO email_integration_teams (email_id, team_id) VALUES ($i, $t)", ("$i", id), ("$t", SourceTeam));
        return id;
    }

    public long SrcMcp(string name, string command = "npx", string args = "[]", string? url = null, string env = "[]", long? connection = null)
    {
        var id = Source($"INSERT INTO mcp_servers (name, command, args, url, env, connection_id, transport, auth, created_at, updated_at) VALUES ($n, $c, $a, $u, $e, $k, '{(url is null ? "stdio" : "http")}', '{{\"type\":\"none\",\"header\":null}}', {At})",
            ("$n", name), ("$c", command), ("$a", args), ("$u", url), ("$e", env), ("$k", connection));
        Source("INSERT INTO mcp_server_teams (server_id, team_id) VALUES ($i, $t)", ("$i", id), ("$t", SourceTeam));
        return id;
    }

    public long SrcCli(string name)
    {
        var id = Source($"INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', $n, 0, {At})", ("$n", name));
        Source("INSERT INTO integration_teams (integration_id, team_id) VALUES ($i, $t)", ("$i", id), ("$t", SourceTeam));
        return id;
    }

    // ---- the package as the source writes it

    public LinkCreateRequest Request(IReadOnlyList<SecretItem>? secrets = null, string moveId = MoveId)
    {
        using var c = new SqliteConnection(SourceDb.ConnectionString);
        c.Open();
        var setup = TeamLinkSetup.Read(TeamLinkSetup.Collect(c, SourceTeam).Bytes);
        var links = TeamLinkMatch.Parse(TeamLinks.ToFileJson(TeamLinks.Collect(c, SourceTeam)), out _);
        return new LinkCreateRequest(moveId, TargetTeam, setup, links, secrets);
    }

    public LinkCreateResult Apply(IReadOnlyList<SecretItem>? secrets = null, Action<string>? checkpoint = null) => Create.Apply(Request(secrets), checkpoint);

    /// <summary>A request from entries made by hand (the reader would refuse some of them: the target checks again).</summary>
    public LinkCreateRequest Hand(params SetupEntry[] entries) =>
        new(MoveId, TargetTeam, new SetupData(entries, []), [], null);

    public static string FieldsJson(params (string Key, bool Secret, string? Value)[] fields) =>
        new JsonArray(fields.Select(f =>
        {
            var o = new JsonObject { ["key"] = f.Key, ["label"] = f.Key, ["secret"] = f.Secret };
            if (!f.Secret) o["value"] = f.Value ?? "";
            return (JsonNode?)o;
        }).ToArray()).ToJsonString();

    public static string MailFields(string address = "me@example.com", bool password = true) =>
        FieldsJson(("address", false, address), ("imapHost", false, "imap.example.com"), ("imapPort", false, "993"), ("smtpHost", false, "smtp.example.com"), ("smtpPort", false, "465"), ("user", false, address),
            ("password", password, null));
}
