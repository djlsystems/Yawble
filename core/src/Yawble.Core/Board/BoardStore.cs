using System.Globalization;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Board;

/// <summary>
/// One card on a team's board (0014_board.sql). ClearedAt (0037): the person hid this Done card from the board view.
/// EndedAt / EndedHow (0045): when its deliverable's end ended it, and how (completed, closed or expired); null while it is live.
/// StartedAt / Rebuilt (0047): when it first had a member and was queued or told; its timeline was rebuilt from its trail.
/// </summary>
public sealed record CardRow(
    long Id, string Team, string? Member, string? Item, string Title, string Body, string Status, string Lane,
    bool Placed, bool AwaitingManager, long? Deliverable, string CreatedAt, string UpdatedAt, string? ClearedAt = null,
    string? EndedAt = null, string? EndedHow = null, string? StartedAt = null, bool Rebuilt = false);

/// <summary>
/// A line of a card's (or a card-less member's) timeline (0047): a state, a stall, a hold or a marker.
/// </summary>
public sealed record TimelineLine(long Id, long? CardId, long? Deliverable, string? Member, string Kind, string At, string? Until,
    string? Category, bool Done, string? Marker, bool Rebuilt);

/// <summary>A line of a card's history: who did what, oldest first.</summary>
public sealed record TrailRow(long Id, string At, string Source, string Kind, string Text);

/// <summary>A backlog item; its label is B and the id, three digits at least (B007). Its type is one of <see cref="BacklogTypes.All"/>.</summary>
public sealed record ItemRow(
    long Id, string? Team, string Title, string Body, string State, double Position, string? ArchivedAt,
    string? DispatchedTeam, long? DispatchedDeliverable, string? DispatchedAt, string CreatedAt, string UpdatedAt,
    string Type = BacklogTypes.Other)
{
    public string Label => BoardStore.Label(Id);
}

/// <summary>The board's cards and their trails, the backlog, and how far the projector has read the bus.</summary>
public sealed partial class BoardStore(string connectionString, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    public static string Label(long itemId) => "B" + itemId.ToString("000", CultureInfo.InvariantCulture);

    /// <summary>B007, b7 or 7 as an item id; null when it is none of those.</summary>
    public static long? ItemId(string? label)
    {
        var s = (label ?? "").Trim();
        if (s.StartsWith('B') || s.StartsWith('b')) s = s[1..];
        return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
    }

    // ---------------------------------------------------------------- cards

    // A card's team is read through its team id (0099): the team's name as it is now.
    private static readonly string CardColumns = $"id, {TeamLink.NameOf("team_id", "team")}, member, item, title, body, status, lane, placed, awaiting_manager, deliverable, created_at, updated_at, cleared_at, ended_at, ended_how, started_at, timeline_rebuilt";

    /// <summary>The card's team is the team the parameter $t names (in any letter case), by its id.</summary>
    private static readonly string OfTeam = TeamLink.Is("team_id", "$t");

    private static CardRow ReadCard(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.StringOrNull(2), r.StringOrNull(3),
        r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetInt64(8) != 0, r.GetInt64(9) != 0,
        r.LongOrNull(10), r.GetString(11), r.GetString(12), r.StringOrNull(13),
        r.StringOrNull(14), r.StringOrNull(15),
        r.StringOrNull(16), r.GetInt64(17) != 0);

    public IReadOnlyList<CardRow> Cards(string? team = null) =>
        Query($"SELECT {CardColumns} FROM board_cards {(team is null ? "" : "WHERE " + OfTeam)} ORDER BY updated_at DESC, id DESC;",
            ReadCard, team is null ? [] : [("$t", team)]);

    public CardRow? Card(long id) => Query($"SELECT {CardColumns} FROM board_cards WHERE id = $id;", ReadCard, ("$id", id)).FirstOrDefault();

    /// <summary>The member's card in this deliverable (the newest, when there are several).</summary>
    public CardRow? CardOf(string team, string member, long deliverable) =>
        Query($"SELECT {CardColumns} FROM board_cards WHERE {OfTeam} AND member = $m COLLATE NOCASE AND deliverable = $w ORDER BY id DESC LIMIT 1;",
            ReadCard, ("$t", team), ("$m", member), ("$w", deliverable)).FirstOrDefault();

    /// <summary>The member's card it is most likely working on: its newest card not in Done.</summary>
    public CardRow? OpenCardOf(string team, string member) =>
        Query($"SELECT {CardColumns} FROM board_cards WHERE {OfTeam} AND member = $m COLLATE NOCASE AND lane <> 'done' ORDER BY updated_at DESC, id DESC LIMIT 1;",
            ReadCard, ("$t", team), ("$m", member)).FirstOrDefault();

    public IReadOnlyList<CardRow> CardsOfDeliverable(long deliverable) =>
        Query($"SELECT {CardColumns} FROM board_cards WHERE deliverable = $w;", ReadCard, ("$w", deliverable));

    public CardRow AddCard(string team, string? member, string? item, string title, string body, string status, string lane, long? deliverable, string? at = null)
    {
        var now = at ?? Now();
        var id = Scalar(
            $"""
            INSERT INTO board_cards (team, team_id, member, item, title, body, status, lane, deliverable, created_at, updated_at)
            VALUES ($t, {TeamLink.IdOf("$t")}, $m, $i, $title, $body, $s, $l, $w, $now, $now) RETURNING id;
            """,
            ("$t", team), ("$m", (object?)member ?? DBNull.Value), ("$i", (object?)item ?? DBNull.Value), ("$title", Clip(title, 80)),
            ("$body", body), ("$s", status), ("$l", lane), ("$w", (object?)deliverable ?? DBNull.Value), ("$now", now));
        var card = Card(id)!;
        RecordState(card, now);
        return Card(id)!;
    }

    /// <summary>Raised when a cleared card un-clears itself by leaving Done (<see cref="Save"/>): open boards refresh.</summary>
    public Action? Uncleared { get; set; }

    /// <summary>
    /// Writes a card's changeable fields back, and its updated time. A card leaving Done is live work again: it is no
    /// longer cleared from the board (whoever moved it: the person, an agent's board tool, or the projector), and
    /// <see cref="Uncleared"/> says so when it was. A change of the card's time category is a line of its timeline (0047),
    /// at <paramref name="stateAt"/> when given (an expired deliverable's cards end at its last activity), else at the save's time.
    /// </summary>
    public void Save(CardRow c, string? at = null, string? stateAt = null)
    {
        EnsureTimeline(c.Id);
        var uncleared = c.Lane != "done"
            && Exec("UPDATE board_cards SET cleared_at = NULL WHERE id = $id AND cleared_at IS NOT NULL;", ("$id", c.Id)) > 0;
        Exec(
            """
            UPDATE board_cards SET member = $m, item = $i, title = $title, body = $body, status = $s, lane = $l, placed = $p,
                   awaiting_manager = $a, deliverable = $w, updated_at = $now WHERE id = $id;
            """,
            ("$m", (object?)c.Member ?? DBNull.Value), ("$i", (object?)c.Item ?? DBNull.Value), ("$title", Clip(c.Title, 80)), ("$body", c.Body),
            ("$s", c.Status), ("$l", c.Lane), ("$p", c.Placed ? 1 : 0), ("$a", c.AwaitingManager ? 1 : 0),
            ("$w", (object?)c.Deliverable ?? DBNull.Value), ("$now", at ?? Now()), ("$id", c.Id));
        RecordState(c, stateAt ?? at ?? Now());
        if (uncleared) Uncleared?.Invoke();
    }

    // ---------------------------------------------------------------- timelines (0047)

    private const string TimelineColumns = "id, card_id, deliverable, member, kind, at, until, category, done, marker, rebuilt";

    private static TimelineLine ReadLine(SqliteDataReader r) => new(
        r.GetInt64(0), r.LongOrNull(1), r.LongOrNull(2), r.StringOrNull(3),
        r.GetString(4), r.GetString(5), r.StringOrNull(6), r.StringOrNull(7),
        r.GetInt64(8) != 0, r.StringOrNull(9), r.GetInt64(10) != 0);

    /// <summary>
    /// The card's category now, as a state line, when it differs from its last one (a Scheduled line in between does not
    /// count: saving the same state again leaves the wake standing). Also its started time: the first save with a member
    /// and queued.
    /// </summary>
    private void RecordState(CardRow c, string at)
    {
        var category = TimeCategories.OfState(c.Member, c.Status, c.Lane);
        var done = c.Lane == Lanes.Done;
        var lastBase = Query($"SELECT {TimelineColumns} FROM board_timeline WHERE card_id = $c AND kind = 'state' AND category <> $s ORDER BY at DESC, id DESC LIMIT 1;",
            ReadLine, ("$c", c.Id), ("$s", TimeCategories.Scheduled)).FirstOrDefault();
        if (lastBase is null || lastBase.Category != category || lastBase.Done != done
            || !string.Equals(lastBase.Member, c.Member, StringComparison.OrdinalIgnoreCase))
            AddLine(c.Id, c.Deliverable, c.Member, "state", at, null, category, done, null, false);
        if (c.Member is not null && c.Status == "queued")
            Exec("UPDATE board_cards SET started_at = $at WHERE id = $id AND started_at IS NULL;", ("$at", at), ("$id", c.Id));
    }

    /// <summary>The card waits for its wake (wake_me) until <paramref name="until"/>: Scheduled; then Done again when it is in Done.</summary>
    public void AddScheduled(CardRow c, string at, string until) =>
        AddLine(c.Id, c.Deliverable, c.Member, "state", at, until, TimeCategories.Scheduled, c.Lane == Lanes.Done, null, false);

    /// <summary>
    /// A run's stall or lease wait (kind stall or hold), on a card or, with no card, on the member's work in the deliverable.
    /// A hold with no end is work put back to wait for the lease: it lasts until the member's next run in the deliverable starts.
    /// </summary>
    public void AddSpan(long? cardId, long? deliverable, string? member, string kind, string start, string? end)
    {
        if (cardId is { } id) EnsureTimeline(id);
        AddLine(cardId, deliverable, member, kind, start, end, null, false, null, false);
    }

    public void AddMarker(long? cardId, long? deliverable, string? member, string marker, string at)
    {
        if (cardId is { } id) EnsureTimeline(id);
        AddLine(cardId, deliverable, member, "marker", at, null, null, false, marker, false);
    }

    private void AddLine(long? cardId, long? deliverable, string? member, string kind, string at, string? until, string? category, bool done, string? marker, bool rebuilt) =>
        Exec("INSERT INTO board_timeline (card_id, deliverable, member, kind, at, until, category, done, marker, rebuilt) VALUES ($c, $w, $m, $k, $at, $u, $cat, $d, $mk, $r);",
            ("$c", (object?)cardId ?? DBNull.Value), ("$w", (object?)deliverable ?? DBNull.Value), ("$m", (object?)member ?? DBNull.Value),
            ("$k", kind), ("$at", at), ("$u", (object?)until ?? DBNull.Value), ("$cat", (object?)category ?? DBNull.Value),
            ("$d", done ? 1 : 0), ("$mk", (object?)marker ?? DBNull.Value), ("$r", rebuilt ? 1 : 0));

    /// <summary>A card's timeline lines, oldest first (filled in from its trail first, for a card made before 0047).</summary>
    public IReadOnlyList<TimelineLine> Timeline(long cardId)
    {
        EnsureTimeline(cardId);
        return Query($"SELECT {TimelineColumns} FROM board_timeline WHERE card_id = $c ORDER BY at, id;", ReadLine, ("$c", cardId));
    }

    /// <summary>The lines of members' work in the deliverable that is on none of its cards (card_id NULL).</summary>
    public IReadOnlyList<TimelineLine> LooseTimeline(long deliverable) =>
        Query($"SELECT {TimelineColumns} FROM board_timeline WHERE card_id IS NULL AND deliverable = $w ORDER BY at, id;", ReadLine, ("$w", deliverable));

    /// <summary>
    /// Fills in a card's timeline from its board_trail lines once, for a card made before 0047 (<see cref="TimelineRebuild"/>):
    /// its lines are marked rebuilt, and so is the card. Claimed and written in one transaction, so it happens once.
    /// </summary>
    public void EnsureTimeline(long cardId)
    {
        using var lease = Use();
        var c = lease.Connection;
        using (var probe = Command(c, "SELECT timeline_rebuild FROM board_cards WHERE id = $id;", [("$id", cardId)]))
            if (probe.ExecuteScalar() is not long pending || pending == 0) return;
        using var work = lease.Begin("ensure_timeline");
        var tx = work.Transaction;
        using (var claim = Command(c, "UPDATE board_cards SET timeline_rebuild = 0, timeline_rebuilt = 1 WHERE id = $id AND timeline_rebuild = 1;", [("$id", cardId)]))
        {
            claim.Transaction = tx;
            if (claim.ExecuteNonQuery() == 0) { work.Rollback(); return; }
        }
        CardRow? card;
        using (var read = Command(c, $"SELECT {CardColumns} FROM board_cards WHERE id = $id;", [("$id", cardId)]))
        {
            read.Transaction = tx;
            using var r = read.ExecuteReader();
            card = r.Read() ? ReadCard(r) : null;
        }
        var trail = new List<TrailRow>();
        using (var read = Command(c, "SELECT id, at, source, kind, text FROM board_trail WHERE card_id = $c ORDER BY id;", [("$c", cardId)]))
        {
            read.Transaction = tx;
            using var r = read.ExecuteReader();
            while (r.Read()) trail.Add(new TrailRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)));
        }
        if (card is null) { work.Rollback(); return; }
        var rebuilt = TimelineRebuild.FromTrail(card, trail);
        foreach (var l in rebuilt.Lines)
        {
            using var insert = Command(c,
                "INSERT INTO board_timeline (card_id, deliverable, member, kind, at, until, category, done, marker, rebuilt) VALUES ($c, $w, $m, $k, $at, $u, $cat, $d, $mk, 1);",
                [("$c", cardId), ("$w", (object?)card.Deliverable ?? DBNull.Value), ("$m", (object?)l.Member ?? DBNull.Value), ("$k", l.Kind), ("$at", l.At),
                 ("$u", (object?)l.Until ?? DBNull.Value), ("$cat", (object?)l.Category ?? DBNull.Value), ("$d", l.Done ? 1 : 0), ("$mk", (object?)l.Marker ?? DBNull.Value)]);
            insert.Transaction = tx;
            insert.ExecuteNonQuery();
        }
        if (rebuilt.StartedAt is { } started)
            using (var set = Command(c, "UPDATE board_cards SET started_at = $at WHERE id = $id AND started_at IS NULL;", [("$at", started), ("$id", cardId)]))
            {
                set.Transaction = tx;
                set.ExecuteNonQuery();
            }
        work.Commit();
    }

    /// <summary>The runs of a deliverable: who, queued, started, ended (null while running; an interrupted one ends where it started).</summary>
    public IReadOnlyList<RunSpan> RunsOf(long deliverable) =>
        Query(
            "SELECT m.name, r.queued_at, r.started_at, r.ended_at, r.state FROM runs r JOIN members m ON m.id = r.member_id WHERE r.correlation_id = $w ORDER BY r.id;",
            r =>
            {
                var queued = Time(r.GetString(1));
                var started = Time(r.GetString(2));
                DateTimeOffset? ended = r.IsDBNull(3) ? (r.GetString(4) == "running" ? null : started) : Time(r.GetString(3));
                return new RunSpan(r.GetString(0), queued < started ? queued : started, started, ended);
            }, ("$w", deliverable));

    /// <summary>The host task runs a member asked in this deliverable that ran or queued (not those refused before they started), oldest first.</summary>
    public IReadOnlyList<HostRunSpan> HostRunsOf(long deliverable) =>
        HostRunsOfDeliverables([deliverable]).GetValueOrDefault(deliverable) ?? [];

    /// <summary>The same for many deliverables at once, by deliverable.</summary>
    public IReadOnlyDictionary<long, IReadOnlyList<HostRunSpan>> HostRunsOfDeliverables(IReadOnlyCollection<long> deliverables)
    {
        if (deliverables.Count == 0) return new Dictionary<long, IReadOnlyList<HostRunSpan>>();
        IReadOnlyList<(long Deliverable, HostRunSpan Run)> rows;
        try
        {
            rows = Query(
                """
                SELECT deliverable, id, task_name, started_at, ended_at FROM host_task_runs
                WHERE deliverable IN (SELECT value FROM json_each($ids)) AND requested_by IS NOT NULL
                    AND state IN ('queued', 'running', 'done', 'stopped', 'interrupted', 'not-run')
                ORDER BY id;
                """,
                r => (r.GetInt64(0), new HostRunSpan(r.GetInt64(1), r.GetString(2), Time(r.GetString(3)), r.IsDBNull(4) ? null : Time(r.GetString(4)))),
                ("$ids", Ids(deliverables)));
        }
        // A database without host tasks (an older schema) has no host runs to wait on.
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<long, IReadOnlyList<HostRunSpan>>();
        }
        return rows.GroupBy(x => x.Deliverable).ToDictionary(g => g.Key, g => (IReadOnlyList<HostRunSpan>)[.. g.Select(x => x.Run)]);
    }

    /// <summary>
    /// The requests the person answers in Needs you that were made in these deliverables, answered or not: programs and CLI/API
    /// calls (an ask another deliverable joined counts in both), hosts, tools and folders; and those <paramref name="named"/>
    /// by key wherever they were made. One statement.
    /// </summary>
    public IReadOnlyList<RequestSpan> RequestsOfDeliverables(IReadOnlyCollection<long> deliverables, IReadOnlyCollection<string> named)
    {
        if (deliverables.Count == 0) return [];
        const string Mine = "IN (SELECT value FROM json_each($ids))", Named = "IN (SELECT value FROM json_each($named))";
        try
        {
            return Query(
                $"""
                 SELECT deliverable, 'ask:' || id, at, decided_at, state FROM integration_asks WHERE deliverable {Mine} OR 'ask:' || id {Named}
                 UNION ALL
                 SELECT j.deliverable, 'ask:' || a.id, j.at, a.decided_at, a.state FROM integration_ask_joins j JOIN integration_asks a ON a.id = j.ask_id WHERE j.deliverable {Mine}
                 UNION ALL
                 SELECT deliverable, 'host:' || id, at, decided_at, state FROM network_asks WHERE deliverable {Mine} OR 'host:' || id {Named}
                 UNION ALL
                 SELECT deliverable, 'tool:' || id, at, decided_at, state FROM tool_asks WHERE deliverable {Mine} OR 'tool:' || id {Named}
                 UNION ALL
                 SELECT deliverable, 'folder:' || id, at, decided_at, state FROM folder_asks WHERE deliverable {Mine} OR 'folder:' || id {Named};
                 """,
                r =>
                {
                    var at = Time(r.GetString(2));
                    // A tool being installed still waits; a decided request with no time recorded counts for nothing.
                    DateTimeOffset? end = r.GetString(4) is "pending" or "installing" ? null : r.IsDBNull(3) ? at : Time(r.GetString(3));
                    return new RequestSpan(r.LongOrNull(0), r.GetString(1), at, end);
                },
                ("$ids", Ids(deliverables)), ("$named", System.Text.Json.JsonSerializer.Serialize(named)));
        }
        // A database without these tables (an older schema) has no requests to wait for.
        catch (SqliteException e) when (e.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }
    }

    /// <summary>Each team's Manager, by the team's name (any letter case). One statement.</summary>
    public IReadOnlyDictionary<string, string> Managers()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (team, name) in Query("SELECT t.name, m.name FROM members m JOIN teams t ON t.id = m.team_id WHERE m.role = 'manager';", r => (r.GetString(0), r.GetString(1))))
            map[team] = name;
        return map;
    }

    public DateTimeOffset UtcNow() => _clock.GetUtcNow();

    public static DateTimeOffset Time(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    // ---------------------------------------------------------------- a card's end (0045)

    /// <summary>
    /// Its deliverable ended: every card of it not ended yet records the end's time and how it ended (completed, closed
    /// or expired). Returns how many were ended.
    /// </summary>
    public int EndCardsOf(long deliverable, string how, string at) =>
        Exec("UPDATE board_cards SET ended_at = $at, ended_how = $how WHERE deliverable = $w AND ended_at IS NULL;", ("$at", at), ("$how", how), ("$w", deliverable));

    /// <summary>New work on the card (it is told again in its deliverable): it is live again.</summary>
    public void Unend(long cardId) => Exec("UPDATE board_cards SET ended_at = NULL, ended_how = NULL WHERE id = $id AND ended_at IS NOT NULL;", ("$id", cardId));

    // ---------------------------------------------------------------- clear done (0037)

    /// <summary>
    /// Hides the given cards from the board view: exactly the ones the person saw in Done. A card that is not in Done
    /// (any more) or is cleared already is left alone. Returns how many were hidden.
    /// </summary>
    public int ClearDone(IEnumerable<long> ids)
    {
        var list = ids.Distinct().ToList();
        if (list.Count == 0) return 0;
        var names = list.Select((_, i) => "$c" + i.ToString(CultureInfo.InvariantCulture)).ToList();
        var args = list.Select((id, i) => (names[i], (object)id)).Append(("$now", (object)Now())).ToArray();
        return Exec($"UPDATE board_cards SET cleared_at = $now WHERE lane = 'done' AND cleared_at IS NULL AND id IN ({string.Join(", ", names)});", args);
    }

    /// <summary>Shows a cleared card on the board again. False when there is no such cleared card.</summary>
    public bool Restore(long id) =>
        Exec("UPDATE board_cards SET cleared_at = NULL WHERE id = $id AND cleared_at IS NOT NULL;", ("$id", id)) > 0;

    /// <summary>How many cards the team (or every team) has cleared from the board.</summary>
    public int ClearedCount(string? team = null) => (int)Scalar(ClearedCountSql(team), TeamArg(team));

    /// <summary>The team's cards wait on its Manager, or no longer do.</summary>
    public void SetAwaitingManager(string team, bool awaiting, long? cardId = null) =>
        Exec($"UPDATE board_cards SET awaiting_manager = $a WHERE {OfTeam} {(cardId is null ? "" : "AND id = $id")};",
            cardId is null ? [("$a", awaiting ? 1 : 0), ("$t", team)] : [("$a", awaiting ? 1 : 0), ("$t", team), ("$id", cardId)]);

    public void AddTrail(long cardId, string source, string kind, string text, string? at = null) =>
        Exec("INSERT INTO board_trail (card_id, at, source, kind, text) VALUES ($c, $at, $s, $k, $x);",
            ("$c", cardId), ("$at", at ?? Now()), ("$s", source), ("$k", kind), ("$x", Clip(text, 2000)));

    public IReadOnlyList<TrailRow> Trail(long cardId) =>
        Query("SELECT id, at, source, kind, text FROM board_trail WHERE card_id = $c ORDER BY id;",
            r => new TrailRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)), ("$c", cardId));

    public int TrailCount(long cardId) => (int)Scalar("SELECT count(*) FROM board_trail WHERE card_id = $c;", ("$c", cardId));

    /// <summary>
    /// Records a retry deliverable of the card (0079): the Manager's new deliverable for blocked work whose host the
    /// person allowed once nothing was open for the member. Once per (card, deliverable).
    /// </summary>
    public void AddRetry(long cardId, long deliverable, string? at = null) =>
        Exec("INSERT OR IGNORE INTO board_card_retries (card_id, deliverable, at) VALUES ($c, $w, $at);", ("$c", cardId), ("$w", deliverable), ("$at", at ?? Now()));

    /// <summary>The card's retry deliverables, oldest first.</summary>
    public IReadOnlyList<(long Deliverable, string At)> Retries(long cardId) =>
        Query("SELECT deliverable, at FROM board_card_retries WHERE card_id = $c ORDER BY at, deliverable;", r => (r.GetInt64(0), r.GetString(1)), ("$c", cardId));

    /// <summary>
    /// The hosts the Manager named on the card (0080), in the order given: those not already allowed are asked in one
    /// Needs you entry when a member is told the card. Replaces the card's list (an empty list clears it).
    /// </summary>
    public void SetHosts(long cardId, IReadOnlyList<string> hosts) =>
        Together("card_hosts", [("$c", cardId), .. hosts.Select((h, i) => ($"$h{i}", (object)h))],
            ["DELETE FROM board_card_hosts WHERE card_id = $c;",
             .. hosts.Select((_, i) => $"INSERT OR IGNORE INTO board_card_hosts (card_id, host, position) VALUES ($c, $h{i}, {i});")]);

    /// <summary>The hosts named on the card, in the order given; none: empty.</summary>
    public IReadOnlyList<string> Hosts(long cardId) =>
        Query("SELECT host FROM board_card_hosts WHERE card_id = $c ORDER BY position;", r => r.GetString(0), ("$c", cardId));

    /// <summary>
    /// A deleted team's cards go with it, and their trails, timelines, retries and hosts: all of them, or none. By the
    /// team's id, so it works after the team's own row is gone.
    /// </summary>
    public void DeleteTeam(long teamId) =>
        Together("delete_team", [("$id", teamId)],
            "DELETE FROM board_card_hosts WHERE card_id IN (SELECT id FROM board_cards WHERE team_id = $id);",
            "DELETE FROM board_card_retries WHERE card_id IN (SELECT id FROM board_cards WHERE team_id = $id);",
            "DELETE FROM board_trail WHERE card_id IN (SELECT id FROM board_cards WHERE team_id = $id);",
            "DELETE FROM board_timeline WHERE card_id IN (SELECT id FROM board_cards WHERE team_id = $id);",
            "DELETE FROM board_cards WHERE team_id = $id;");

    /// <summary>A removed member's cards become unassigned.</summary>
    public void Unassign(string team, string member) =>
        Exec($"UPDATE board_cards SET member = NULL WHERE {OfTeam} AND member = $m COLLATE NOCASE;", ("$t", team), ("$m", member));

    // ---------------------------------------------------------------- backlog

    private static readonly string ItemColumns = ItemColumnsOf("");

    /// <summary>
    /// An item's columns, each with the table's <paramref name="alias"/> ("i." or none). Its team and the team it was
    /// dispatched to are read through their ids (0099): their names as they are now.
    /// </summary>
    private static string ItemColumnsOf(string alias) =>
        $"{alias}id, {TeamLink.NameOf(alias + "team_id", alias + "team")}, {alias}title, {alias}body, {alias}state, {alias}position, {alias}archived_at, " +
        $"{TeamLink.NameOf(alias + "dispatched_team_id", alias + "dispatched_team")}, {alias}dispatched_deliverable, {alias}dispatched_at, " +
        $"{alias}created_at, {alias}updated_at, {alias}type";

    private static ItemRow ReadItem(SqliteDataReader r) => new(
        r.GetInt64(0), r.StringOrNull(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetDouble(5),
        r.StringOrNull(6), r.StringOrNull(7), r.LongOrNull(8),
        r.StringOrNull(9), r.GetString(10), r.GetString(11), r.GetString(12));

    public IReadOnlyList<ItemRow> Items(bool archived = false) =>
        Query($"SELECT {ItemColumns} FROM backlog_items WHERE archived_at IS {(archived ? "NOT NULL" : "NULL")} ORDER BY {(archived ? "archived_at DESC" : "position, id")};", ReadItem);

    public ItemRow? Item(long id) => Query($"SELECT {ItemColumns} FROM backlog_items WHERE id = $id;", ReadItem, ("$id", id)).FirstOrDefault();

    public ItemRow? ItemDispatchedAs(long deliverable) =>
        Query($"SELECT {ItemColumns} FROM backlog_items WHERE dispatched_deliverable = $w;", ReadItem, ("$w", deliverable)).FirstOrDefault();

    /// <summary>A new pending item at the end of the list. <paramref name="type"/> is read as <see cref="BacklogTypes.Canonical"/> reads it; an unknown one is refused.</summary>
    public ItemRow AddItem(string title, string body, string? team, string type = BacklogTypes.Other)
    {
        var kind = BacklogTypes.Canonical(type) ?? throw new ArgumentException(BacklogTypes.Refusal, nameof(type));
        var now = Now();
        var position = ScalarDouble("SELECT coalesce(max(position), 0) + 1 FROM backlog_items;");
        var id = Scalar($"INSERT INTO backlog_items (team, team_id, title, body, type, position, created_at, updated_at) VALUES ($t, {TeamLink.IdOf("$t")}, $title, $b, $type, $p, $now, $now) RETURNING id;",
            ("$t", (object?)team ?? DBNull.Value), ("$title", Clip(title, 200)), ("$b", body), ("$type", kind), ("$p", position), ("$now", now));
        return Item(id)!;
    }

    public void SaveItem(ItemRow i) => InBatch(() =>
    {
        SaveItemRow(i);
        LowerTextNumbers(i.Id, Clip(i.Title, 200), i.Body);
    });

    /// <summary>
    /// The old numbers an imported item's text may carry (backlog_text_numbers) only ever fall with an edit: a number no longer in
    /// the title or spec loses its mark, so does one that now stands there more often than it was marked, and one that stands
    /// there less often is marked for that many. An edit never adds a mark.
    /// </summary>
    private void LowerTextNumbers(long itemId, string title, string body)
    {
        var marks = Query("SELECT was_number, times FROM backlog_text_numbers WHERE item_id = $i;",
            r => (Number: r.GetInt64(0), Times: r.GetInt64(1)), ("$i", itemId));
        if (marks.Count == 0) return;
        var now = BacklogNumbers.Count(n => marks.Any(m => m.Number == n), title, body);
        foreach (var (number, times) in marks)
        {
            var found = now.GetValueOrDefault(number);
            if (found == times) continue;
            if (found == 0 || found > times)
                Exec("DELETE FROM backlog_text_numbers WHERE item_id = $i AND was_number = $n;", ("$i", itemId), ("$n", number));
            else
                Exec("UPDATE backlog_text_numbers SET times = $t WHERE item_id = $i AND was_number = $n;", ("$t", found), ("$i", itemId), ("$n", number));
        }
    }

    private int SaveItemRow(ItemRow i) =>
        Exec(
            $"""
            UPDATE backlog_items SET team = $t, team_id = {TeamLink.IdOf("$t")}, title = $title, body = $b, state = $s, type = $type, position = $p, archived_at = $ar,
                   dispatched_team = $dt, dispatched_team_id = {TeamLink.IdOf("$dt")}, dispatched_deliverable = $dw, dispatched_at = $da, updated_at = $now WHERE id = $id;
            """,
            ("$t", (object?)i.Team ?? DBNull.Value), ("$title", Clip(i.Title, 200)), ("$b", i.Body), ("$s", i.State),
            ("$type", BacklogTypes.Canonical(i.Type) ?? throw new ArgumentException(BacklogTypes.Refusal, nameof(i))), ("$p", i.Position),
            ("$ar", (object?)i.ArchivedAt ?? DBNull.Value), ("$dt", (object?)i.DispatchedTeam ?? DBNull.Value),
            ("$dw", (object?)i.DispatchedDeliverable ?? DBNull.Value), ("$da", (object?)i.DispatchedAt ?? DBNull.Value), ("$now", Now()), ("$id", i.Id));

    /// <summary>Deletes an archived item and the record of its dispatches: both, or neither.</summary>
    public bool DeleteItem(long id)
    {
        if (Item(id) is not { ArchivedAt: not null }) return false;
        return Together("delete_item", [("$id", id)],
            "DELETE FROM backlog_dispatches WHERE item_id = $id AND EXISTS (SELECT 1 FROM backlog_items WHERE id = $id AND archived_at IS NOT NULL);",
            "DELETE FROM backlog_items WHERE id = $id AND archived_at IS NOT NULL;") > 0;
    }

    /// <summary>Puts a live item between two others (drag and drop): the midpoint of their positions.</summary>
    public void PlaceItem(long id, long? after, long? before)
    {
        var a = after is { } x ? Item(x)?.Position : null;
        var b = before is { } y ? Item(y)?.Position : null;
        var position = (a, b) switch
        {
            ({ } pa, { } pb) => (pa + pb) / 2,
            ({ } pa, null) => pa + 1,
            (null, { } pb) => pb - 1,
            _ => ScalarDouble("SELECT coalesce(max(position), 0) + 1 FROM backlog_items;"),
        };
        Exec("UPDATE backlog_items SET position = $p, updated_at = $now WHERE id = $id;", ("$p", position), ("$now", Now()), ("$id", id));
    }

    // ---------------------------------------------------------------- dispatch history (0023)

    public sealed record DispatchRow(long Id, long ItemId, string Team, long Deliverable, string DispatchedAt, string? DispatchedBy);

    public void AddDispatch(long itemId, string team, long deliverable, string? by) =>
        Exec($"INSERT INTO backlog_dispatches (item_id, team, team_id, deliverable, dispatched_at, dispatched_by) VALUES ($i, $t, {TeamLink.IdOf("$t")}, $w, $at, $by);",
            ("$i", itemId), ("$t", team), ("$w", deliverable), ("$at", Now()), ("$by", (object?)by ?? DBNull.Value));

    public IReadOnlyList<DispatchRow> Dispatches(long itemId) =>
        Query($"SELECT id, item_id, {TeamLink.NameOf("team_id", "team")}, deliverable, dispatched_at, dispatched_by FROM backlog_dispatches WHERE item_id = $i ORDER BY id DESC;",
            r => new DispatchRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.StringOrNull(5)),
            ("$i", itemId));

    public int DispatchCount(long itemId) => (int)Scalar("SELECT count(*) FROM backlog_dispatches WHERE item_id = $i;", ("$i", itemId));

    /// <summary>What a deliverable's runs used: runs, the members who ran, and model tokens (from the gateway's usage records).</summary>
    public sealed record DeliverableUsage(int Runs, IReadOnlyList<string> Members, long InputTokens, long OutputTokens, string? FirstStart, string? LastEnd);

    public DeliverableUsage UsageOf(long deliverable)
    {
        var members = Query(
            "SELECT DISTINCT m.name FROM runs r JOIN members m ON m.id = r.member_id WHERE r.correlation_id = $w ORDER BY m.name;",
            r => r.GetString(0), ("$w", deliverable));
        var runs = (int)Scalar("SELECT count(*) FROM runs WHERE correlation_id = $w;", ("$w", deliverable));
        var tokens = Query(
            """
            SELECT coalesce(sum(u.input_tokens), 0) + coalesce(sum(u.cache_read_tokens), 0) + coalesce(sum(u.cache_write_tokens), 0),
                   coalesce(sum(u.output_tokens), 0)
            FROM usage_events u JOIN runs r ON r.id = u.run_number WHERE r.correlation_id = $w;
            """, r => (r.GetInt64(0), r.GetInt64(1)), ("$w", deliverable)).FirstOrDefault();
        var span = Query("SELECT min(started_at), max(ended_at) FROM runs WHERE correlation_id = $w;",
            r => (r.StringOrNull(0), r.StringOrNull(1)), ("$w", deliverable)).FirstOrDefault();
        return new DeliverableUsage(runs, members, tokens.Item1, tokens.Item2, span.Item1, span.Item2);
    }

    // ---------------------------------------------------------------- the projector's cursor

    public long Cursor() => Scalar("SELECT coalesce((SELECT seq FROM board_cursor WHERE id = 1), -1);");

    public void SetCursor(long seq) =>
        Exec("INSERT INTO board_cursor (id, seq) VALUES (1, $s) ON CONFLICT(id) DO UPDATE SET seq = excluded.seq;", ("$s", seq));

    internal const string ImportedKey = "board.importedMessages";

    /// <summary>
    /// The messages numbered <paramref name="first"/> to <paramref name="last"/> came in with an imported team, whose cards
    /// came with what they said: the board never applies them. Written in the import's own transaction.
    /// </summary>
    internal static void PassImported(SqliteConnection c, SqliteTransaction tx, long first, long last) =>
        c.Exec(tx, """
            INSERT INTO app_meta (key, value) VALUES ($k, json_array(json_array($f, $l)))
            ON CONFLICT(key) DO UPDATE SET value = json_insert(value, '$[#]', json_array($f, $l));
            """, ("$k", ImportedKey), ("$f", first), ("$l", last));

    /// <summary>The ranges of message numbers imports brought in (<see cref="PassImported"/>).</summary>
    public IReadOnlyList<(long First, long Last)> Imported() =>
        Query("SELECT json_extract(j.value, '$[0]'), json_extract(j.value, '$[1]') FROM app_meta a, json_each(a.value) j WHERE a.key = $k;",
            r => (r.GetInt64(0), r.GetInt64(1)), ("$k", ImportedKey));

    // ---------------------------------------------------------------- plumbing

    private static string Clip(string s, int max)
    {
        s = s.Trim();
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }

    private SqliteConnection Open()
    {
        var c = Storage.Db.Open(connectionString);
        return c;
    }

    // A batch: one connection and one transaction for many writes (the projector's page of bus messages), so the page
    // is one commit and one disk flush instead of one per statement. Only the thread that opened it uses it; every
    // other caller opens its own connection.
    private SqliteConnection? _batch;
    private SqliteTransaction? _batchTx;
    private int _batchThread;

    /// <summary>
    /// Runs <paramref name="work"/> with every statement this store runs on this thread in one transaction, committed
    /// at the end (rolled back if it throws). A batch inside a batch joins it.
    /// </summary>
    public void InBatch(Action work)
    {
        if (InThisBatch) { work(); return; }
        using var c = Open();
        using var tx = c.BeginTransaction();
        _batch = c; _batchTx = tx; _batchThread = Environment.CurrentManagedThreadId;
        try
        {
            work();
            tx.Commit();
        }
        finally { _batch = null; _batchTx = null; _batchThread = 0; }
    }

    /// <summary>
    /// Runs <paramref name="work"/> as one unit of this thread's batch (a savepoint): when it throws, everything it
    /// wrote is undone, the batch stays as it was before the unit and goes on, and the exception goes to the caller.
    /// Outside a batch it is a batch of its own.
    /// </summary>
    public void InUnit(string name, Action work)
    {
        if (!InThisBatch) { InBatch(work); return; }
        var tx = _batchTx!;
        tx.Save(name);
        try
        {
            work();
        }
        catch
        {
            tx.Rollback(name); // back to the savepoint, which stays; the release below takes it away
            tx.Release(name);
            throw;
        }
        tx.Release(name);
    }

    private bool InThisBatch => _batch is not null && _batchThread == Environment.CurrentManagedThreadId;

    /// <summary>The connection a statement runs on: this thread's batch, or a new one of its own.</summary>
    private Lease Use() => InThisBatch ? new Lease(_batch!, _batchTx, false) : new Lease(Open(), null, true);

    private readonly struct Lease(SqliteConnection connection, SqliteTransaction? batch, bool owned) : IDisposable
    {
        public SqliteConnection Connection => connection;

        /// <summary>A unit of work: its own transaction, or a savepoint on the batch's (so it can still roll back alone).</summary>
        public Work Begin(string name) => batch is null ? new Work(connection.BeginTransaction(), null) : new Work(batch, name);

        public void Dispose() { if (owned) connection.Dispose(); }
    }

    private sealed class Work : IDisposable
    {
        private readonly string? _savepoint;
        private bool _done;

        public Work(SqliteTransaction tx, string? savepoint)
        {
            Transaction = tx;
            _savepoint = savepoint;
            if (savepoint is not null) tx.Save(savepoint);
        }

        public SqliteTransaction Transaction { get; }

        public void Commit() { if (_savepoint is null) Transaction.Commit(); else Transaction.Release(_savepoint); _done = true; }

        public void Rollback() { if (_savepoint is null) Transaction.Rollback(); else Transaction.Rollback(_savepoint); _done = true; }

        public void Dispose()
        {
            if (_savepoint is null) Transaction.Dispose();
            else if (!_done) Transaction.Rollback(_savepoint);
        }
    }

    private long _queries;

    /// <summary>How many statements this store has run (tests count a read's queries: the no-N+1 check).</summary>
    public long Queries => Interlocked.Read(ref _queries);

    private SqliteCommand Command(SqliteConnection c, string sql, (string, object)[] args)
    {
        Interlocked.Increment(ref _queries);
        var cmd = c.CreateCommand();
        if (_batch is not null && ReferenceEquals(c, _batch)) cmd.Transaction = _batchTx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd;
    }

    private int Exec(string sql, params (string, object)[] args)
    {
        using var lease = Use();
        using var cmd = Command(lease.Connection, sql, args);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Runs the statements as one unit of work (its own transaction, or a savepoint on this thread's batch): when one
    /// fails, none of them has happened. Returns how many rows the last one changed.
    /// </summary>
    private int Together(string name, (string, object)[] args, params string[] statements)
    {
        using var lease = Use();
        using var work = lease.Begin(name);
        var changed = 0;
        foreach (var sql in statements)
        {
            using var cmd = Command(lease.Connection, sql, args);
            cmd.Transaction = work.Transaction;
            changed = cmd.ExecuteNonQuery();
        }
        work.Commit();
        return changed;
    }

    private long Scalar(string sql, params (string, object)[] args)
    {
        using var lease = Use();
        using var cmd = Command(lease.Connection, sql, args);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private double ScalarDouble(string sql, params (string, object)[] args)
    {
        using var lease = Use();
        using var cmd = Command(lease.Connection, sql, args);
        return Convert.ToDouble(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private IReadOnlyList<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string, object)[] args)
    {
        using var lease = Use();
        using var cmd = Command(lease.Connection, sql, args);
        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read()) list.Add(read(r));
        return list;
    }
}
