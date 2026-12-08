using System.Globalization;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// Migration 0093: Manager cards left in Needs You after their deliverable ended move to Done, with one trail line and a
/// Was done timeline line; every other card is left as it was. The database is built with every migration up to 0092
/// (as the app left it), seeded, then brought up to date. Fakes only: a temp SQLite file.
/// </summary>
public sealed class StaleManagerCardsMigrationTests : IDisposable
{
    private const string Migration = "0093_stale_manager_cards";
    private const string TrailText = "Moved to Done by the board clean-up because its deliverable had ended.";
    private const string EndAt = "2026-11-01T10:00:00.0000000+00:00";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0093-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // deliverables: 100 completed, 200 closed, 250 expired, 300 open (never ended), 400 ended then told again (reopened);
    // 999 has no messages at all
    private void Seed()
    {
        AtSchema0092();
        using var c = Open();
        Exec(c, "PRAGMA foreign_keys=ON;");
        Exec(c, $"""
            INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'then'), (2, 'Beta', 'then');
            INSERT INTO members (id, team_id, name, role, created_at) VALUES
                (10, 1, 'Manager', 'manager', 'then'), (11, 1, 'Ada', 'member', 'then'), (20, 2, 'Boss', 'manager', 'then');

            INSERT INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES
                (100, 'person.request', '{"{}"}', 'you', 100, 0, '2026-10-01T09:00:00.0000000+00:00'),
                (101, 'agent.instruction.Alpha/Manager', '{"{}"}', 'you', 100, 1, '2026-10-01T09:00:01.0000000+00:00'),
                (102, 'deliverable.completed', '{"{}"}', 'Alpha/Manager', 100, 2, '{EndAt}'),
                (200, 'person.request', '{"{}"}', 'you', 200, 0, '2026-10-02T09:00:00.0000000+00:00'),
                (201, 'agent.instruction.Alpha/Manager', '{"{}"}', 'you', 200, 1, '2026-10-02T09:00:01.0000000+00:00'),
                (202, 'deliverable.closed', '{"{}"}', 'you', 200, 2, '2026-12-01T12:00:00.0000000+00:00'),
                (250, 'person.request', '{"{}"}', 'you', 250, 0, '2026-10-03T09:00:00.0000000+00:00'),
                (251, 'deliverable.expired', '{"{}"}', 'host', 250, 1, '2026-10-06T09:00:00.0000000+00:00'),
                (300, 'person.request', '{"{}"}', 'you', 300, 0, '2026-12-07T09:00:00.0000000+00:00'),
                (301, 'agent.instruction.Alpha/Manager', '{"{}"}', 'you', 300, 1, '2026-12-07T09:00:01.0000000+00:00'),
                (400, 'person.request', '{"{}"}', 'you', 400, 0, '2026-11-03T09:00:00.0000000+00:00'),
                (401, 'deliverable.completed', '{"{}"}', 'Alpha/Manager', 400, 1, '2026-11-04T09:00:00.0000000+00:00'),
                (402, 'agent.instruction.Alpha/Manager', '{"{}"}', 'you', 400, 2, '2026-11-05T09:00:00.0000000+00:00');
            INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr, first_member)
            SELECT correlation_id, min(occurred_at), max(occurred_at), count(*), max(seq),
                   max(CASE WHEN type IN ('deliverable.completed', 'deliverable.closed', 'deliverable.expired') THEN seq END),
                   max(CASE WHEN type LIKE 'agent.instruction.%' THEN seq END),
                   min(CASE WHEN instr(source, '/') > 0 THEN seq END)
              FROM messages GROUP BY correlation_id;
            """);

        // id, member, status, lane, placed, deliverable, updated_at, timeline_rebuild
        Card(c, 1, "Manager", "failed", "blocked", 0, "100", "2026-12-05T08:00:00.0000000+00:00", 0);   // completed: moves
        Card(c, 2, "manager", "blocked", "blocked", 0, "200", "2026-11-20T08:00:00.0000000+00:00", 0);  // closed: moves
        Card(c, 3, "Manager", "failed", "blocked", 0, "999", "2026-11-21T08:00:00.0000000+00:00", 0);   // missing: moves
        Card(c, 4, "boss", "needs-decision", "blocked", 0, "NULL", "2026-11-22T08:00:00.0000000+00:00", 0, team: "Beta"); // no deliverable: moves
        Card(c, 5, "Manager", "failed", "blocked", 0, "250", "2026-10-05T08:00:00.0000000+00:00", 1);   // expired, timeline from trail: moves
        Card(c, 11, "Manager", "failed", "blocked", 0, "300", "2026-12-07T10:00:00.0000000+00:00", 0);  // open
        Card(c, 12, "Manager", "blocked", "blocked", 0, "400", "2026-11-06T10:00:00.0000000+00:00", 0); // told again after its end
        Card(c, 13, "Ada", "blocked", "blocked", 0, "100", "2026-12-05T08:00:00.0000000+00:00", 0);     // a member's card
        Card(c, 14, "Manager", "done", "done", 0, "100", "2026-11-01T10:00:00.0000000+00:00", 0);       // already Done
        Card(c, 15, "Manager", "failed", "blocked", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);  // placed by a person
        Card(c, 16, "Manager", "failed", "in-progress", 0, "100", "2026-12-05T08:00:00.0000000+00:00", 0); // another lane
        Card(c, 17, "Ada", "failed", "blocked", 0, "NULL", "2026-12-05T08:00:00.0000000+00:00", 0, team: "Beta"); // not Beta's Manager
    }

    private static void Card(SqliteConnection c, long id, string member, string status, string lane, int placed, string deliverable, string updated,
        int rebuild, string team = "Alpha")
    {
        Exec(c, $"""
            INSERT INTO board_cards (id, team, member, title, status, lane, placed, deliverable, created_at, updated_at, timeline_rebuild)
            VALUES ({id}, '{team}', '{member}', 'card {id}', '{status}', '{lane}', {placed}, {deliverable}, '2026-10-01T09:00:00.0000000+00:00', '{updated}', {rebuild});
            INSERT INTO board_trail (card_id, at, source, kind, text) VALUES ({id}, '2026-10-01T09:00:00.0000000+00:00', 'you', 'told', 'work {id}');
            """);
        if (rebuild == 0)
            Exec(c, $"""
                INSERT INTO board_timeline (card_id, deliverable, member, kind, at, category, done)
                VALUES ({id}, {deliverable}, '{member}', 'state', '{updated}', '{TimeCategories.OfState(member, status, lane)}', {(lane == "done" ? 1 : 0)});
                """);
    }

    [Fact]
    public void StaleManagerCards_MoveToDone_WithATrailLineAndAWasDoneLine()
    {
        Seed();
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);
        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));
        var after = DateTimeOffset.UtcNow.AddSeconds(5);

        // updated_at: the later of the card's own time and its deliverable's end
        var expected = new Dictionary<long, string>
        {
            [1] = "2026-12-05T08:00:00.0000000+00:00",
            [2] = "2026-12-01T12:00:00.0000000+00:00",
            [3] = "2026-11-21T08:00:00.0000000+00:00",
            [4] = "2026-11-22T08:00:00.0000000+00:00",
            [5] = "2026-10-06T09:00:00.0000000+00:00",
        };
        var store = new BoardStore(Cs);
        foreach (var (id, updated) in expected)
        {
            Assert.Equal($"done|done|{updated}", Row($"SELECT status, lane, updated_at FROM board_cards WHERE id = {id};"));
            var trail = store.Trail(id);
            Assert.Equal(2, trail.Count);
            Assert.Equal(("board", "done", TrailText), (trail[1].Source, trail[1].Kind, trail[1].Text));
            var at = BoardStore.Time(trail[1].At);
            Assert.InRange(at, before, after);
            Assert.Equal(trail[1].At, at.ToString("O", CultureInfo.InvariantCulture)); // the app's own format

            var last = store.Timeline(id).Last(l => l.Kind == "state");
            Assert.Equal((TimeCategories.WasDone, true), (last.Category, last.Done));
        }
        // the Was done line is at the card's new time, once, beside the line it had
        for (var id = 1; id <= 4; id++)
        {
            var states = store.Timeline(id).Where(l => l.Kind == "state").ToList();
            Assert.Equal(2, states.Count);
            Assert.Contains(states[0].Category, new[] { TimeCategories.Blocked, TimeCategories.WaitingOnYou });
            Assert.Equal(expected[id], states[1].At);
            Assert.Equal(id == 4 ? "boss" : id == 2 ? "manager" : "Manager", states[1].Member);
            Assert.False(states[1].Rebuilt);
        }
        // card 5's timeline came from its trail, which now ends in Done
        Assert.All(store.Timeline(5), l => Assert.True(l.Rebuilt));

        Assert.Equal(TimeCategories.WasDone, TimeCategories.OfState("Manager", store.Card(1)!.Status, store.Card(1)!.Lane));
    }

    [Fact]
    public void OtherCards_AreLeftAsTheyWere()
    {
        Seed();
        long[] untouched = [11, 12, 13, 14, 15, 16, 17];
        var cards = untouched.ToDictionary(id => id, id => Row($"SELECT * FROM board_cards WHERE id = {id};"));
        var lines = Count("board_timeline");

        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));

        foreach (var id in untouched)
        {
            Assert.Equal(cards[id], Row($"SELECT * FROM board_cards WHERE id = {id};"));
            Assert.Equal(1L, Scalar($"SELECT count(*) FROM board_trail WHERE card_id = {id};"));
            Assert.Equal(1L, Scalar($"SELECT count(*) FROM board_timeline WHERE card_id = {id};"));
        }
        // only the four moved cards with a timeline got a line; card 5 gets its own from the trail
        Assert.Equal(lines + 4, Count("board_timeline"));
        Assert.Equal(5L, Scalar($"SELECT count(*) FROM board_trail WHERE kind = 'done';"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM sqlite_temp_master WHERE name = 'stale_0093';"));
    }

    [Fact]
    public void ABoardWithNothingStale_IsUnchanged()
    {
        AtSchema0092();
        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));
        Assert.Equal(0L, Count("board_cards"));
        Assert.Equal(0L, Count("board_trail"));
        Assert.Equal(1L, Scalar($"SELECT count(*) FROM schema_migrations WHERE name = '{Migration}';"));
    }

    /// <summary>
    /// A database as the app at 0092 left it. 0093 changes no table, only rows: the migrator builds today's schema on the
    /// empty file (0093 finds no card there) and 0093 is then marked not applied, so the next Migrate runs it alone.
    /// </summary>
    private void AtSchema0092()
    {
        Assert.Contains(Migration, SchemaMigrator.Available);
        SchemaMigrator.Migrate(Cs);
        using var c = Open();
        Exec(c, $"DELETE FROM schema_migrations WHERE name = '{Migration}';");
    }

    private long Count(string table) => Scalar($"SELECT count(*) FROM {table};");

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(Cs);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private long Scalar(string sql)
    {
        using var c = Open();
        return (long)Scalar(c, sql)!;
    }

    /// <summary>One row's columns joined with '|' (NULL as "null"), so a whole row is compared at once.</summary>
    private string Row(string sql)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read(), $"no row: {sql}");
        return string.Join('|', Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)));
    }
}
