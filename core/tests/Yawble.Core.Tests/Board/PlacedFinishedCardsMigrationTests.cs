using System.Globalization;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Storage;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// Migration 0094: cards, placed or not, whose work finished (completed, handback, done) and whose deliverable ended, held in To
/// Do or In Progress, move to Done and are no longer placed, with one trail line and a Was done timeline line; every
/// other card is left as it was. The database is built with every migration up to 0093 (as the app left it), seeded,
/// then brought up to date. Fakes only: a temp SQLite file.
/// </summary>
public sealed class PlacedFinishedCardsMigrationTests : IDisposable
{
    private const string Migration = "0094_placed_finished_cards";
    private const string TrailText = "Moved to Done by the board clean-up because its work had finished and its deliverable had ended.";

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-0094-").FullName;
    private string Cs => $"Data Source={Path.Combine(_dir, "yawble.db")};Pooling=False";

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // deliverables: 100 completed, 200 closed, 250 expired, 300 open (never ended), 400 ended then told again (reopened);
    // 999 has no messages at all
    private void Seed()
    {
        AtSchema0093();
        using var c = Open();
        Exec(c, "PRAGMA foreign_keys=ON;");
        Exec(c, """
            INSERT INTO teams (id, name, created_at) VALUES (1, 'Alpha', 'then');
            INSERT INTO members (id, team_id, name, role, created_at) VALUES
                (10, 1, 'Manager', 'manager', 'then'), (11, 1, 'Ada', 'member', 'then');

            INSERT INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES
                (100, 'person.request', '{}', 'you', 100, 0, '2026-10-01T09:00:00.0000000+00:00'),
                (101, 'agent.instruction.Alpha/Ada', '{}', 'Alpha/Manager', 100, 1, '2026-10-01T09:00:01.0000000+00:00'),
                (102, 'deliverable.completed', '{}', 'Alpha/Manager', 100, 2, '2026-11-01T10:00:00.0000000+00:00'),
                (200, 'person.request', '{}', 'you', 200, 0, '2026-10-02T09:00:00.0000000+00:00'),
                (201, 'agent.instruction.Alpha/Ada', '{}', 'Alpha/Manager', 200, 1, '2026-10-02T09:00:01.0000000+00:00'),
                (202, 'deliverable.closed', '{}', 'you', 200, 2, '2026-12-01T12:00:00.0000000+00:00'),
                (250, 'person.request', '{}', 'you', 250, 0, '2026-10-03T09:00:00.0000000+00:00'),
                (251, 'deliverable.expired', '{}', 'host', 250, 1, '2026-10-06T09:00:00.0000000+00:00'),
                (300, 'person.request', '{}', 'you', 300, 0, '2026-12-07T09:00:00.0000000+00:00'),
                (301, 'agent.instruction.Alpha/Ada', '{}', 'Alpha/Manager', 300, 1, '2026-12-07T09:00:01.0000000+00:00'),
                (400, 'person.request', '{}', 'you', 400, 0, '2026-11-03T09:00:00.0000000+00:00'),
                (401, 'deliverable.completed', '{}', 'Alpha/Manager', 400, 1, '2026-11-04T09:00:00.0000000+00:00'),
                (402, 'agent.instruction.Alpha/Ada', '{}', 'Alpha/Manager', 400, 2, '2026-11-05T09:00:00.0000000+00:00');
            INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr, first_member)
            SELECT correlation_id, min(occurred_at), max(occurred_at), count(*), max(seq),
                   max(CASE WHEN type IN ('deliverable.completed', 'deliverable.closed', 'deliverable.expired') THEN seq END),
                   max(CASE WHEN type LIKE 'agent.instruction.%' THEN seq END),
                   min(CASE WHEN instr(source, '/') > 0 THEN seq END)
              FROM messages GROUP BY correlation_id;
            """);

        // id, status, lane, placed, deliverable, updated_at, timeline_rebuild
        Card(c, 1, "completed", "todo", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);        // completed deliverable: moves
        Card(c, 2, "handback", "in-progress", 1, "200", "2026-11-20T08:00:00.0000000+00:00", 0);  // closed deliverable: moves
        Card(c, 3, "done", "todo", 1, "999", "2026-11-21T08:00:00.0000000+00:00", 0);             // deliverable gone: moves
        Card(c, 4, "completed", "in-progress", 1, "NULL", "2026-11-22T08:00:00.0000000+00:00", 0); // no deliverable: moves
        Card(c, 5, "handback", "todo", 1, "250", "2026-10-05T08:00:00.0000000+00:00", 1);         // expired, timeline from trail: moves
        Card(c, 6, "handback", "todo", 0, "200", "2026-11-25T08:00:00.0000000+00:00", 0);         // not placed, closed deliverable: moves
        Card(c, 7, "completed", "in-progress", 0, "100", "2026-12-05T08:00:00.0000000+00:00", 0); // not placed, completed deliverable: moves

        Card(c, 11, "completed", "in-progress", 1, "300", "2026-12-07T10:00:00.0000000+00:00", 0); // deliverable open
        Card(c, 12, "handback", "todo", 1, "400", "2026-11-06T10:00:00.0000000+00:00", 0);         // told again after its end
        Card(c, 13, "completed", "blocked", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);     // Needs You lane
        Card(c, 14, "completed", "done", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);        // already in Done
        Card(c, 16, "running", "in-progress", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);   // still running
        Card(c, 17, "failed", "todo", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);           // failed
        Card(c, 18, "queued", "todo", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);           // queued
        Card(c, 19, "stopped", "in-progress", 1, "NULL", "2026-12-05T08:00:00.0000000+00:00", 0);  // stopped
        Card(c, 20, "blocked", "todo", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0);          // blocked
        Card(c, 21, "needs-decision", "in-progress", 1, "100", "2026-12-05T08:00:00.0000000+00:00", 0); // a question
    }

    private static void Card(SqliteConnection c, long id, string status, string lane, int placed, string deliverable, string updated, int rebuild)
    {
        const string member = "Ada";
        Exec(c, $"""
            INSERT INTO board_cards (id, team, member, title, status, lane, placed, deliverable, created_at, updated_at, timeline_rebuild)
            VALUES ({id}, 'Alpha', '{member}', 'card {id}', '{status}', '{lane}', {placed}, {deliverable}, '2026-10-01T09:00:00.0000000+00:00', '{updated}', {rebuild});
            INSERT INTO board_trail (card_id, at, source, kind, text) VALUES ({id}, '2026-10-01T09:00:00.0000000+00:00', 'you', 'told', 'work {id}');
            """);
        if (rebuild == 0)
            Exec(c, $"""
                INSERT INTO board_timeline (card_id, deliverable, member, kind, at, category, done)
                VALUES ({id}, {deliverable}, '{member}', 'state', '{updated}', '{TimeCategories.OfState(member, status, lane)}', {(lane == "done" ? 1 : 0)});
                """);
    }

    [Fact]
    public void FinishedCards_PlacedOrNot_MoveToDone_Unplaced_WithATrailLineAndAWasDoneLine()
    {
        Seed();
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);
        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));
        var after = DateTimeOffset.UtcNow.AddSeconds(5);

        // status kept; updated_at the later of the card's own time and its deliverable's end
        var expected = new Dictionary<long, (string Status, string Updated)>
        {
            [1] = ("completed", "2026-12-05T08:00:00.0000000+00:00"),
            [2] = ("handback", "2026-12-01T12:00:00.0000000+00:00"),
            [3] = ("done", "2026-11-21T08:00:00.0000000+00:00"),
            [4] = ("completed", "2026-11-22T08:00:00.0000000+00:00"),
            [5] = ("handback", "2026-10-06T09:00:00.0000000+00:00"),
            [6] = ("handback", "2026-12-01T12:00:00.0000000+00:00"),
            [7] = ("completed", "2026-12-05T08:00:00.0000000+00:00"),
        };
        var store = new BoardStore(Cs);
        foreach (var (id, (status, updated)) in expected)
        {
            Assert.Equal($"{status}|done|0|{updated}", Row($"SELECT status, lane, placed, updated_at FROM board_cards WHERE id = {id};"));
            var trail = store.Trail(id);
            Assert.Equal(2, trail.Count);
            Assert.Equal(("board", "done", TrailText), (trail[1].Source, trail[1].Kind, trail[1].Text));
            var at = BoardStore.Time(trail[1].At);
            Assert.InRange(at, before, after);
            Assert.Equal(trail[1].At, at.ToString("O", CultureInfo.InvariantCulture)); // the app's own format

            var last = store.Timeline(id).Last(l => l.Kind == "state");
            Assert.Equal((TimeCategories.WasDone, true), (last.Category, last.Done));
            var card = store.Card(id)!;
            Assert.False(card.Placed);
            Assert.Equal(Lanes.Done, card.Lane);
        }
        // the Was done line is at the card's new time, once, beside the line it had
        foreach (var id in new long[] { 1, 2, 3, 4, 6, 7 })
        {
            var states = store.Timeline(id).Where(l => l.Kind == "state").ToList();
            Assert.Equal(2, states.Count);
            Assert.NotEqual(TimeCategories.WasDone, states[0].Category);
            Assert.Equal(expected[id].Updated, states[1].At);
            Assert.Equal("Ada", states[1].Member);
            Assert.False(states[1].Rebuilt);
        }
        // card 5's timeline came from its trail, which now ends in Done
        Assert.All(store.Timeline(5), l => Assert.True(l.Rebuilt));
        Assert.Equal(TimeCategories.WasDone, store.Timeline(5).Last(l => l.Kind == "state").Category);
    }

    [Fact]
    public void OtherCards_AreLeftAsTheyWere()
    {
        Seed();
        long[] untouched = [11, 12, 13, 14, 16, 17, 18, 19, 20, 21];
        var cards = untouched.ToDictionary(id => id, id => Row($"SELECT * FROM board_cards WHERE id = {id};"));
        var lines = Count("board_timeline");

        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));

        foreach (var id in untouched)
        {
            Assert.Equal(cards[id], Row($"SELECT * FROM board_cards WHERE id = {id};"));
            Assert.Equal(1L, Scalar($"SELECT count(*) FROM board_trail WHERE card_id = {id};"));
            Assert.Equal(1L, Scalar($"SELECT count(*) FROM board_timeline WHERE card_id = {id};"));
        }
        // only the six moved cards with a timeline got a line; card 5 gets its own from the trail
        Assert.Equal(lines + 6, Count("board_timeline"));
        Assert.Equal(7L, Scalar("SELECT count(*) FROM board_trail WHERE kind = 'done';"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM sqlite_temp_master WHERE name = 'finished_0094';"));
    }

    [Fact]
    public void ABoardWithNothingFinished_IsUnchanged()
    {
        AtSchema0093();
        Assert.Contains(Migration, SchemaMigrator.Migrate(Cs));
        Assert.Equal(0L, Count("board_cards"));
        Assert.Equal(0L, Count("board_trail"));
        Assert.Equal(1L, Scalar($"SELECT count(*) FROM schema_migrations WHERE name = '{Migration}';"));
    }

    /// <summary>
    /// A database as the app at 0093 left it. 0094 changes no table, only rows: the migrator builds today's schema on the
    /// empty file (0094 finds no card there) and 0094 is then marked not applied, so the next Migrate runs it alone.
    /// </summary>
    private void AtSchema0093()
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
