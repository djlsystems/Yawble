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
/// and Team messages (a deliverable goes whole once it has ended and nothing still needs it). The rest of what grew
/// without a limit goes the same way: answered folder requests (Approvals), ended terminal sessions (Runs), code events,
/// Concierge chats with their folders, and script chats and proposals. A real migrated database in a temp folder; every
/// row is made up here.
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
        foreach (var id in new[] { "changes", "board", "messages" })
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
        var listed = _logs.Sources().Select(s => s!.AsObject()).Where(s => s["id"]!.GetValue<string>() is "changes" or "board" or "messages").ToList();
        Assert.Equal(3, listed.Count);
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
        var rebuilding = Card("done", 10, rebuild: 1); // its timeline is still to be built from its lines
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

    private void Retry(long card, long deliverable, double daysAgo) =>
        Exec("INSERT INTO board_card_retries (card_id, deliverable, at) VALUES (@c, @d, @a);", ("@c", card), ("@d", deliverable), ("@a", Ago(daysAgo)));

    private void Host(long card, string host) =>
        Exec("INSERT INTO board_card_hosts (card_id, host, position) VALUES (@c, @h, 0);", ("@c", card), ("@h", host));

    /// <summary>Every row keyed by the card's id, the card's own included.</summary>
    private long CardRows(long card) =>
        Count($"SELECT count(*) FROM board_cards WHERE id = {card}") + Lines(card) +
        Count($"SELECT count(*) FROM board_timeline WHERE card_id = {card}") +
        Count($"SELECT count(*) FROM board_card_retries WHERE card_id = {card}") +
        Count($"SELECT count(*) FROM board_card_hosts WHERE card_id = {card}");

    /// <summary>A card with a row in each table keyed by its id, its trail line and time line as old as it.</summary>
    private long FullCard(string lane, double updatedDaysAgo, double? clearedDaysAgo = null, long? deliverable = null)
    {
        var card = Card(lane, updatedDaysAgo, clearedDaysAgo, deliverable: deliverable);
        Line(card, updatedDaysAgo);
        TimelineLine(card, updatedDaysAgo);
        Retry(card, 99, updatedDaysAgo);
        Host(card, "api.example");
        return card;
    }

    [Fact]
    public void BoardHistory_AnOldDoneCardNotCleared_GoesWithEveryRowKeyedByIt_NewerAndActiveCardsStay()
    {
        var ended = Deliverable(500); // ended; its messages stay (Ada's newest report)
        ReadToEnd();
        var withEnded = FullCard("done", 450, deliverable: ended.Root);
        var noDeliverable = FullCard("done", 400);
        var changedLately = FullCard("done", 20);
        var commentedSince = FullCard("done", 400);
        Line(commentedSince, 30);
        var inProgress = FullCard("in-progress", 800);
        var toDo = FullCard("todo", 800);
        var blocked = FullCard("blocked", 800);

        _logs.Sweep();

        Assert.Equal(0, CardRows(withEnded));
        Assert.Equal(0, CardRows(noDeliverable));
        Assert.Equal(5, CardRows(changedLately));
        Assert.Equal(1, Count($"SELECT count(*) FROM board_cards WHERE id = {commentedSince}"));
        Assert.Equal(1, Lines(commentedSince)); // its old line goes, the newer one and the card stay
        Assert.Equal(1, Count($"SELECT count(*) FROM board_card_retries WHERE card_id = {commentedSince}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM board_card_hosts WHERE card_id = {commentedSince}"));
        foreach (var active in new[] { inProgress, toDo, blocked })
            Assert.Equal(5, CardRows(active));
        Assert.Equal(3, MessagesOf(ended.Root));
    }

    [Fact]
    public void BoardHistory_AnOldDoneCard_OfAnOpenDeliverable_OrOneAGoalOrABacklogItemInTheListPointsTo_Stays()
    {
        _logs.SetRetention("messages", 0); // the deliverables themselves stay: only the board's rule decides here
        Msg("app.started", "host", 900); // seq 1, which Item's own dispatch names: none of the cards below is of it
        var open = Deliverable(800, ended: false);
        var reopened = Deliverable(800);
        Msg(MessageTypes.InstructionPrefix + "web/Ada", "web/Manager", 799, reopened.End); // told again after it ended
        var goal = Deliverable(700);
        var dispatched = Deliverable(690);
        var latestDispatch = Deliverable(680);
        var archivedDispatch = Deliverable(670);
        var control = Deliverable(660);
        ReadToEnd();
        Exec("INSERT INTO goals (id, name, created_at, updated_at) VALUES (1, 'Launch', @a, @a);", ("@a", Ago(700)));
        Exec("INSERT INTO deliverable_goals (deliverable, goal_id, set_at) VALUES (@d, 1, @a);", ("@d", goal.Root), ("@a", Ago(700)));
        var inTheList = Item(null);
        Exec("INSERT INTO backlog_dispatches (item_id, team, deliverable, dispatched_at) VALUES (@i, 'web', @d, @a);", ("@i", inTheList), ("@d", dispatched.Root), ("@a", Ago(690)));
        Exec("UPDATE backlog_items SET dispatched_team = 'web', dispatched_deliverable = @d, dispatched_at = @a WHERE id = @i;", ("@i", inTheList), ("@d", latestDispatch.Root), ("@a", Ago(680)));
        var archived = Item(10);
        Exec("INSERT INTO backlog_dispatches (item_id, team, deliverable, dispatched_at) VALUES (@i, 'web', @d, @a);", ("@i", archived), ("@d", archivedDispatch.Root), ("@a", Ago(670)));
        var kept = new[] { open.Root, reopened.Root, goal.Root, dispatched.Root, latestDispatch.Root }.Select(d => FullCard("done", 600, clearedDaysAgo: 500, deliverable: d)).ToList();
        var keptNotCleared = FullCard("done", 600, deliverable: goal.Root);
        var goneArchived = FullCard("done", 600, deliverable: archivedDispatch.Root);
        var goneControl = FullCard("done", 600, deliverable: control.Root);

        _logs.Sweep();

        foreach (var card in kept.Append(keptNotCleared))
            Assert.Equal(1, Count($"SELECT count(*) FROM board_cards WHERE id = {card}"));
        Assert.Equal(0, CardRows(goneArchived));
        Assert.Equal(0, CardRows(goneControl));
    }

    [Fact]
    public void BoardHistory_PreviewCountsEveryRowOfACardThatGoes_AndMatchesThePrune()
    {
        var gone = FullCard("done", 500);
        FullCard("done", 10);

        var preview = _logs.PrunePreview("board", _logs.CutoffFor(365));

        Assert.Equal(5, preview.Count); // its trail line, time line, retry, host and the card
        Assert.Equal(5, CardRows(gone));
        Assert.Equal(5, _logs.Prune("board", _logs.CutoffFor(365)));
        Assert.Equal(0, CardRows(gone));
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
    public void BoardHistory_AnItemArchivedOverAYearAgoGoes_ItsMarksGoWithIt_AndItsOriginRowStaysWithNoItem()
    {
        var archivedLongAgo = Item(400);
        var inTheList = Item(null);
        foreach (var id in new[] { archivedLongAgo, inTheList })
        {
            Exec("INSERT INTO backlog_item_origins (item_id, team_id, was_number, import_uid) VALUES (@i, 1, 5, @u);", ("@i", id), ("@u", new string('a', 32)));
            Exec("INSERT INTO backlog_text_numbers (item_id, team_id, was_number, import_uid, times) VALUES (@i, 1, 5, @u, 1);", ("@i", id), ("@u", new string('a', 32)));
        }

        _logs.Sweep();

        Assert.Equal(1, Count($"SELECT count(*) FROM backlog_item_origins WHERE item_id IS NULL AND was_number = 5"));
        Assert.Equal(1, Count($"SELECT count(*) FROM backlog_item_origins WHERE item_id = {inTheList}"));
        Assert.Equal(0, Count($"SELECT count(*) FROM backlog_text_numbers WHERE item_id = {archivedLongAgo}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM backlog_text_numbers WHERE item_id = {inTheList}"));
    }

    [Fact]
    public void BoardHistory_AnItemArchivedOverAYearAgoGoesWithItsAttachedFiles_OtherFoldersStay()
    {
        var archivedLongAgo = Item(400);
        var archivedLately = Item(10);
        var inTheList = Item(null);
        foreach (var id in new[] { archivedLongAgo, archivedLately, inTheList })
            Yawble.Core.Board.BacklogFiles.Attach(_db.Dir, Yawble.Core.Board.BoardStore.Label(id), "shot.png", Convert.ToBase64String([1, 2, 3]));
        var backlog = Path.Combine(_db.Dir, Yawble.Core.Board.BacklogFiles.Folder);
        var notALabel = Directory.CreateDirectory(Path.Combine(backlog, "notes")).FullName;
        File.WriteAllText(Path.Combine(notALabel, "keep.txt"), "kept");
        // Named like a label but not in the label's form: not an item's folder.
        var paddedTooFar = Directory.CreateDirectory(Path.Combine(backlog, "B" + archivedLongAgo.ToString("0000"))).FullName;
        // An item newer than any the database holds (made while the prune ran) keeps its folder.
        var newer = Directory.CreateDirectory(Path.Combine(backlog, Yawble.Core.Board.BoardStore.Label(inTheList + 100))).FullName;

        _logs.Sweep();

        Assert.Equal(0, Count($"SELECT count(*) FROM backlog_items WHERE id = {archivedLongAgo}"));
        Assert.False(Directory.Exists(Yawble.Core.Board.BacklogFiles.ItemDir(_db.Dir, Yawble.Core.Board.BoardStore.Label(archivedLongAgo))));
        Assert.Single(Yawble.Core.Board.BacklogFiles.List(_db.Dir, Yawble.Core.Board.BoardStore.Label(archivedLately)));
        Assert.Single(Yawble.Core.Board.BacklogFiles.List(_db.Dir, Yawble.Core.Board.BoardStore.Label(inTheList)));
        Assert.True(File.Exists(Path.Combine(notALabel, "keep.txt")));
        Assert.True(Directory.Exists(paddedTooFar));
        Assert.True(Directory.Exists(newer));
    }

    [Fact]
    public void BoardHistory_TheAttachedFilesSweep_NeverEntersALink_AndLogsAFolderItCannotRemove()
    {
        var gone = Path.Combine(_db.Dir, Yawble.Core.Board.BacklogFiles.Folder, Yawble.Core.Board.BoardStore.Label(1));
        var linked = Path.Combine(_db.Dir, Yawble.Core.Board.BacklogFiles.Folder, Yawble.Core.Board.BoardStore.Label(2));
        Directory.CreateDirectory(gone);
        Directory.CreateDirectory(linked);
        File.WriteAllText(Path.Combine(linked, "kept.txt"), "kept");
        // Linux and macOS delete a file another handle holds open, so there the folder is made unremovable through its
        // mode (no write: its files cannot be unlinked), which root ignores.
        Assert.SkipWhen(!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess, "root removes a folder whatever its mode");
        var logged = new List<string>();
        Yawble.Core.Ops.PathLinks.SeenAsLink.Value = p => string.Equals(p, linked, StringComparison.OrdinalIgnoreCase);
        try
        {
            using (Unremovable(gone))
                Assert.Equal(0, Yawble.Core.Board.BacklogFiles.Sweep(_db.Dir, new HashSet<long>(), 5, logged.Add));
            Assert.True(File.Exists(Path.Combine(linked, "kept.txt")));
            Assert.Contains(logged, l => l.Contains(Yawble.Core.Board.BoardStore.Label(1)));

            // Once nothing keeps it, the next sweep removes it; the link still stays.
            Assert.Equal(1, Yawble.Core.Board.BacklogFiles.Sweep(_db.Dir, new HashSet<long>(), 5));
            Assert.False(Directory.Exists(gone));
            Assert.True(File.Exists(Path.Combine(linked, "kept.txt")));
        }
        finally { Yawble.Core.Ops.PathLinks.SeenAsLink.Value = null; }
    }

    /// <summary>
    /// Keeps a folder from being removed until disposed: on Windows a file in it held open with no sharing, elsewhere the
    /// folder's write permission taken away (and given back on dispose).
    /// </summary>
    private static IDisposable Unremovable(string folder)
    {
        var file = Path.Combine(folder, "open.txt");
        if (OperatingSystem.IsWindows()) return File.Open(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(file, "x");
        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return new Restore(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, mode); });
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    private long StateLine(long card, double daysAgo, string category, double? untilDaysAgo = null, string kind = "state")
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO board_timeline (card_id, member, kind, at, until, category, done) VALUES (@c, 'Ada', @k, @a, @u, @cat, 1) RETURNING id;";
        cmd.Parameters.AddWithValue("@c", card);
        cmd.Parameters.AddWithValue("@k", kind);
        cmd.Parameters.AddWithValue("@a", Ago(daysAgo));
        cmd.Parameters.AddWithValue("@u", untilDaysAgo is { } u ? Ago(u) : DBNull.Value);
        cmd.Parameters.AddWithValue("@cat", kind == "state" ? category : DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public void BoardHistory_ACardInDoneLosesOldTimeLines_ButItsNewestStateAndARunningScheduledSpan_AnActiveCardNone()
    {
        var done = Card("done", 10);
        var oldest = StateLine(done, 800, "agent-working");
        var stall = StateLine(done, 700, "", kind: "stall", untilDaysAgo: 699);
        var newestState = StateLine(done, 500, "was-done");
        var scheduled = StateLine(done, 450, "scheduled", untilDaysAgo: -10); // its wake is still ahead
        var active = Card("in-progress", 10);
        StateLine(active, 800, "agent-working");
        StateLine(active, 700, "idle");

        _logs.Sweep();

        Assert.Equal([newestState, scheduled], Ids($"SELECT id FROM board_timeline WHERE card_id = {done} ORDER BY id"));
        Assert.DoesNotContain(oldest, Ids("SELECT id FROM board_timeline"));
        Assert.DoesNotContain(stall, Ids("SELECT id FROM board_timeline"));
        Assert.Equal(2, Count($"SELECT count(*) FROM board_timeline WHERE card_id = {active}"));
    }

    private List<long> Ids(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<long>();
        while (r.Read()) list.Add(r.GetInt64(0));
        return list;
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

    // ------------------------------------------------------------------ team messages

    /// <summary>Appends a message as the log does: its correlation is its cause's, or itself for a root.</summary>
    private long Msg(string type, string source, double daysAgo, long? cause = null)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO messages (type, payload, source, correlation_id, causation_seq, depth, occurred_at, via)
            VALUES (@t, '{}', @s, coalesce((SELECT correlation_id FROM messages WHERE seq = @c), 0), @c, 0, @a, 'agent') RETURNING seq;
            """;
        cmd.Parameters.AddWithValue("@t", type);
        cmd.Parameters.AddWithValue("@s", source);
        cmd.Parameters.AddWithValue("@c", (object?)cause ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@a", Ago(daysAgo));
        var seq = Convert.ToInt64(cmd.ExecuteScalar());
        if (cause is null) Exec("UPDATE messages SET correlation_id = seq WHERE seq = @s;", ("@s", seq));
        return seq;
    }

    /// <summary>A deliverable told to Ada at <paramref name="daysAgo"/>, handed back, and ended (completed) unless not.</summary>
    private (long Root, long Handback, long? End) Deliverable(double daysAgo, bool ended = true)
    {
        var root = Msg(MessageTypes.InstructionPrefix + "web/Ada", MessageTypes.PersonSource, daysAgo);
        var back = Msg(MessageTypes.Handback, "web/Ada", daysAgo - 0.1, root);
        long? end = ended ? Msg(MessageTypes.DeliverableCompleted, "web/Manager", daysAgo - 0.2, back) : null;
        return (root, back, end);
    }

    /// <summary>
    /// Fills deliverable_heads and deliverable_teams from the messages as 0072 does (the bus keeps them on Append), and
    /// lets every reader through: a subscriber's cursor and the board's projector stand at the end of the log.
    /// </summary>
    private void ReadToEnd()
    {
        Exec("""
            DELETE FROM deliverable_heads;
            DELETE FROM deliverable_teams;
            INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr, first_member)
            SELECT correlation_id, min(occurred_at), max(occurred_at), count(*), max(seq),
                   max(CASE WHEN type IN ('deliverable.completed', 'deliverable.closed', 'deliverable.expired') THEN seq END),
                   max(CASE WHEN type LIKE 'agent.instruction.%' THEN seq END),
                   min(CASE WHEN instr(source, '/') > 0 THEN seq END)
            FROM messages GROUP BY correlation_id;
            INSERT OR IGNORE INTO deliverable_teams (team, deliverable)
            SELECT lower(substr(source, 1, instr(source, '/') - 1)), correlation_id FROM messages WHERE instr(source, '/') > 1;
            INSERT OR IGNORE INTO subscriptions (subscriber, type) VALUES ('web/Ada', 'agent.instruction.web/Ada');
            INSERT INTO cursors (subscriber, position) VALUES ('web/Ada', (SELECT max(seq) FROM messages))
                ON CONFLICT(subscriber) DO UPDATE SET position = excluded.position;
            INSERT INTO board_cursor (id, seq) VALUES (1, (SELECT max(seq) FROM messages)) ON CONFLICT(id) DO UPDATE SET seq = excluded.seq;
            """);
    }

    private long MessagesOf(long deliverable) => Count($"SELECT count(*) FROM messages WHERE correlation_id = {deliverable}");

    private void Run(long cause, double daysAgo, string state = "completed") =>
        Exec("INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at, ended_at) VALUES (11, 1, @c, (SELECT correlation_id FROM messages WHERE seq = @c), 1, @st, @a, @a, @e);",
            ("@c", cause), ("@st", state), ("@a", Ago(daysAgo)), ("@e", state == "running" ? null : Ago(daysAgo - 0.05)));

    [Fact]
    public void TeamMessages_AnEndedDeliverableGoesWholeAfterAYear_WithItsRunsWakesAndRows()
    {
        var gone = Deliverable(500);
        Run(gone.Root, 500);
        Exec("INSERT INTO wakes (member_id, causation_seq, due_at, note, fired_seq, created_at) VALUES (11, @c, @a, 'look again', 0, @a);", ("@c", gone.Root), ("@a", Ago(500)));
        Exec("INSERT INTO deliverable_expiry (deliverable, warned_at) VALUES (@d, @a);", ("@d", gone.Root), ("@a", Ago(500)));
        Exec("INSERT INTO goals (id, name, created_at, updated_at) VALUES (1, 'Launch', @a, @a);", ("@a", Ago(600)));
        Exec("INSERT INTO deliverable_goals (deliverable, goal_id, set_at) VALUES (@d, 1, @a);", ("@d", gone.Root), ("@a", Ago(500)));
        Exec("INSERT INTO deliverable_pull_requests (deliverable, team_id, repo, head, base, state, at) VALUES (@d, 1, 'main', 'h', 'main', 'none', @a);", ("@d", gone.Root), ("@a", Ago(500)));
        Exec("INSERT INTO board_timeline (card_id, deliverable, member, kind, at, marker) VALUES (NULL, @d, 'Manager', 'marker', @a, 'expired');", ("@d", gone.Root), ("@a", Ago(500)));
        var recent = Deliverable(200); // ended, but inside the year
        Run(recent.Root, 200);
        var newest = Deliverable(5);
        Run(newest.Root, 5); // Ada's newest run
        ReadToEnd();

        var swept = _logs.Sweep();

        Assert.True(swept["messages"] > 0);
        Assert.Equal(0, MessagesOf(gone.Root));
        foreach (var table in new[] { "deliverable_heads WHERE id", "deliverable_teams WHERE deliverable", "deliverable_expiry WHERE deliverable", "deliverable_goals WHERE deliverable",
                     "deliverable_pull_requests WHERE deliverable", "board_timeline WHERE deliverable", "runs WHERE correlation_id" })
            Assert.Equal(0, Count($"SELECT count(*) FROM {table} = {gone.Root}"));
        Assert.Equal(0, Count("SELECT count(*) FROM wakes"));
        Assert.Equal(1, Count("SELECT count(*) FROM goals")); // the goal itself stays
        Assert.Equal(3, MessagesOf(recent.Root));
        Assert.Equal(1, Count($"SELECT count(*) FROM runs WHERE correlation_id = {recent.Root}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM deliverable_heads WHERE id = {recent.Root}"));
        Assert.Equal(3, MessagesOf(newest.Root));
    }

    /// <summary>A run of Ada caused by <paramref name="items"/>[0] and carrying each of them, in order.</summary>
    private long RunCarrying(double daysAgo, params long[] items)
    {
        Run(items[0], daysAgo);
        var id = Ids("SELECT max(id) FROM runs").Single();
        for (var i = 0; i < items.Length; i++)
            Exec("INSERT INTO run_items (run_id, position, seq) VALUES (@r, @p, @s);", ("@r", id), ("@p", i), ("@s", items[i]));
        return id;
    }

    [Fact]
    public void RunItems_GoWithTheirRunWhenItsDeliverableIsPruned_AndOtherRunsKeepTheirs()
    {
        var gone = Deliverable(500);
        var goneRun = RunCarrying(500, gone.Root, gone.Handback);
        var recent = Deliverable(200);
        var recentRun = RunCarrying(200, recent.Root, recent.Handback, recent.End!.Value);
        ReadToEnd();

        // The Runs log is the sandboxes' run records: pruning all of it leaves the bus's runs and their items.
        _logs.Prune("runs", "9999-12-31");
        Assert.Equal(5, Count("SELECT count(*) FROM run_items"));

        _logs.Sweep();

        Assert.Equal(0, Count($"SELECT count(*) FROM runs WHERE id = {goneRun}"));
        Assert.Equal(0, Count($"SELECT count(*) FROM run_items WHERE run_id = {goneRun}"));
        Assert.Equal([recent.Root, recent.Handback, recent.End!.Value], Ids($"SELECT seq FROM run_items WHERE run_id = {recentRun} ORDER BY position"));
    }

    [Fact]
    public void TeamMessages_FollowAChangedSetting_AndZeroKeepsThemForever()
    {
        var older = Deliverable(200);
        Deliverable(5);
        ReadToEnd();

        _logs.SetRetention("messages", 0);
        Assert.False(_logs.Sweep().ContainsKey("messages"));
        Assert.Equal(3, MessagesOf(older.Root));

        _logs.SetRetention("messages", 100);
        Assert.True(_logs.Sweep()["messages"] >= 3);
        Assert.Equal(0, MessagesOf(older.Root));
        Assert.Equal(3, Count("SELECT count(*) FROM messages"));
    }

    [Fact]
    public void TeamMessages_ADeliverableStillOpen_IsKeptHoweverOld()
    {
        var control = Deliverable(900);
        var neverEnded = Deliverable(800, ended: false);
        var reopened = Deliverable(800);
        Msg(MessageTypes.InstructionPrefix + "web/Ada", "web/Manager", 799, reopened.End); // told again after it ended
        ReadToEnd();

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(control.Root));
        Assert.Equal(2, MessagesOf(neverEnded.Root));
        Assert.Equal(4, MessagesOf(reopened.Root));
    }

    [Fact]
    public void TeamMessages_ADeliverableWithAQuestionNotAnswered_IsKept_AnAnsweredOneGoes()
    {
        var open = Deliverable(800);
        Msg(MessageTypes.NeedsDecision, "web/Ada", 799.5, open.Handback);
        // Asked, answered by the person, then ended.
        var answered = Msg(MessageTypes.InstructionPrefix + "web/Ada", MessageTypes.PersonSource, 800);
        var question = Msg(MessageTypes.NeedsDecision, "web/Ada", 799.9, answered);
        var answer = Msg(MessageTypes.InstructionPrefix + "web/Ada", MessageTypes.PersonSource, 799.8, question);
        var back = Msg(MessageTypes.Handback, "web/Ada", 799.7, answer);
        Msg(MessageTypes.DeliverableCompleted, "web/Manager", 799.6, back);
        Deliverable(1); // newer reports by Ada, so neither old one is her newest
        ReadToEnd();

        _logs.Sweep();

        Assert.Equal(4, MessagesOf(open.Root));
        Assert.Equal(0, MessagesOf(answered));
    }

    [Fact]
    public void TeamMessages_AQuestionFollowedOnlyByANudge_IsStillOpen_AndKeepsItsDeliverable()
    {
        // Asked; the person later told the asker something that is no reply to the question (a nudge), and it ended.
        var nudged = Deliverable(800, ended: false);
        Msg(MessageTypes.NeedsDecision, "web/Ada", 799.85, nudged.Handback);
        var nudge = Msg(MessageTypes.InstructionPrefix + "web/Ada", MessageTypes.PersonSource, 799.8, nudged.Handback);
        var back = Msg(MessageTypes.Handback, "web/Ada", 799.7, nudge);
        Msg(MessageTypes.DeliverableCompleted, "web/Manager", 799.6, back);
        Deliverable(1); // newer reports by Ada, so no old one is her newest
        ReadToEnd();

        _logs.Sweep();

        Assert.Equal(6, MessagesOf(nudged.Root));
    }

    [Fact]
    public void TeamMessages_AQuestionSettledByTheAnswerToALaterQuestionOfTheSameAsker_Goes()
    {
        // Ada asked twice (a second run asking the same thing); the person answered the second question only.
        var settled = Deliverable(800, ended: false);
        Msg(MessageTypes.NeedsDecision, "web/Ada", 799.9, settled.Handback);
        var again = Msg(MessageTypes.NeedsDecision, "web/Ada", 799.85, settled.Handback);
        var answer = Msg(MessageTypes.InstructionPrefix + "web/Ada", MessageTypes.PersonSource, 799.8, again);
        var back = Msg(MessageTypes.Handback, "web/Ada", 799.7, answer);
        Msg(MessageTypes.DeliverableCompleted, "web/Manager", 799.6, back);
        Deliverable(1);
        ReadToEnd();

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(settled.Root));
    }

    [Fact]
    public void TeamMessages_AtOrAfterASubscribersCursor_AreKept()
    {
        var read = Deliverable(800);
        var unread = Deliverable(700);
        Deliverable(1);
        ReadToEnd();
        // A subscriber that has read only up to the first deliverable's end: the second is after its cursor.
        Exec("INSERT INTO subscriptions (subscriber, type) VALUES ('web/Manager', 'agent.handback');");
        Exec("INSERT INTO cursors (subscriber, position) VALUES ('web/Manager', @p);", ("@p", read.End!.Value + 1));

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(read.Root));
        Assert.Equal(3, MessagesOf(unread.Root));
    }

    [Fact]
    public void TeamMessages_ASubscriptionWithNoCursorYet_KeepsEverything()
    {
        var old = Deliverable(800);
        Deliverable(1);
        ReadToEnd();
        Assert.True(_logs.PrunePreview("messages", _logs.CutoffFor(365)).Count > 0); // it would go, before the subscription
        Exec("INSERT INTO subscriptions (subscriber, type) VALUES ('web/Manager', 'agent.handback');");

        _logs.Sweep();

        Assert.Equal(3, MessagesOf(old.Root));
    }

    [Fact]
    public void TeamMessages_TheBoardsProjectorHasNotReadPast_AreKept()
    {
        var read = Deliverable(800);
        var unread = Deliverable(700);
        Deliverable(1);
        ReadToEnd();
        Exec("UPDATE board_cursor SET seq = @s;", ("@s", unread.Root));

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(read.Root));
        Assert.Equal(3, MessagesOf(unread.Root));
    }

    [Fact]
    public void TeamMessages_AMessageWaitingForDelivery_KeepsItsDeliverable()
    {
        var control = Deliverable(900);
        var waiting = Deliverable(800);
        Deliverable(1);
        ReadToEnd();
        Exec("INSERT INTO pending_deliveries (subscriber, seq) VALUES ('web/Ada', @s);", ("@s", waiting.Handback));

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(control.Root));
        Assert.Equal(3, MessagesOf(waiting.Root));
    }

    [Fact]
    public void TeamMessages_ACardOnTheBoardOrARunGoingOrAMembersNewestRun_KeepsItsDeliverable()
    {
        var control = Deliverable(900);
        var carded = Deliverable(800);
        Card("in-progress", 1, deliverable: carded.Root);
        var running = Deliverable(800);
        Run(running.Root, 800, "running");
        var lastRun = Deliverable(800);
        Exec("INSERT INTO members (id, team_id, name, role, cli, instructions, created_at) VALUES (12, 1, 'Kofi', 'member', 'claude', '', @t);", ("@t", Ago(900)));
        Exec("INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at, ended_at) VALUES (12, 1, @c, @c, 1, 'completed', @a, @a, @a);",
            ("@c", lastRun.Root), ("@a", Ago(800)));
        Deliverable(1);
        Run(Count("SELECT max(seq) FROM messages"), 1); // Ada's newest run is in the newest deliverable
        ReadToEnd();

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(control.Root));
        Assert.Equal(3, MessagesOf(carded.Root));
        Assert.Equal(3, MessagesOf(running.Root));
        Assert.Equal(3, MessagesOf(lastRun.Root));
    }

    [Fact]
    public void TeamMessages_AMembersNewestReport_KeepsItsDeliverable()
    {
        var older = Deliverable(900);
        var newest = Deliverable(800); // Ada's newest hand-back, however old: her card's status line
        ReadToEnd();

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(older.Root));
        Assert.Equal(3, MessagesOf(newest.Root));
    }

    [Fact]
    public void TeamMessages_AnOldAppEventGoes_OneAfterACursorStays()
    {
        var oldEvent = Msg("team.created", "app", 800);
        var laterEvent = Msg("team.created", "app", 700);
        Deliverable(1);
        ReadToEnd();
        Exec("INSERT INTO subscriptions (subscriber, type) VALUES ('web/Manager', 'team.created');");
        Exec("INSERT INTO cursors (subscriber, position) VALUES ('web/Manager', @p);", ("@p", laterEvent));

        _logs.Sweep();

        Assert.Equal(0, MessagesOf(oldEvent));
        Assert.Equal(1, MessagesOf(laterEvent));
    }

    [Fact]
    public void TeamMessages_PreviewCountsWithoutDeleting_AndMatchesThePrune()
    {
        Deliverable(800);
        Deliverable(1);
        ReadToEnd();
        var cutoff = _logs.CutoffFor(365);

        var preview = _logs.PrunePreview("messages", cutoff);

        Assert.True(preview.Count > 0);
        Assert.Equal(6, Count("SELECT count(*) FROM messages"));
        Assert.Equal(preview.Count, _logs.Prune("messages", cutoff));
        Assert.Equal(3, Count("SELECT count(*) FROM messages"));
    }

    // ------------------------------------------------------------------ folder requests (Approvals)

    private long FolderAsk(string state, double askedDaysAgo, double? decidedDaysAgo)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO folder_asks (at, team_id, member_id, member, asked_by, path, access, reason, state, decided_by, decided_at)
            VALUES (@a, 1, 11, 'web/Ada', 'web/Ada', @p, 'read', 'read the specs', @s, @by, @d) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("@a", Ago(askedDaysAgo));
        cmd.Parameters.AddWithValue("@p", "C:/specs/" + Guid.NewGuid().ToString("N"));
        cmd.Parameters.AddWithValue("@s", state);
        cmd.Parameters.AddWithValue("@by", state == "pending" ? DBNull.Value : "pat");
        cmd.Parameters.AddWithValue("@d", decidedDaysAgo is { } d ? Ago(d) : DBNull.Value);
        var id = Convert.ToInt64(cmd.ExecuteScalar());
        Exec("INSERT INTO folder_ask_events (ask_id, at, kind) VALUES (@i, @a, 'asked');", ("@i", id), ("@a", Ago(askedDaysAgo)));
        return id;
    }

    [Fact]
    public void FolderRequests_AnsweredOnesGoWithTheApprovalsCutoff_AWaitingOneNever()
    {
        var answeredLongAgo = FolderAsk("approved", 500, 400);
        var answeredLately = FolderAsk("denied", 500, 10);
        var waiting = FolderAsk("pending", 900, null);
        Assert.Equal(3, Count("SELECT count(*) FROM folder_asks"));
        Assert.Equal(3, _logs.Query(new LogQuery("approvals"))["total"]!.GetValue<long>()); // the Approvals log shows them

        _logs.Sweep();

        Assert.Equal(0, Count($"SELECT count(*) FROM folder_asks WHERE id = {answeredLongAgo}"));
        Assert.Equal(0, Count($"SELECT count(*) FROM folder_ask_events WHERE ask_id = {answeredLongAgo}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM folder_asks WHERE id = {answeredLately}"));
        Assert.Equal(1, Count($"SELECT count(*) FROM folder_asks WHERE id = {waiting}"));

        _logs.SetRetention("approvals", 0);
        Assert.Equal(0, _logs.Prune("approvals", "0000"));
        _logs.Sweep();
        Assert.Equal(2, Count("SELECT count(*) FROM folder_asks"));
        Assert.Equal(2, _logs.Prune("approvals", "9999-12-31")); // the answered one and its event; the waiting one stays
        Assert.Equal(waiting, Count("SELECT id FROM folder_asks"));
    }

    // ------------------------------------------------------------------ terminal sessions (Runs)

    private long Session(string state, double startedDaysAgo, double? endedDaysAgo)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO sessions (member_id, queue_id, state, queued_at, started_at, ended_at) VALUES (11, 1, @s, @a, @a, @e) RETURNING id;";
        cmd.Parameters.AddWithValue("@s", state);
        cmd.Parameters.AddWithValue("@a", Ago(startedDaysAgo));
        cmd.Parameters.AddWithValue("@e", endedDaysAgo is { } e ? Ago(e) : DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public void TerminalSessions_EndedOnesGoWithTheRunsCutoff_ALiveOneNever()
    {
        var endedLongAgo = Session("ended", 500, 499);
        var endedLately = Session("stopped", 500, 10);
        var live = Session("running", 900, null);

        _logs.SetRetention("runs", 0);
        _logs.Sweep();
        Assert.Equal(3, Count("SELECT count(*) FROM sessions"));

        _logs.SetRetention("runs", 365);
        _logs.Sweep();

        Assert.Equal([endedLately, live], Ids("SELECT id FROM sessions ORDER BY id"));
        Assert.DoesNotContain(endedLongAgo, Ids("SELECT id FROM sessions"));
        _logs.Prune("runs", "9999-12-31");
        Assert.Equal([live], Ids("SELECT id FROM sessions"));
    }

    // ------------------------------------------------------------------ code events

    private void CodeEvent(string sha, double atDaysAgo, double recordedDaysAgo) =>
        Exec("INSERT INTO code_events (kind, team, member, branch, sha, message, at, recorded_at) VALUES ('commit', 'web', 'Ada', 'members/ada', @s, 'a change', @a, @r);",
            ("@s", sha), ("@a", Ago(atDaysAgo)), ("@r", Ago(recordedDaysAgo)));

    [Fact]
    public void CodeEvents_AreALogOfTheirOwn_KeptAYearByWhenTheyWereRecorded()
    {
        CodeEvent("old", 900, 400);
        CodeEvent("oldcommitarrivedlately", 900, 10); // a commit made long ago that reached the team repository lately
        CodeEvent("new", 5, 5);
        var source = Assert.Single(_logs.Sources().Select(s => s!.AsObject()), s => s["id"]!.GetValue<string>() == "code");
        Assert.True(source["prunable"]!.GetValue<bool>());
        Assert.Equal(365, source["retentionDays"]!.GetValue<int>());
        Assert.Equal(3, _logs.Query(new LogQuery("code", Team: "web"))["total"]!.GetValue<long>());
        Assert.Equal(3, _logs.Query(new LogQuery("code", Member: "web/Ada"))["total"]!.GetValue<long>());

        _logs.SetRetention("code", 0);
        Assert.False(_logs.Sweep().ContainsKey("code"));
        _logs.SetRetention("code", 365);
        Assert.Equal(1, _logs.Sweep()["code"]);

        Assert.Equal(0, Count("SELECT count(*) FROM code_events WHERE sha = 'old'"));
        Assert.Equal(2, Count("SELECT count(*) FROM code_events"));
    }

    // ------------------------------------------------------------------ Concierge chats

    /// <summary>A Concierge chat with one message from the person and an answer, last updated <paramref name="daysAgo"/>.</summary>
    private void Chat(string id, double daysAgo, double? messageDaysAgo = null)
    {
        Exec("INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES (@id, 'a chat', 'claude', 1, @a, @a);",
            ("@id", id), ("@a", Ago(daysAgo)));
        Exec("INSERT INTO concierge_messages (conversation_id, role, text, at) VALUES (@id, 'user', 'how is web?', @m), (@id, 'assistant', 'fine', @m);",
            ("@id", id), ("@m", Ago(messageDaysAgo ?? daysAgo)));
    }

    private void Watch(string id, string state, double createdDaysAgo, double? endedDaysAgo) =>
        Exec("INSERT INTO concierge_watches (conversation_id, team, what, since_seq, created_at, expires_at, state, ended_at) VALUES (@id, 'web', 'the release', 0, @c, @c, @s, @e);",
            ("@id", id), ("@c", Ago(createdDaysAgo)), ("@s", state), ("@e", endedDaysAgo is { } e ? Ago(e) : null));

    private void Plan(string id, string state, double createdDaysAgo, double? endedDaysAgo)
    {
        Exec("INSERT INTO concierge_plans (conversation_id, message_id, agreed_at, team, team_id, deliverable, step_count, since_seq, created_at, expires_at, state, ended_at) VALUES (@id, 1, @c, 'web', 1, 1, 1, 0, @c, @c, @s, @e);",
            ("@id", id), ("@c", Ago(createdDaysAgo)), ("@s", state), ("@e", endedDaysAgo is { } e ? Ago(e) : null));
        Exec("INSERT INTO concierge_plan_steps (plan_id, n, tool, team, team_id, args, text, detail) SELECT max(id), 1, 'team_pause', 'web', 1, '{}', 'x', 'x' FROM concierge_plans;");
    }

    [Fact]
    public void ConciergeChats_AChatWithAnActivePlanStays_AndEndedPlansGoWithTheirSteps()
    {
        const string planned = "0123456789ab0000000000000000000a", ended = "1123456789ab0000000000000000000b", newest = "2123456789ab0000000000000000000c";
        Chat(planned, 600);
        Plan(planned, "active", 600, null);
        Plan(planned, "stopped", 700, 690); // ended long ago: goes, though its chat stays
        Chat(ended, 500);
        Plan(ended, "done", 500, 499);
        Chat(newest, 380);
        _logs.SetRetention("concierge", 365);
        _logs.Sweep();

        Assert.Equal(3, ChatRows(planned));
        Assert.Equal(0, ChatRows(ended));
        Assert.Equal(1, Count("SELECT count(*) FROM concierge_plans"));
        Assert.Equal(1, Count("SELECT count(*) FROM concierge_plans WHERE state = 'active'"));
        Assert.Equal(1, Count("SELECT count(*) FROM concierge_plan_steps"));
    }

    /// <summary>A log service whose data folder is "data" under an app root, so it can find the chats' folders.</summary>
    private (LogService Logs, string Root) WithAppRoot()
    {
        var root = Path.Combine(_db.Dir, "app");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        return (new LogService(Path.Combine(root, "data"), _db.ConnectionString, new Fixed(Now)), root);
    }

    private static string ChatFolder(string root, string id)
    {
        var folder = Path.Combine(root, "teams", "_concierge", "members", "c-" + id[..12]);
        Directory.CreateDirectory(Path.Combine(folder, "home"));
        File.WriteAllText(Path.Combine(folder, "home", "picture.png"), "png");
        return folder;
    }

    private long ChatRows(string id) => Count($"SELECT count(*) FROM concierge_conversations WHERE id = '{id}'") + Count($"SELECT count(*) FROM concierge_messages WHERE conversation_id = '{id}'");

    [Fact]
    public void ConciergeChats_AQuietChatGoesWholeWithItsFolder_TheNewestAWatchedAndARecentOneStay()
    {
        var (logs, root) = WithAppRoot();
        const string quiet = "0123456789ab0000000000000000000a", watched = "1123456789ab0000000000000000000b",
            talkedLately = "2123456789ab0000000000000000000c", newest = "3123456789ab0000000000000000000d";
        Chat(quiet, 400);
        Watch(quiet, "done", 450, 420);
        var quietFolder = ChatFolder(root, quiet);
        Chat(watched, 600);
        Watch(watched, "active", 600, null);
        Watch(watched, "expired", 700, 690); // ended long ago: goes, though its chat stays
        Chat(talkedLately, 500, messageDaysAgo: 3);
        Chat(newest, 380); // the newest chat, however old
        var newestFolder = ChatFolder(root, newest);
        Assert.Equal(8, logs.Query(new LogQuery("concierge", Team: "web"))["total"]!.GetValue<long>());

        logs.SetRetention("concierge", 0);
        Assert.False(logs.Sweep().ContainsKey("concierge"));
        Assert.True(Directory.Exists(quietFolder));
        logs.SetRetention("concierge", 365);
        logs.Sweep();

        Assert.Equal(0, ChatRows(quiet));
        Assert.Equal(0, Count($"SELECT count(*) FROM concierge_watches WHERE conversation_id = '{quiet}'"));
        Assert.False(Directory.Exists(quietFolder));
        Assert.Equal(3, ChatRows(watched));
        Assert.Equal(1, Count($"SELECT count(*) FROM concierge_watches WHERE conversation_id = '{watched}' AND state = 'active'"));
        Assert.Equal(1, Count($"SELECT count(*) FROM concierge_watches WHERE conversation_id = '{watched}'")); // the expired one went
        Assert.Equal(3, ChatRows(talkedLately));
        Assert.Equal(3, ChatRows(newest));
        Assert.True(Directory.Exists(newestFolder));
    }

    [Fact]
    public void ConciergeChats_APruneReportsEachDeletedChatOnce_WithItsTitle_AndNotTheOnesThatStay()
    {
        var (logs, _) = WithAppRoot();
        const string quiet = "0123456789ab0000000000000000000a", untitled = "1123456789ab0000000000000000000b",
            newest = "3123456789ab0000000000000000000d";
        Chat(quiet, 400);
        Chat(untitled, 410);
        Exec("UPDATE concierge_conversations SET title = '' WHERE id = @id;", ("@id", untitled));
        Chat(newest, 5);
        var reported = new List<(string Id, string Title)>();
        logs.ChatsPruned = (id, title) => reported.Add((id, title));

        logs.SetRetention("concierge", 365);
        logs.Sweep();
        logs.Sweep();

        Assert.Equal(2, reported.Count);
        Assert.Contains((quiet, "a chat"), reported);
        Assert.Contains((untitled, ""), reported);
        Assert.Equal(0, ChatRows(quiet));
        Assert.Equal(3, ChatRows(newest));
    }

    [Fact]
    public void ConciergeChats_AFolderThatIsALinkOrSharedWithAChatThatStays_IsNotDeleted()
    {
        var (logs, root) = WithAppRoot();
        const string linked = "0123456789ab0000000000000000000a", sharer = "1123456789ab0000000000000000000b",
            sharerTwin = "1123456789ab0000000000000000000f", newest = "3123456789ab0000000000000000000d";
        Chat(linked, 400);
        var linkedFolder = ChatFolder(root, linked);
        Chat(sharer, 400);
        var sharedFolder = ChatFolder(root, sharer);
        Chat(sharerTwin, 10); // the same first 12 characters, so the same folder, and it stays
        Chat(newest, 5);
        Yawble.Core.Ops.PathLinks.SeenAsLink.Value = p => string.Equals(Path.GetFullPath(p), Path.GetFullPath(linkedFolder), StringComparison.OrdinalIgnoreCase);
        try { logs.Sweep(); }
        finally { Yawble.Core.Ops.PathLinks.SeenAsLink.Value = null; }

        Assert.Equal(0, ChatRows(linked));
        Assert.True(File.Exists(Path.Combine(linkedFolder, "home", "picture.png")));
        Assert.Equal(0, ChatRows(sharer));
        Assert.True(Directory.Exists(sharedFolder));
        Assert.Equal(3, ChatRows(sharerTwin));
    }

    // ------------------------------------------------------------------ script chats and proposals

    private long Script(string name)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO scripts (name, key, created_at, updated_at) VALUES (@n, @n, @a, @a) RETURNING id;";
        cmd.Parameters.AddWithValue("@n", name);
        cmd.Parameters.AddWithValue("@a", Ago(900));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private long Turn(long script, string role, double daysAgo, string? undo = null)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO script_code_messages (script_id, role, text, at, state, undo) VALUES (@s, @r, 'a turn', @a, @st, @u) RETURNING id;";
        cmd.Parameters.AddWithValue("@s", script);
        cmd.Parameters.AddWithValue("@r", role);
        cmd.Parameters.AddWithValue("@a", Ago(daysAgo));
        cmd.Parameters.AddWithValue("@st", role == "assistant" ? "done" : DBNull.Value);
        cmd.Parameters.AddWithValue("@u", (object?)undo ?? DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private long Proposal(string name, string state, double createdDaysAgo, double? answeredDaysAgo)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO script_proposals (team_id, name, does, replaces, proposed_by, state, created_at, answered_at) VALUES (1, @n, 'checks', 'the checks', 'web/Manager', @s, @c, @a) RETURNING id;";
        cmd.Parameters.AddWithValue("@n", name);
        cmd.Parameters.AddWithValue("@s", state);
        cmd.Parameters.AddWithValue("@c", Ago(createdDaysAgo));
        cmd.Parameters.AddWithValue("@a", answeredDaysAgo is { } a ? Ago(a) : DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Fact]
    public void ScriptChats_OldTurnsGo_ButEachSidesNewestAndATurnUndoCanTakeBack()
    {
        var script = Script("nightly");
        var oldAsk = Turn(script, "user", 800);
        var undoable = Turn(script, "assistant", 799, undo: "ready");
        var oldAnswer = Turn(script, "assistant", 700);
        var lastAsk = Turn(script, "user", 600);
        var lastAnswer = Turn(script, "assistant", 599);
        var quiet = Script("weekly");
        var onlyAsk = Turn(quiet, "user", 900);

        _logs.SetRetention("scriptdesign", 0);
        Assert.False(_logs.Sweep().ContainsKey("scriptdesign"));
        _logs.SetRetention("scriptdesign", 365);
        _logs.Sweep();

        Assert.Equal([undoable, lastAsk, lastAnswer], Ids($"SELECT id FROM script_code_messages WHERE script_id = {script} ORDER BY id"));
        Assert.DoesNotContain(oldAsk, Ids("SELECT id FROM script_code_messages"));
        Assert.DoesNotContain(oldAnswer, Ids("SELECT id FROM script_code_messages"));
        Assert.Equal([onlyAsk], Ids($"SELECT id FROM script_code_messages WHERE script_id = {quiet}"));
    }

    [Fact]
    public void ScriptProposals_AnsweredOnesGoAfterAYear_ButWaitingNeverAndTheNewestOfEachName()
    {
        var oldCreated = Proposal("Nightly checks", "created", 800, 790);
        var newestOfName = Proposal("Nightly checks", "later", 700, 600);
        var never = Proposal("Release notes", "never", 900, 890);
        var waiting = Proposal("Weekly report", "open", 900, null);
        var oldLater = Proposal("Tidy", "later", 900, 800);
        var newerTidy = Proposal("tidy", "created", 100, 90);
        Assert.Equal(6, _logs.Query(new LogQuery("scriptdesign", Team: "web"))["total"]!.GetValue<long>());

        _logs.Sweep();

        Assert.Equal([newestOfName, never, waiting, newerTidy], Ids("SELECT id FROM script_proposals ORDER BY id"));
        Assert.DoesNotContain(oldCreated, Ids("SELECT id FROM script_proposals"));
        Assert.DoesNotContain(oldLater, Ids("SELECT id FROM script_proposals"));
    }
}
