using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Launch;
using Yawble.Core.Monitor;
using Yawble.Core.Scripts;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Storage;

/// <summary>
/// The tables that named their team only by its name get the team's id (0099): the backfill matches the name in any
/// letter case (and a "Team/Member" value by its team part), leaves a name no team has unlinked and counts it in the log;
/// the stores write the id on every insert (a statement that writes only the name gets it from the trigger); and every
/// read by team goes by the id, so the rows are still found when the name column is changed by hand, and under the new
/// name when the team itself is renamed. Fakes only: temp SQLite files.
/// </summary>
public sealed class TeamLinkTests : IDisposable
{
    private const string Migration = "0099_team_links";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0099-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ the database before 0099

    /// <summary>Every migration before 0099, applied as the migrator applies them, and recorded: the app's database before this step.</summary>
    internal static void MigrateBefore(string cs, string first)
    {
        Assert.Contains(first, SchemaMigrator.Available);
        using var c = new SqliteConnection(cs);
        c.Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        Exec(c, "CREATE TABLE IF NOT EXISTS schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
        foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, first) < 0))
        {
            using var stream = typeof(SchemaMigrator).Assembly.GetManifestResourceStream("Yawble.Core.Migrations." + name + ".sql")!;
            var sql = new StreamReader(stream).ReadToEnd();
            var keysOff = sql.StartsWith(SchemaMigrator.ForeignKeysOffMarker, StringComparison.Ordinal);
            Exec(c, keysOff ? "PRAGMA foreign_keys=OFF;" : "PRAGMA foreign_keys=ON;");
            using (var tx = c.BeginTransaction())
            {
                using (var cmd = c.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
                using (var rec = c.CreateCommand())
                {
                    rec.Transaction = tx;
                    rec.CommandText = "INSERT INTO schema_migrations (name, applied_at) VALUES ($n, 'then');";
                    rec.Parameters.AddWithValue("$n", name);
                    rec.ExecuteNonQuery();
                }
                tx.Commit();
            }
        }
        Exec(c, "PRAGMA foreign_keys=OFF;");
    }

    internal static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    private static List<long?> Ids(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<long?>();
        while (r.Read()) list.Add(r.IsDBNull(0) ? null : r.GetInt64(0));
        return list;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(Cs);
        c.Open();
        return c;
    }

    // ------------------------------------------------------------------ the backfill

    [Fact]
    public void TheBackfill_LinksEachNameInAnyCase_AndLeavesANameNoTeamHasUnlinked_AndLogsTheCounts()
    {
        MigrateBefore(Cs, Migration);
        using (var c = Open())
        {
            Exec(c, "PRAGMA foreign_keys=OFF;"); // a tell without its script run: only its team matters here
            Exec(c, """
                INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'then'), (2, 'beta', 'then');
                INSERT INTO board_cards (id, team, title, created_at, updated_at) VALUES
                    (1, 'Alpha', 'exact case', 't', 't'), (2, 'ALPHA', 'other case', 't', 't'), (3, 'Beta', 'other case', 't', 't'),
                    (4, 'Gone', 'no such team', 't', 't'), (5, 'alpha/Ada', 'team and member', 't', 't');
                INSERT INTO backlog_items (id, team, dispatched_team, title, position, created_at, updated_at) VALUES
                    (1, NULL, NULL, 'the person''s own', 1, 't', 't'), (2, 'alpha', 'BETA', 'dispatched', 2, 't', 't'),
                    (3, 'Gone', NULL, 'no such team', 3, 't', 't');
                INSERT INTO backlog_dispatches (item_id, team, deliverable, dispatched_at) VALUES (2, 'BETA', 7, 't'), (3, 'Gone', 8, 't');
                INSERT INTO code_events (id, kind, team, member, branch, sha, at, recorded_at) VALUES
                    (1, 'commit', 'Alpha', 'Ada', 'b', 's1', 't', 't'), (2, 'commit', 'gone', 'Ada', 'b', 's2', 't', 't');
                INSERT INTO deliverable_teams (team, deliverable) VALUES ('alpha', 7), ('beta', 7), ('gone', 8);
                INSERT INTO integration_calls (id, at, integration, team, member, args, decision) VALUES
                    (1, 't', 'gh', 'Beta', 'Beta/Bo', '[]', 'allowed'), (2, 't', 'gh', NULL, NULL, '[]', 'allowed');
                INSERT INTO concierge_conversations (id, title, cli, created_at, updated_at) VALUES ('c-1', 'chat', 'claude', 't', 't');
                INSERT INTO concierge_messages (id, conversation_id, role, text, at, team) VALUES
                    (1, 'c-1', 'user', 'hi', 't', NULL), (2, 'c-1', 'update', 'news', 't', 'alpha');
                INSERT INTO concierge_watches (id, conversation_id, team, what, since_seq, created_at, expires_at, state) VALUES
                    (1, 'c-1', 'Beta', 'the release', 0, 't', 't', 'active');
                INSERT INTO run_records (id, run_key, team, member, cli, kind, backend, started_at) VALUES
                    (1, 'r-1', 'Alpha', 'Ada', 'claude', 'headless', 'x', 't'), (2, 'r-2', '_concierge', 'c-1', 'claude', 'headless', 'x', 't');
                INSERT INTO script_tells (run_id, ordinal, fingerprint, deliverable, team, member) VALUES (33, 0, 'f', 7, 'BETA', 'Poller');
                """);
        }

        var lines = new List<string>();
        SchemaMigrator.Migrate(Cs, null, lines.Add);

        using var db = Open();
        Assert.Equal([1, 1, 2, null, 1], Ids(db, "SELECT team_id FROM board_cards ORDER BY id;"));
        Assert.Equal([null, 1, null], Ids(db, "SELECT team_id FROM backlog_items ORDER BY id;"));
        Assert.Equal([null, 2, null], Ids(db, "SELECT dispatched_team_id FROM backlog_items ORDER BY id;"));
        Assert.Equal([2, null], Ids(db, "SELECT team_id FROM backlog_dispatches ORDER BY id;"));
        Assert.Equal([1, null], Ids(db, "SELECT team_id FROM code_events ORDER BY id;"));
        Assert.Equal([1, 2, null], Ids(db, "SELECT team_id FROM deliverable_teams ORDER BY team;")); // stored lower-cased
        Assert.Equal([2, null], Ids(db, "SELECT team_id FROM integration_calls ORDER BY id;"));
        Assert.Equal([null, 1], Ids(db, "SELECT team_id FROM concierge_messages ORDER BY id;"));
        Assert.Equal([2], Ids(db, "SELECT team_id FROM concierge_watches ORDER BY id;"));
        Assert.Equal([1, null], Ids(db, "SELECT team_id FROM run_records ORDER BY id;"));
        Assert.Equal([2], Ids(db, "SELECT team_id FROM script_tells;"));
        // The names are kept as they were.
        Assert.Equal("ALPHA", Scalar(db, "SELECT team FROM board_cards WHERE id = 2;"));
        Assert.Equal("alpha/Ada", Scalar(db, "SELECT team FROM board_cards WHERE id = 5;"));
        Assert.Empty(Ids(db, "SELECT 1 FROM sqlite_temp_master;"));

        // One line per linked column; the person's own backlog item and the call made for no team are in neither count.
        Assert.Equal(TeamLink.Links.Count, lines.Count);
        Assert.Contains("team links: board_cards.team: 4 linked to their team, 1 name no team (left unlinked)", lines);
        Assert.Contains("team links: backlog_items.team: 1 linked to their team, 1 name no team (left unlinked)", lines);
        Assert.Contains("team links: backlog_items.dispatched_team: 1 linked to their team, 0 name no team (left unlinked)", lines);
        Assert.Contains("team links: deliverable_teams.team: 2 linked to their team, 1 name no team (left unlinked)", lines);
        Assert.Contains("team links: integration_calls.team: 1 linked to their team, 0 name no team (left unlinked)", lines);
        Assert.Contains("team links: concierge_messages.team: 1 linked to their team, 0 name no team (left unlinked)", lines);
        Assert.Contains("team links: run_records.team: 1 linked to their team, 1 name no team (left unlinked)", lines);
    }

    [Fact]
    public void TheBackfill_OnAnEmptyDatabase_LinksNothing_AndADatabaseMadeNewHasTheSameSchema()
    {
        MigrateBefore(Cs, Migration);
        var lines = new List<string>();
        SchemaMigrator.Migrate(Cs, null, lines.Add);
        Assert.All(lines, l => Assert.EndsWith(": 0 linked to their team, 0 name no team (left unlinked)", l));

        var fresh = $"Data Source={Path.Combine(_dir, "fresh.db")};Pooling=False";
        SchemaMigrator.Migrate(fresh);
        static List<string> Schema(string cs)
        {
            using var c = new SqliteConnection(cs);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT type || ' ' || name || ' ' || coalesce(sql, '') FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name;";
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        }
        Assert.Equal(Schema(fresh), Schema(Cs));
    }

    /// <summary>The backfill can match on the name in any case because two teams can never have names that differ only in case.</summary>
    [Fact]
    public void TwoTeamsWhoseNamesDifferOnlyInCase_CannotExist()
    {
        using var db = new TempDb();
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        Exec(c, "INSERT INTO teams (name, created_at) VALUES ('Alpha', 't');");
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO teams (name, created_at) VALUES ('ALPHA', 't');"));
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO teams (name, created_at) VALUES ('alpha', 't');"));
    }

    // ------------------------------------------------------------------ inserts write the id

    private sealed class Rig : IDisposable
    {
        public TempDb Db { get; } = new();
        public long Payments, Docs;

        public Rig()
        {
            using var c = Connection();
            Payments = (long)Scalar(c, "INSERT INTO teams (name, created_at) VALUES ('Payments', 't') RETURNING id;")!;
            Docs = (long)Scalar(c, "INSERT INTO teams (name, created_at) VALUES ('Docs', 't') RETURNING id;")!;
            Exec(c, "INSERT INTO concierge_conversations (id, title, cli, created_at, updated_at) VALUES ('c-1', 'chat', 'claude', 't', 't');");
            // Script runs for the tells to belong to (their script and use do not matter here).
            Exec(c, "PRAGMA foreign_keys=OFF;");
            Exec(c, "INSERT INTO script_runs (id, use_id, started_by, status, test, started_at) VALUES (9, 999, 'person', 'running', 0, 't'), (33, 999, 'person', 'running', 0, 't');");
        }

        public SqliteConnection Connection()
        {
            var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            return c;
        }

        public long? TeamIdOf(string sql)
        {
            using var c = Connection();
            return (long?)Scalar(c, sql);
        }

        public void Dispose() => Db.Dispose();
    }

    [Fact]
    public void EveryStore_WritesTheTeamId_ForTheNameInAnyCase_AndNoneForNoTeam()
    {
        using var rig = new Rig();
        var board = new BoardStore(rig.Db.ConnectionString);
        var card = board.AddCard("payments", "Ada", null, "Build it", "", "queued", Lanes.Todo, 42);
        Assert.Equal(rig.Payments, rig.TeamIdOf($"SELECT team_id FROM board_cards WHERE id = {card.Id};"));
        Assert.Equal("Payments", card.Team); // read through the id: the team's own name

        var mine = board.AddItem("Mine", "", null);
        Assert.Null(rig.TeamIdOf($"SELECT team_id FROM backlog_items WHERE id = {mine.Id};")); // the person's own backlog
        var item = board.AddItem("Theirs", "", "PAYMENTS");
        Assert.Equal(rig.Payments, rig.TeamIdOf($"SELECT team_id FROM backlog_items WHERE id = {item.Id};"));
        board.SaveItem(item with { DispatchedTeam = "docs", DispatchedDeliverable = 42, DispatchedAt = board.Now() });
        Assert.Equal(rig.Docs, rig.TeamIdOf($"SELECT dispatched_team_id FROM backlog_items WHERE id = {item.Id};"));
        Assert.Equal(rig.Payments, rig.TeamIdOf($"SELECT team_id FROM backlog_items WHERE id = {item.Id};"));
        board.SaveItem(board.Item(item.Id)! with { Team = null });
        Assert.Null(rig.TeamIdOf($"SELECT team_id FROM backlog_items WHERE id = {item.Id};")); // moved to the person's own backlog
        board.AddDispatch(item.Id, "docs", 42, "pat");
        Assert.Equal(rig.Docs, rig.TeamIdOf($"SELECT team_id FROM backlog_dispatches WHERE item_id = {item.Id};"));

        new CodeEvents(rig.Db.ConnectionString).Add([new CodeEvent(CodeEvent.Commit, "payments", "Ada", "members/ada", "abc", "m", [], DateTimeOffset.UtcNow)]);
        Assert.Equal(rig.Payments, rig.TeamIdOf("SELECT team_id FROM code_events WHERE sha = 'abc';"));

        var bus = rig.Db.OpenStore();
        bus.Append(new NewMessage(MessageTypes.InstructionPrefix + "Docs/Ada", "{}", "payments/Manager"));
        using (var c = rig.Connection())
            Assert.Equal([rig.Docs, rig.Payments], Ids(c, "SELECT team_id FROM deliverable_teams ORDER BY team;"));

        var runs = new RunRecordStore(rig.Db.ConnectionString);
        runs.Started("r-1", null, "PAYMENTS", "Ada", "claude", "headless", "x");
        runs.Started("r-2", null, "_concierge", "c-1", "claude", "headless", "x");
        Assert.Equal(rig.Payments, rig.TeamIdOf("SELECT team_id FROM run_records WHERE run_key = 'r-1';"));
        Assert.Null(rig.TeamIdOf("SELECT team_id FROM run_records WHERE run_key = 'r-2';")); // not a team: unlinked

        var concierge = new ConciergeStore(rig.Db.ConnectionString);
        var update = concierge.AddUpdate("c-1", "news", "docs", "done", null);
        Assert.Equal(rig.Docs, rig.TeamIdOf($"SELECT team_id FROM concierge_messages WHERE id = {update};"));
        var watch = concierge.AddWatch("c-1", "payments", null, "the release", false, 0, DateTimeOffset.UtcNow.AddDays(1));
        Assert.Equal(rig.Payments, rig.TeamIdOf($"SELECT team_id FROM concierge_watches WHERE id = {watch.Id};"));
        Assert.Equal("Payments", watch.Team);

        new ScriptStore(rig.Db.ConnectionString).TellSent(33, 0, "f", 42, "docs", "Poller");
        Assert.Equal(rig.Docs, rig.TeamIdOf("SELECT team_id FROM script_tells WHERE run_id = 33;"));
    }

    /// <summary>A statement that writes only the name (one written before 0099) still links its row; one that gives the id keeps it.</summary>
    [Fact]
    public void AnInsertOfTheNameAlone_GetsTheTeamId_AndAGivenIdStays()
    {
        using var rig = new Rig();
        using var c = rig.Connection();
        Exec(c, """
            INSERT INTO board_cards (team, title, created_at, updated_at) VALUES ('PAYMENTS', 'raw', 't', 't'), ('Nobody', 'raw', 't', 't');
            INSERT INTO backlog_items (team, dispatched_team, title, position, created_at, updated_at) VALUES ('docs', 'payments', 'raw', 1, 't', 't');
            INSERT INTO backlog_dispatches (item_id, team, deliverable, dispatched_at) VALUES (1, 'docs', 1, 't');
            INSERT INTO code_events (kind, team, member, branch, sha, at, recorded_at) VALUES ('commit', 'docs', 'Ada', 'b', 's', 't', 't');
            INSERT INTO deliverable_teams (team, deliverable) VALUES ('payments', 5);
            INSERT INTO integration_calls (at, integration, team, member, args, decision) VALUES ('t', 'gh', 'Docs', 'Docs/Ada', '[]', 'allowed');
            INSERT INTO concierge_messages (conversation_id, role, text, at, team) VALUES ('c-1', 'update', 'x', 't', 'payments');
            INSERT INTO concierge_watches (conversation_id, team, what, since_seq, created_at, expires_at, state) VALUES ('c-1', 'docs', 'w', 0, 't', 't', 'active');
            INSERT INTO run_records (run_key, team, member, cli, kind, backend, started_at) VALUES ('raw', 'docs', 'Ada', 'claude', 'headless', 'x', 't');
            INSERT INTO script_tells (run_id, ordinal, fingerprint, deliverable, team, member) VALUES (9, 0, 'f', 1, 'payments', 'Poller');
            """);
        Exec(c, $"INSERT INTO board_cards (team, team_id, title, created_at, updated_at) VALUES ('Payments', {rig.Docs}, 'given', 't', 't');");

        Assert.Equal([rig.Payments, null, rig.Docs], Ids(c, "SELECT team_id FROM board_cards ORDER BY id;"));
        Assert.Equal([rig.Docs], Ids(c, "SELECT team_id FROM backlog_items;"));
        Assert.Equal([rig.Payments], Ids(c, "SELECT dispatched_team_id FROM backlog_items;"));
        Assert.Equal([rig.Docs], Ids(c, "SELECT team_id FROM backlog_dispatches;"));
        Assert.Equal([rig.Docs], Ids(c, "SELECT team_id FROM code_events;"));
        Assert.Equal([rig.Payments], Ids(c, "SELECT team_id FROM deliverable_teams;"));
        Assert.Equal([rig.Docs], Ids(c, "SELECT team_id FROM integration_calls;"));
        Assert.Equal([rig.Payments], Ids(c, "SELECT team_id FROM concierge_messages;"));
        Assert.Equal([rig.Docs], Ids(c, "SELECT team_id FROM concierge_watches;"));
        Assert.Equal([rig.Docs], Ids(c, "SELECT team_id FROM run_records;"));
        Assert.Equal([rig.Payments], Ids(c, "SELECT team_id FROM script_tells;"));
    }

    // ------------------------------------------------------------------ reads go by the id

    private static void Seed(Rig rig, out long card, out long deliverable)
    {
        var board = new BoardStore(rig.Db.ConnectionString);
        card = board.AddCard("Payments", "Ada", null, "Build it", "", "queued", Lanes.Todo, 42).Id;
        board.AddCard("Docs", "Ada", null, "Write it", "", "queued", Lanes.Todo, 43);
        new CodeEvents(rig.Db.ConnectionString).Add([new CodeEvent(CodeEvent.Commit, "Payments", "Ada", "members/ada", "abc", "m", [], DateTimeOffset.UtcNow)]);
        new RunRecordStore(rig.Db.ConnectionString).Started("r-1", null, "Payments", "Ada", "claude", "headless", "x");
        var bus = rig.Db.OpenStore();
        deliverable = bus.Append(new NewMessage(MessageTypes.InstructionPrefix + "Payments/Ada", "{}", "person")).CorrelationId;
        new ConciergeStore(rig.Db.ConnectionString).AddWatch("c-1", "Payments", null, "the release", false, 0, DateTimeOffset.UtcNow.AddDays(1));
    }

    [Fact]
    public void ReadsByTeam_StillFindTheRows_AfterTheNameColumnIsChangedByHand()
    {
        using var rig = new Rig();
        Seed(rig, out var card, out var deliverable);
        using (var c = rig.Connection())
            foreach (var (table, name, _) in TeamLink.Links)
                Exec(c, $"UPDATE {table} SET {name} = 'Somebody else' WHERE {name} IS NOT NULL AND {name} NOT IN ('Docs', 'docs');");

        AssertFoundAs(rig, "payments", "Payments", card, deliverable);
    }

    [Fact]
    public void AfterTheTeamIsRenamed_ItsRowsAreFoundAndShownUnderTheNewName_AndTheOldNameFindsNothing()
    {
        using var rig = new Rig();
        Seed(rig, out var card, out var deliverable);
        using (var c = rig.Connection())
            Exec(c, $"UPDATE teams SET name = 'Ledger' WHERE id = {rig.Payments};");

        AssertFoundAs(rig, "LEDGER", "Ledger", card, deliverable);

        var board = new BoardStore(rig.Db.ConnectionString);
        Assert.Empty(board.Cards("Payments"));
        Assert.Empty(new RunRecordStore(rig.Db.ConnectionString).Recent("Payments", null, 10));
        Assert.Empty(new CodeEvents(rig.Db.ConnectionString).Read("Payments"));
        Assert.Empty(rig.Db.OpenStore().DeliverablesOf("Payments", 10));
        // A card added under the new name joins the team's other cards.
        board.AddCard("Ledger", "Bo", null, "More", "", "queued", Lanes.Todo, 44);
        Assert.Equal(2, board.Cards("ledger").Count);
    }

    private static void AssertFoundAs(Rig rig, string asked, string shown, long card, long deliverable)
    {
        var board = new BoardStore(rig.Db.ConnectionString);
        Assert.Equal([card], board.Cards(asked).Select(c => c.Id));
        Assert.Equal(shown, board.Card(card)!.Team);
        Assert.Equal(card, board.CardOf(asked, "ada", 42)!.Id);
        Assert.Equal(card, board.OpenCardOf(asked, "Ada")!.Id);
        Assert.Equal([card], board.ShownCards(asked, 200).Select(c => c.Id));

        var runs = new RunRecordStore(rig.Db.ConnectionString).Recent(asked, "Ada", 10);
        Assert.Equal(shown, Assert.Single(runs).Team);
        var events = new CodeEvents(rig.Db.ConnectionString).Read(asked);
        Assert.Equal(shown, Assert.Single(events).Team);
        Assert.Equal([deliverable], rig.Db.OpenStore().DeliverablesOf(asked, 10).Select(d => d.Id));
        Assert.Equal([deliverable], rig.Db.OpenStore().OpenDeliverablesOf(asked));
        Assert.Equal(shown, Assert.Single(new ConciergeStore(rig.Db.ConnectionString).ActiveWatches()).Team);
    }

    [Fact]
    public void DeletingATeamsCards_GoesByItsId_AfterItsOwnRowIsGone()
    {
        using var rig = new Rig();
        Seed(rig, out var card, out _);
        using (var c = rig.Connection())
            Exec(c, $"DELETE FROM teams WHERE id = {rig.Payments};");
        var board = new BoardStore(rig.Db.ConnectionString);
        Assert.Equal("Payments", board.Card(card)!.Team); // no team row: the name the card kept

        board.DeleteTeam(rig.Payments);

        Assert.Null(board.Card(card));
        Assert.Single(board.Cards()); // the other team's card stays
    }
}
