using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Link;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Scheduling;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>Migration 0048 on a database with board cards in it (the tables have their columns of that time).</summary>
public partial class StoppedRunTests
{
    // ------------------------------------------------------------------ migration 0048 as an upgrade

    /// <summary>
    /// A database made by the migrations up to 0047 (board_cards as 0014 + 0037/0045/0047 columns, its CHECK without 'stopped'), with
    /// cards, trail lines, timeline rows and a deleted card, upgraded by the real migrator.
    /// </summary>
    [Fact]
    public void Migration0048_UpgradesA0047DatabaseWithData_KeepingEverything()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-0048-").FullName;
        var cs = $"Data Source={Path.Combine(dir, "old.db")};Pooling=False";
        try
        {
            using (var c = Open(cs))
            {
                Exec(c, "CREATE TABLE IF NOT EXISTS schema_migrations (name TEXT PRIMARY KEY NOT NULL, applied_at TEXT NOT NULL) STRICT;");
                foreach (var name in SchemaMigrator.Available.Where(n => string.CompareOrdinal(n, "0048") < 0))
                {
                    using var tx = c.BeginTransaction();
                    Exec(c, Embedded(name), tx);
                    Exec(c, $"INSERT INTO schema_migrations (name, applied_at) VALUES ('{name}', 't');", tx);
                    tx.Commit();
                }
                // The CHECK of the 0047 schema refuses 'stopped'.
                // (Its column is still named workflow here: 0060 renames it to deliverable.)
                Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO board_cards (team, title, status, created_at, updated_at) VALUES ('w','x','stopped','t','t');"));
                Exec(c, """
                    INSERT INTO teams (name, created_at) VALUES ('web', 't0');
                    INSERT INTO board_cards (team, member, item, title, body, status, lane, placed, awaiting_manager, workflow, created_at, updated_at,
                                             cleared_at, ended_at, ended_how, started_at, timeline_rebuild, timeline_rebuilt)
                        VALUES ('web', 'Tomas', 'B007', 'A', 'body a', 'running', 'in-progress', 0, 1, 5, 't0', 't1', NULL, NULL, NULL, 't0', 0, 1),
                               ('web', 'Ines', NULL, 'B', '', 'failed', 'blocked', 1, 0, 5, 't0', 't2', NULL, 't3', 'expired', NULL, 1, 0),
                               ('web', 'Kofi', NULL, 'C', '', 'queued', 'todo', 0, 0, 6, 't0', 't1', NULL, NULL, NULL, NULL, 0, 0),
                               ('web', NULL, NULL, 'D', '', 'done', 'done', 0, 0, NULL, 't0', 't4', 't5', NULL, NULL, NULL, 0, 0);
                    INSERT INTO board_trail (card_id, at, source, kind, text) VALUES
                        (1, 't0', 'Manager', 'told', 'Build it'), (1, 't1', 'Tomas', 'progress', 'coding'),
                        (2, 't1', 'Ines', 'failed', 'timeout'), (3, 't0', 'Manager', 'told', 'Test'), (4, 't0', 'you', 'comment', 'ok');
                    INSERT INTO board_timeline (card_id, workflow, member, kind, at) SELECT 1, 5, 'Tomas', 'state', 't0';
                    DELETE FROM board_cards WHERE id = 3;
                    """);
            }
            string Dump(SqliteConnection c, string sql) => string.Join("\n", Rows(c, sql));
            string cardsBefore, trailBefore, timelineBefore, seqBefore;
            using (var c = Open(cs))
            {
                cardsBefore = Dump(c, "SELECT * FROM board_cards ORDER BY id;");
                trailBefore = Dump(c, "SELECT * FROM board_trail ORDER BY id;");
                timelineBefore = Dump(c, "SELECT * FROM board_timeline ORDER BY id;");
                seqBefore = Dump(c, "SELECT name, seq FROM sqlite_sequence WHERE name LIKE 'board_%' ORDER BY name;");
            }
            Assert.Equal(4, trailBefore.Split('\n').Length); // card 3's trail went with its card

            string? firstPending = null;
            var applied = SchemaMigrator.Migrate(cs, (_, name) => firstPending = name);
            Assert.Equal("0048_board_card_stopped", firstPending); // the backup hook runs before the rebuild
            Assert.Contains("0048_board_card_stopped", applied);

            using var db = Open(cs);
            // The columns later steps added (0099: the team's id; 0106: the per-team number) are not the 0047 database's.
            var columns = string.Join(", ", Rows(db, "SELECT name FROM pragma_table_info('board_cards') WHERE name NOT IN ('team_id', 'number') ORDER BY cid;"));
            Assert.Equal(cardsBefore, Dump(db, $"SELECT {columns} FROM board_cards ORDER BY id;"));
            Assert.Equal(["0"], Rows(db, "SELECT count(*) FROM board_cards WHERE team_id IS NULL;")); // each card found its team
            Assert.Equal(trailBefore, Dump(db, "SELECT * FROM board_trail ORDER BY id;"));
            Assert.Equal(timelineBefore, Dump(db, "SELECT * FROM board_timeline ORDER BY id;"));
            Assert.Equal(seqBefore, Dump(db, "SELECT name, seq FROM sqlite_sequence WHERE name LIKE 'board_%' ORDER BY name;"));
            // The rebuild keeps its four indexes; later steps may add more (0106: the unique per-team number).
            var indexes = Rows(db, "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name IN ('board_cards', 'board_trail') AND sql IS NOT NULL ORDER BY name;");
            foreach (var index in new[] { "board_trail_card", "ix_board_cards_deliverable", "ix_board_cards_lane_cleared", "ix_board_cards_team_member" })
                Assert.Contains(index, indexes);
            Assert.Equal(["ok"], Rows(db, "PRAGMA integrity_check;"));
            Assert.Empty(Rows(db, "PRAGMA foreign_key_check;"));
            Assert.Empty(Rows(db, "SELECT name FROM sqlite_master WHERE name LIKE '%0048%';"));
            Assert.Empty(Rows(db, "SELECT name FROM sqlite_temp_master;"));

            // The app's own store and projector work on the upgraded db: a stop saves "stopped".
            var store = new BoardStore(cs);
            var card = store.Card(1)!;
            Assert.Equal(("A", "B007", 5L, true), (card.Title, card.Item, card.Deliverable!.Value, card.AwaitingManager));
            new BoardProjector(store).Apply(Stopped("Tomas", 1, 5));
            Assert.Equal(("stopped", Lanes.InProgress), (store.Card(1)!.Status, store.Card(1)!.Lane));
            Assert.Throws<SqliteException>(() => Exec(db, "UPDATE board_cards SET status = 'halted' WHERE id = 1;"));
            Assert.Equal(5L, store.AddCard("web", null, null, "E", "", "queued", Lanes.Todo, null).Id); // id 3 and 4 never reused

            // Running the migrator again changes nothing.
            var again = SchemaMigrator.Migrate(cs);
            Assert.Equal(applied.Count, again.Count);
            Exec(db, "DELETE FROM board_cards WHERE id = 1;");
            Assert.Equal(0L, (long)Scalar(db, "SELECT count(*) FROM board_trail WHERE card_id = 1;")!); // still cascades
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, true);
        }
    }
}
