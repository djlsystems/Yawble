using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Connections;

/// <summary>
/// The mark on a Connection that a team move made (connections.made_by_move): set by the move's insert, backfilled by the migration, kept by every
/// save except the person's own and a completed sign-in, and read by the restore of a move's secrets by name. Fakes only: a temp database and an
/// in-memory credential store.
/// </summary>
public sealed class ConnectionMoveMarkTests : IDisposable
{
    private const string Value = "value-distinct-for-the-mark-1";
    private const string Other = "value-distinct-for-the-mark-2";

    private readonly TempDb _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0125-").FullName;
    private readonly MemoryCredentialStore _store = new();
    private readonly ConnectionService _svc;

    public ConnectionMoveMarkTests() => _svc = new ConnectionService(_store, _db.ConnectionString);

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static IReadOnlyList<ConnectionField> Twilio => [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null)];

    private (long Id, byte[] Uid) Made(string name, string moveId = "move-a")
    {
        using var c = Db.Open(_db.ConnectionString);
        using var tx = c.BeginTransaction();
        var made = _svc.CreateForMove(tx, moveId, name, "secret", Twilio) ?? throw new InvalidOperationException("name taken");
        tx.Commit();
        return made;
    }

    private string? MarkOf(long id)
    {
        using var c = Db.Open(_db.ConnectionString);
        return c.Scalar("SELECT made_by_move FROM connections WHERE id = $i;", ("$i", id)) as string;
    }

    [Fact]
    public void CreateForMove_SetsTheMark_InItsOwnInsert_AndAPersonsConnectionHasNone()
    {
        var (id, _) = Made("Twilio", "move-a");
        Assert.Equal("move-a", MarkOf(id));
        Assert.True(_svc.MadeByMove(id));
        var own = _svc.Save(null, "Mine", Twilio, new Dictionary<string, string> { ["token"] = Value });
        Assert.Null(MarkOf(own.Id));
        Assert.False(_svc.MadeByMove(own.Id));
        Assert.Throws<ArgumentException>(() =>
        {
            using var c = Db.Open(_db.ConnectionString);
            using var tx = c.BeginTransaction();
            _svc.CreateForMove(tx, " ", "Other", "secret", Twilio);
        });
    }

    [Fact]
    public void TheMark_NeverReachesTheView()
    {
        var (id, _) = Made("Twilio", "move-a-secret-id");
        var shown = System.Text.Json.JsonSerializer.Serialize(_svc.Get(id));
        Assert.DoesNotContain("move-a-secret-id", shown);
        Assert.DoesNotContain("made_by_move", shown, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(typeof(ConnectionView).GetProperties().Select(p => p.Name).Order(), ["Fields", "Id", "Kind", "Name", "Status", "StatusReason", "TestedAt", "UsedBy"]);
    }

    [Fact]
    public void TheMoveOwnSecretWrite_ATokenRefreshAndATest_KeepTheMark()
    {
        var (id, _) = Made("Twilio");
        // the move's own write of its secret, and a refresh that keeps the status: a save that does not ask to take over
        _svc.Save(id, "Twilio", Twilio, new Dictionary<string, string> { ["token"] = Value });
        Assert.Equal("move-a", MarkOf(id));
        _svc.Save(id, "Twilio", Twilio, new Dictionary<string, string> { ["token"] = Other }, keepStatus: true);
        Assert.Equal("move-a", MarkOf(id));
        // a test result
        _svc.MarkStatus(id, "works", null);
        Assert.Equal("move-a", MarkOf(id));
        Assert.Equal(Other, _svc.Secrets(id)["token"]);
    }

    [Fact]
    public void ThePersonsOwnSave_ClearsTheMark_InTheSameSave_AndAFailedSaveClearsNothing()
    {
        var (id, _) = Made("Twilio");
        // a save that fails (a needed secret is missing for a new field) rolls back, mark included
        var withNew = new List<ConnectionField>(Twilio) { new("extra", "Extra", true, null) };
        Assert.Throws<ArgumentException>(() => _svc.Save(id, "Twilio", withNew, new Dictionary<string, string>(), takeOver: true));
        Assert.Equal("move-a", MarkOf(id));

        _svc.Save(id, "Twilio", Twilio, new Dictionary<string, string>(), takeOver: true);
        Assert.Null(MarkOf(id));
        Assert.False(_svc.MadeByMove(id));
        // and it stays gone
        _svc.Save(id, "Twilio", Twilio, new Dictionary<string, string> { ["token"] = Value });
        Assert.Null(MarkOf(id));
    }

    [Fact]
    public void TheMark_SurvivesTheRecordOfTheMove_DismissAndFourteenDays()
    {
        var clock = new FixedTime(DateTimeOffset.Parse("2026-12-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var created = new TeamMoveCreated(_db.ConnectionString, _svc, clock);
        var (id, uid) = Made("Twilio");
        using (var c = Db.Open(_db.ConnectionString))
            c.Exec("INSERT INTO move_created (move_id, type, row_id, row_uid, name, made_at, fingerprint) VALUES ('move-a', 'connection', $i, $u, 'Twilio', 'now', 'f');", ("$i", id), ("$u", uid));
        Assert.Equal(1, created.Drop("move-a"));   // the notes dismissed
        Assert.Equal("move-a", MarkOf(id));

        var (id2, uid2) = Made("Twilio 2", "move-b");
        using (var c = Db.Open(_db.ConnectionString))
            c.Exec("INSERT INTO move_created (move_id, type, row_id, row_uid, name, made_at, fingerprint) VALUES ('move-b', 'connection', $i, $u, 'Twilio 2', 'now', 'f');", ("$i", id2), ("$u", uid2));
        clock.Now = clock.Now.AddDays(15);
        Assert.True(created.DropIfExpired("move-b", DateTimeOffset.Parse("2026-12-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal("move-b", MarkOf(id2));
        Assert.True(_svc.MadeByMove(id));
        Assert.True(_svc.MadeByMove(id2));
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ------------------------------------------------------------------ the migration

    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void TheMigration_FillsTheMark_ForARowNamedByMoveCreated_WhereIdAndUidMatch_AndNoOther()
    {
        using (var c = new SqliteConnection(Cs))
        {
            c.Open();
            Exec(c, "CREATE TABLE schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
            foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0125") < 0))
            {
                using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
                var sql = new StreamReader(stream).ReadToEnd();
                Exec(c, sql.Contains(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal) ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
                Exec(c, "BEGIN;" + sql + ";COMMIT;");
                Exec(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 'then');");
            }
            Exec(c, "PRAGMA foreign_keys=ON;");
            const string fields = "'[]'";
            Exec(c, $"""
                INSERT INTO connections (id, name, store_key, kind, fields, status, created_at, updated_at, uid) VALUES
                    (1, 'Matches', 'k1', 'secret', {fields}, 'untested', 't', 't', x'00000000000000000000000000000001'),
                    (2, 'OtherUid', 'k2', 'secret', {fields}, 'untested', 't', 't', x'00000000000000000000000000000002'),
                    (3, 'NotRecorded', 'k3', 'secret', {fields}, 'untested', 't', 't', x'00000000000000000000000000000003'),
                    (4, 'AnApiRow', 'k4', 'secret', {fields}, 'untested', 't', 't', x'00000000000000000000000000000004');
                INSERT INTO move_created (move_id, type, row_id, row_uid, name, made_at, fingerprint) VALUES
                    ('move-one', 'connection', 1, x'00000000000000000000000000000001', 'Matches', 't', 'f'),
                    ('move-two', 'connection', 2, x'0000000000000000000000000000FFFF', 'OtherUid', 't', 'f'),
                    ('move-three', 'api', 4, NULL, 'AnApiRow', 't', 'f');
                """);
        }

        SchemaMigrator.Migrate(Cs);

        using var d = new SqliteConnection(Cs);
        d.Open();
        using var cmd = d.CreateCommand();
        cmd.CommandText = "SELECT name, made_by_move FROM connections ORDER BY id;";
        using var r = cmd.ExecuteReader();
        var got = new List<string>();
        while (r.Read()) got.Add(r.GetString(0) + "=" + (r.IsDBNull(1) ? "none" : r.GetString(1)));
        Assert.Equal(["Matches=move-one", "OtherUid=none", "NotRecorded=none", "AnApiRow=none"], got);
    }

    // ------------------------------------------------------------------ the person's own save, through the screen's RPC

    [Fact]
    public async Task APersonsSave_ThroughTheConnectionRpc_ClearsTheMark()
    {
        var engine = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        await using var integrations = new Yawble.Core.Integrations.IntegrationService(_db.ConnectionString, engine, connections: _svc);
        engine.Integrations = integrations;
        var (id, _) = Made("Twilio");
        _svc.MarkStatus(id, "works", null);
        Assert.Equal("move-a", MarkOf(id));

        await integrations.DispatchAsync("integrations.connectionSave", new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = id, ["name"] = "Twilio",
            ["fields"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject { ["key"] = "sid", ["label"] = "Account SID", ["secret"] = false, ["value"] = "ACvalue" },
                new System.Text.Json.Nodes.JsonObject { ["key"] = "token", ["label"] = "Auth token", ["secret"] = true }),
            ["secrets"] = new System.Text.Json.Nodes.JsonObject { ["token"] = Value },
        }, TestContext.Current.CancellationToken);
        Assert.Null(MarkOf(id));
        Assert.Equal(Value, _svc.Secrets(id)["token"]);
        await engine.DisposeAsync();
    }

    // ------------------------------------------------------------------ the restore by name

    private sealed class Rig : IDisposable
    {
        public TempDb Db = new();
        public MemoryCredentialStore Creds = new();
        public ConnectionService Conns;
        public TeamSecrets Secrets;
        public List<string> Audit = [];
        public long TeamId;

        public Rig()
        {
            Db.WithTeams("Alpha");
            var store = new BusStore(Db.ConnectionString);
            Conns = new ConnectionService(Creds, Db.ConnectionString);
            Secrets = new TeamSecrets(store, new TeamEnvVault(Creds), Conns, Audit.Add);
            TeamId = 1;
        }

        public void Dispose() => Db.Dispose();
    }

    private static long Plant(Rig r, string name)
    {
        using var c = Yawble.Core.Storage.Db.Open(r.Db.ConnectionString);
        using var tx = c.BeginTransaction();
        var made = r.Conns.CreateForMove(tx, "move-hostile", name, "secret", Twilio) ?? throw new InvalidOperationException();
        tx.Commit();
        return made.Id;
    }

    [Fact]
    public void RestoreByName_ViaAMove_GivesAMarkedConnectionNothing_AndListsItsItemsToSetAgain_UntilThePersonTakesItOver()
    {
        using var r = new Rig();
        var id = Plant(r, "Twilio account");
        var items = new List<SecretItem> { new(SecretItem.ConnectionKind, "Twilio account", "token", Value) };

        var before = r.Secrets.Restore(r.TeamId, items, "ada", "old", TeamSecrets.ViaMove);
        Assert.Empty(before.Restored);
        Assert.Single(before.SetAgain);
        var again = Assert.Single(before.SetAgainItems);
        Assert.Equal(("Twilio account", "token"), (again.Name, again.Ref));
        Assert.Empty(r.Conns.Secrets(id));
        Assert.Empty(r.Creds.Keys);
        Assert.Contains(r.Audit, l => l.Contains("set again", StringComparison.Ordinal) && l.Contains("outside this computer's window", StringComparison.Ordinal));
        Assert.DoesNotContain(r.Audit, l => l.Contains(Value, StringComparison.Ordinal));

        // the person's own save takes it over: the same restore now writes
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window)) r.Conns.Save(id, "Twilio account", Twilio, new Dictionary<string, string>(), takeOver: true);
        var after = r.Secrets.Restore(r.TeamId, items, "ada", "old", TeamSecrets.ViaMove);
        Assert.Single(after.Restored);
        Assert.Empty(after.SetAgainItems);
        Assert.Equal(Value, r.Conns.Secrets(id)["token"]);
    }

    [Fact]
    public void RestoreByName_FromAFile_KeepsToday_AndAMarkedConnectionTakesTheSecret()
    {
        using var r = new Rig();
        var id = Plant(r, "Twilio account");
        var res = r.Secrets.Restore(r.TeamId, [new(SecretItem.ConnectionKind, "Twilio account", "token", Value)], "ada", "old", TeamSecrets.ViaFile);
        Assert.Single(res.Restored);
        Assert.Equal(Value, r.Conns.Secrets(id)["token"]);
    }

    [Fact]
    public void RestoreByName_ViaAMove_StillWritesIntoThePersonsOwnConnection()
    {
        using var r = new Rig();
        using var window = Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window);
        var own = r.Conns.Save(null, "Twilio account", Twilio, new Dictionary<string, string> { ["token"] = Other }).Id;
        var res = r.Secrets.Restore(r.TeamId, [new(SecretItem.ConnectionKind, "Twilio account", "token", Value)], "ada", "old", TeamSecrets.ViaMove);
        Assert.Single(res.Restored);
        Assert.Equal(Value, r.Conns.Secrets(own)["token"]);
    }
}
