using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Logs;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Logs;

/// <summary>
/// The three logs that hold the work's history are kept a year by default, like every other log, through the same
/// retention setting: Agent changes (each agent's newest change stays, and the log still refuses an ordinary delete),
/// Board history (only cards in Done lose lines; a card cleared from Done goes whole once nothing about it is newer)
/// and Team messages (a deliverable goes whole once it has ended and nothing still needs it). A real migrated database
/// in a temp folder; every row is made up here.
/// </summary>
public sealed class HistoryRetentionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);
    private readonly TempDb _db = new();
    private readonly LogService _logs;

    private sealed class Fixed(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public HistoryRetentionTests()
    {
        _logs = new LogService(_db.Dir, _db.ConnectionString, new Fixed(Now));
        Exec("INSERT INTO teams (id, name, created_at) VALUES (1, 'web', @t);", ("@t", Ago(900)));
        Exec("INSERT INTO members (id, team_id, name, role, cli, instructions, created_at) VALUES (10, 1, 'Manager', 'manager', 'claude', '', @t), (11, 1, 'Ada', 'member', 'claude', '', @t);",
            ("@t", Ago(900)));
    }

    public void Dispose() => _db.Dispose();

    private static string Ago(double days) => (Now - TimeSpan.FromDays(days)).ToString("O");

    private void Exec(string sql, params (string, object?)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private long Count(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // ------------------------------------------------------------------ the three logs

    [Fact]
    public void EachOfTheThreeLogs_IsPrunable_WithAYearByDefault_AndTheSameSetting()
    {
        foreach (var id in new[] { "changes", "board" })
        {
            var source = LogSources.Find(id)!;
            Assert.NotNull(source.Prune);
            Assert.Null(source.KeptBecause);
            Assert.Equal(365, source.Prune!.DefaultDays);
            Assert.False(string.IsNullOrWhiteSpace(source.Prune.Loss));
            Assert.Equal(365, _logs.RetentionDays(id));
            _logs.SetRetention(id, 30);
            Assert.Equal(30, _logs.RetentionDays(id));
            _logs.SetRetention(id, 0);
            Assert.Equal(0, _logs.RetentionDays(id));
        }
        var listed = _logs.Sources().Select(s => s!.AsObject()).Where(s => s["id"]!.GetValue<string>() is "changes" or "board").ToList();
        Assert.Equal(2, listed.Count);
        Assert.All(listed, s => Assert.True(s["prunable"]!.GetValue<bool>()));
        Assert.All(listed, s => Assert.Equal(0, s["retentionDays"]!.GetValue<int>()));
    }

    // ------------------------------------------------------------------ agent changes

    private void Change(string subject, double daysAgo) =>
        Exec("INSERT INTO agent_changes (at, kind, subject, from_agent, to_agent, from_model, to_model, effective_model, actor_via, actor_user, how) VALUES (@a, 'member-agent', @s, 'claude', 'codex', '', '', '', 'app', 'pat', 'settings');",
            ("@a", Ago(daysAgo)), ("@s", subject));

    private string? TriggerSql(string name)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = @n;";
        cmd.Parameters.AddWithValue("@n", name);
        return cmd.ExecuteScalar() as string;
    }

    [Fact]
    public void AgentChanges_GoAfterAYearByDefault_ButEachSubjectsNewestStays()
    {
        Change("member:web/Ada", 900);
        Change("member:web/Ada", 400);
        Change("member:web/Ada", 10);
        Change("manager:web", 800); // the Manager's only change: its newest, however old

        var swept = _logs.Sweep();

        Assert.Equal(2, swept["changes"]);
        Assert.Equal(1, Count("SELECT count(*) FROM agent_changes WHERE subject = 'member:web/Ada'"));
        Assert.Equal(1, Count($"SELECT count(*) FROM agent_changes WHERE subject = 'member:web/Ada' AND at = '{Ago(10)}'"));
        Assert.Equal(1, Count("SELECT count(*) FROM agent_changes WHERE subject = 'manager:web'"));
    }

    [Fact]
    public void AgentChanges_FollowAChangedSetting_AndZeroKeepsThemForever()
    {
        Change("member:web/Ada", 100);
        Change("member:web/Ada", 10);

        _logs.SetRetention("changes", 0);
        Assert.False(_logs.Sweep().ContainsKey("changes"));
        Assert.Equal(2, Count("SELECT count(*) FROM agent_changes"));

        _logs.SetRetention("changes", 30);
        Assert.Equal(1, _logs.Sweep()["changes"]);
        Assert.Equal(1, Count("SELECT count(*) FROM agent_changes"));
    }

    [Fact]
    public void AfterAPrune_AgentChangesStillRefuseAnOrdinaryDeleteAndUpdate_WithTheSameTriggers()
    {
        var noDelete = TriggerSql("agent_changes_no_delete");
        var noUpdate = TriggerSql("agent_changes_no_update");
        Assert.NotNull(noDelete);
        Change("member:web/Ada", 900);
        Change("member:web/Ada", 10);

        Assert.Equal(1, _logs.Prune("changes", _logs.CutoffFor(365)));

        Assert.Equal(noDelete, TriggerSql("agent_changes_no_delete"));
        Assert.Equal(noUpdate, TriggerSql("agent_changes_no_update"));
        var delete = Assert.Throws<SqliteException>(() => Exec("DELETE FROM agent_changes;"));
        Assert.Contains("append-only", delete.Message);
        Assert.Throws<SqliteException>(() => Exec("UPDATE agent_changes SET how = 'x';"));
        Assert.Equal(1, Count("SELECT count(*) FROM agent_changes"));
    }

    [Fact]
    public void AgentChanges_PreviewCountsWhatPruneDeletes()
    {
        Change("member:web/Ada", 900);
        Change("member:web/Ada", 500);
        Change("member:web/Ada", 400);

        var preview = _logs.PrunePreview("changes", _logs.CutoffFor(365));

        Assert.Equal(2, preview.Count);
        Assert.Equal(Ago(900), preview.Oldest);
        Assert.Equal(Ago(500), preview.Newest);
        Assert.Equal(3, Count("SELECT count(*) FROM agent_changes")); // a preview deletes nothing
        Assert.Equal(2, _logs.Prune("changes", _logs.CutoffFor(365)));
    }

    // ------------------------------------------------------------------ board history

    private long Card(string lane, double updatedDaysAgo, double? clearedDaysAgo = null, int rebuild = 0, long? deliverable = null)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO board_cards (team, member, title, status, lane, deliverable, created_at, updated_at, cleared_at, timeline_rebuild)
            VALUES ('web', 'Ada', 'a card', @st, @lane, @d, @u, @u, @cl, @r) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("@st", lane == "done" ? "done" : "running");
        cmd.Parameters.AddWithValue("@lane", lane);
        cmd.Parameters.AddWithValue("@d", (object?)deliverable ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@u", Ago(updatedDaysAgo));
        cmd.Parameters.AddWithValue("@cl", clearedDaysAgo is { } d ? Ago(d) : DBNull.Value);
        cmd.Parameters.AddWithValue("@r", rebuild);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void Line(long card, double daysAgo) =>
        Exec("INSERT INTO board_trail (card_id, at, source, kind, text) VALUES (@c, @a, 'Ada', 'comment', 'a line');", ("@c", card), ("@a", Ago(daysAgo)));

    private void TimelineLine(long card, double daysAgo) =>
        Exec("INSERT INTO board_timeline (card_id, member, kind, at, marker) VALUES (@c, 'Ada', 'marker', @a, 'handback');", ("@c", card), ("@a", Ago(daysAgo)));

    private long Lines(long card) => Count($"SELECT count(*) FROM board_trail WHERE card_id = {card}");

    [Fact]
    public void BoardHistory_ACardInDoneLosesLinesOlderThanAYear_AnActiveCardLosesNothing()
    {
        var done = Card("done", 10);
        Line(done, 500);
        Line(done, 400);
        Line(done, 10);
        var active = Card("in-progress", 10);
        Line(active, 700);
        Line(active, 5);
        var rebuilding = Card("done", 600, rebuild: 1); // its timeline is still to be built from its lines
        Line(rebuilding, 600);

        var swept = _logs.Sweep();

        Assert.Equal(2, swept["board"]);
        Assert.Equal(1, Lines(done));
        Assert.Equal(2, Lines(active));
        Assert.Equal(1, Lines(rebuilding));
        Assert.Equal(3, Count("SELECT count(*) FROM board_cards"));
    }

    [Fact]
    public void BoardHistory_ACardClearedFromDoneWithNothingNewer_GoesWhole_ActiveAndNewerOnesStay()
    {
        var old = Card("done", 500, clearedDaysAgo: 450);
        Line(old, 500);
        TimelineLine(old, 500);
        var commentedSince = Card("done", 500, clearedDaysAgo: 450);
        Line(commentedSince, 500);
        Line(commentedSince, 20);
        var clearedLately = Card("done", 500, clearedDaysAgo: 20);
        Line(clearedLately, 500);
        var active = Card("todo", 800);
        Line(active, 800);
        TimelineLine(active, 800);

        _logs.Sweep();

        Assert.Equal(0, Count($"SELECT count(*) FROM board_cards WHERE id = {old}"));
        Assert.Equal(0, Lines(old));
        Assert.Equal(0, Count($"SELECT count(*) FROM board_timeline WHERE card_id = {old}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM board_cards WHERE id = {commentedSince}"));
        Assert.Equal(1, Lines(commentedSince));
        Assert.Equal(1, Count($"SELECT count(*) FROM board_cards WHERE id = {clearedLately}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM board_cards WHERE id = {active}"));
        Assert.Equal(1, Lines(active));
        Assert.Equal(1, Count($"SELECT count(*) FROM board_timeline WHERE card_id = {active}"));
    }

    private long Item(double? archivedDaysAgo)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO backlog_items (title, position, archived_at, created_at, updated_at) VALUES ('an item', 1, @ar, @t, @t) RETURNING id;";
        cmd.Parameters.AddWithValue("@ar", archivedDaysAgo is { } d ? Ago(d) : DBNull.Value);
        cmd.Parameters.AddWithValue("@t", Ago(900));
        var id = Convert.ToInt64(cmd.ExecuteScalar());
        Exec("INSERT INTO backlog_dispatches (item_id, team, deliverable, dispatched_at) VALUES (@i, 'web', 1, @t);", ("@i", id), ("@t", Ago(900)));
        return id;
    }

    [Fact]
    public void BoardHistory_AnItemArchivedOverAYearAgoGoes_WithItsDispatches_TheListAndNewerArchiveStay()
    {
        var archivedLongAgo = Item(400);
        var archivedLately = Item(10);
        var inTheList = Item(null);

        _logs.Sweep();

        Assert.Equal(0, Count($"SELECT count(*) FROM backlog_items WHERE id = {archivedLongAgo}"));
        Assert.Equal(0, Count($"SELECT count(*) FROM backlog_dispatches WHERE item_id = {archivedLongAgo}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM backlog_items WHERE id = {archivedLately}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM backlog_items WHERE id = {inTheList}"));
        Assert.Equal(2, Count("SELECT count(*) FROM backlog_dispatches"));
    }

    [Fact]
    public void BoardHistory_FollowsAChangedSetting_AndZeroKeepsItForever()
    {
        var done = Card("done", 10);
        Line(done, 100);
        Line(done, 10);

        _logs.SetRetention("board", 0);
        Assert.False(_logs.Sweep().ContainsKey("board"));
        Assert.Equal(2, Lines(done));

        Assert.Equal(0, _logs.Sweep().GetValueOrDefault("board"));
        _logs.SetRetention("board", 30);
        Assert.Equal(1, _logs.Sweep()["board"]);
        Assert.Equal(1, Lines(done));
    }
}
