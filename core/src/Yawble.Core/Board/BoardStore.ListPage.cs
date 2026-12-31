using System.Globalization;
using System.Text;
using Yawble.Core.Storage;

namespace Yawble.Core.Board;

/// <summary>
/// The board view's reads (board.list), filtered, ordered and capped in SQL so a board with years of cleared cards
/// reads only what it shows. The index ix_board_cards_lane_cleared (lane, cleared_at, updated_at, team_id; 0099) answers
/// which cards, in what order and how many from the index alone; only the shown cards' rows (bodies included) are read.
/// A cleared card is always in Done: <see cref="Save"/> unclears a card that leaves Done, and only a Done card is cleared.
/// </summary>
public sealed partial class BoardStore
{
    /// <summary>The Done cards shown when the caller gives no cap.</summary>
    public const int DefaultDoneLimit = 200;

    /// <summary>A page of cleared cards: the default size, and the largest a caller can ask for.</summary>
    public const int DefaultClearedPage = 50, MaxClearedPage = 200;

    private static readonly string OpenLanes = string.Join(", ", Lanes.All.Where(l => l.Id != Lanes.Done).Select(l => $"'{l.Id}'"));

    // The unary + keeps the team from choosing the (team id, member) index, whose matches would be read row by row (cleared
    // bodies too) to check their lane: the team is checked from ix_board_cards_lane_cleared's own column instead.
    private static string TeamFilter(string? team) => team is null ? "" : $"AND +team_id = {TeamLink.IdOf("$t")}";

    /// <summary>
    /// The board view's cards: every uncleared card not in Done, and the newest <paramref name="doneLimit"/> uncleared
    /// Done cards (by updated_at, then id), all newest first.
    /// </summary>
    public IReadOnlyList<CardRow> ShownCards(string? team, int doneLimit, DoneFilter? filter = null) =>
        Query(ShownCardsSql(team, filter), ReadCard, [.. TeamArg(team), .. DoneArgs(filter), ("$n", (object)doneLimit)]);

    internal static string ShownCardsSql(string? team, DoneFilter? filter = null) =>
        $"""
        SELECT {CardColumns} FROM board_cards WHERE id IN (
            SELECT id FROM board_cards WHERE lane IN ({OpenLanes}) AND cleared_at IS NULL {TeamFilter(team)}
            UNION ALL
            SELECT id FROM (SELECT id FROM board_cards WHERE lane = 'done' AND cleared_at IS NULL {TeamFilter(team)} {DoneFilterSql(filter)}
                             ORDER BY updated_at DESC, id DESC LIMIT $n))
        ORDER BY updated_at DESC, id DESC;
        """;

    /// <summary>How many uncleared cards the team (or every team) has in Done.</summary>
    public int DoneTotal(string? team, DoneFilter? filter = null) => (int)Scalar(DoneTotalSql(team, filter), [.. TeamArg(team), .. DoneArgs(filter)]);

    internal static string DoneTotalSql(string? team, DoneFilter? filter = null) =>
        $"SELECT count(*) FROM board_cards WHERE lane = 'done' AND cleared_at IS NULL {TeamFilter(team)} {DoneFilterSql(filter)};";

    /// <summary>
    /// The Done cards' member and search narrowing, for the cards counted, shown and cleared: the card's member (any letter
    /// case), and the search in its title, body, item, member or team name (SQLite's LIKE: ASCII letters, % _ and \ as themselves).
    /// </summary>
    internal static string DoneFilterSql(DoneFilter? f)
    {
        var sql = new StringBuilder();
        if (f?.Member is not null) sql.Append("AND member = $dm COLLATE NOCASE ");
        if (f?.Q is not null)
            sql.Append(@"AND (title LIKE $dq ESCAPE '\' OR body LIKE $dq ESCAPE '\' OR item LIKE $dq ESCAPE '\' OR member LIKE $dq ESCAPE '\' OR ")
                .Append(TeamLink.NameOf("team_id", "team")).Append(@" LIKE $dq ESCAPE '\') ");
        return sql.ToString();
    }

    private static (string, object)[] DoneArgs(DoneFilter? f)
    {
        List<(string, object)> args = [];
        if (f?.Member is not null) args.Add(("$dm", f.Member));
        if (f?.Q is not null) args.Add(("$dq", "%" + EscapeLike(f.Q) + "%"));
        return [.. args];
    }

    /// <summary>
    /// The uncleared Done cards the filter matches, and the mark of this moment, read in ONE statement (so the cards the
    /// mark stands for are the cards counted). The mark is the board_timeline's newest line number, or the number it
    /// has given out when its newest lines were deleted: lines are numbered in the order they arrive (AUTOINCREMENT, never
    /// reused; a team import numbers past the same value), and a card entering Done always writes a Done state line
    /// (<see cref="RecordState"/>), so a Done line above the mark means the card arrived after it, whatever its updated_at.
    /// </summary>
    public (int Total, DoneMark Mark) DoneTotalAndMark(string? team, DoneFilter? filter)
    {
        var sql = $"""
            SELECT (SELECT count(*) FROM board_cards WHERE lane = 'done' AND cleared_at IS NULL {TeamFilter(team)} {DoneFilterSql(filter)}),
                   max(coalesce((SELECT max(id) FROM board_timeline), 0), coalesce((SELECT seq FROM sqlite_sequence WHERE name = 'board_timeline'), 0)),
                   max(coalesce((SELECT max(id) FROM board_cards), 0), coalesce((SELECT seq FROM sqlite_sequence WHERE name = 'board_cards'), 0));
            """;
        var row = Query(sql, r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)), [.. TeamArg(team), .. DoneArgs(filter)]).Single();
        return ((int)row.Item1, new DoneMark(row.Item2, row.Item3));
    }

    /// <summary>
    /// Fills in the timeline of every uncleared Done card the filter matches that still waits for it (made before 0047, or
    /// imported so), one statement finding them. Done before the mark is taken, so the Done lines the rebuild writes are
    /// numbered below it and the clear at that mark takes those cards, shown or not.
    /// </summary>
    public void RebuildPendingDone(string? team, DoneFilter? filter)
    {
        var pending = Query($"SELECT id FROM board_cards WHERE lane = 'done' AND cleared_at IS NULL AND timeline_rebuild = 1 {TeamFilter(team)} {DoneFilterSql(filter)};",
            r => r.GetInt64(0), [.. TeamArg(team), .. DoneArgs(filter)]);
        foreach (var id in pending) EnsureTimeline(id);
    }

    /// <summary>
    /// Hides in one statement every uncleared Done card the team, member and search match that was in Done at the mark:
    /// it has no Done state line (a Scheduled line does not count) numbered after the mark. A card that reached Done
    /// later, or left it and came back, has one, and stays; a card with no timeline lines yet (made before 0047) has had
    /// no change since, as every change fills them in first (the list that gave the mark filled in the matching ones). A
    /// card numbered above the mark's card number arrived after it (a team import numbers past the highest given out),
    /// whatever lines it carries, and stays too. Returns how many were hidden.
    /// </summary>
    public int ClearDone(string? team, DoneFilter? filter, DoneMark upTo) =>
        Exec($"""
            UPDATE board_cards SET cleared_at = $now
             WHERE lane = 'done' AND cleared_at IS NULL AND id <= $cardMark {TeamFilter(team)} {DoneFilterSql(filter)}
               AND NOT EXISTS (SELECT 1 FROM board_timeline l WHERE l.card_id = board_cards.id AND l.kind = 'state' AND l.done = 1
                                  AND coalesce(l.category, '') <> $sch AND l.id > $mark);
            """,
            [.. TeamArg(team), .. DoneArgs(filter), ("$now", Now()), ("$sch", TimeCategories.Scheduled), ("$mark", upTo.TimelineId), ("$cardMark", upTo.CardId)]);

    internal static string ClearedCountSql(string? team) =>
        $"SELECT count(*) FROM board_cards WHERE lane = 'done' AND cleared_at IS NOT NULL {TeamFilter(team)};";

    /// <summary>
    /// One page of cleared cards, newest cleared first (then by id), after <paramref name="before"/> (the last card of
    /// the page before; null: from the newest). <paramref name="q"/> keeps the cards whose title or body holds it, in
    /// any letter case (SQLite's LIKE: ASCII letters), its % _ and \ taken as themselves. Next is the cursor of the
    /// following page; null at the end.
    /// </summary>
    public (IReadOnlyList<CardRow> Cards, ClearedCursor? Next) ClearedPage(string? team, int limit, ClearedCursor? before, string? q)
    {
        List<(string, object)> args = [.. TeamArg(team), ("$n", limit + 1)];
        if (before is { } b) { args.Add(("$ca", b.ClearedAt)); args.Add(("$id", b.Id)); }
        if (!string.IsNullOrEmpty(q)) args.Add(("$q", "%" + EscapeLike(q) + "%"));
        var rows = Query(ClearedPageSql(team, before is not null, !string.IsNullOrEmpty(q)), ReadCard, [.. args]);
        if (rows.Count <= limit) return (rows, null);
        var page = rows.Take(limit).ToList();
        return (page, new ClearedCursor(page[^1].ClearedAt!, page[^1].Id));
    }

    internal static string ClearedPageSql(string? team, bool after, bool search) =>
        $"""
        SELECT {CardColumns} FROM board_cards
         WHERE lane = 'done' AND cleared_at IS NOT NULL {TeamFilter(team)}
               {(after ? "AND (cleared_at < $ca OR (cleared_at = $ca AND id < $id))" : "")}
               {(search ? @"AND (title LIKE $q ESCAPE '\' OR body LIKE $q ESCAPE '\')" : "")}
         ORDER BY cleared_at DESC, id DESC LIMIT $n;
        """;

    /// <summary>
    /// What the board shows beside each of these cards, in a fixed number of statements however many there are: trail
    /// counts, retries, hosts and timeline lines. Cards still to be rebuilt from their trail (made before 0047) are
    /// rebuilt first (one statement finds them) and listed in <see cref="CardExtras.Rebuilt"/>, so the caller reads them again.
    /// </summary>
    public CardExtras ExtrasOf(IReadOnlyCollection<long> cardIds)
    {
        if (cardIds.Count == 0) return CardExtras.None;
        var ids = Ids(cardIds);
        var rebuilt = Query("SELECT id FROM board_cards WHERE timeline_rebuild = 1 AND id IN (SELECT value FROM json_each($ids));", r => r.GetInt64(0), ("$ids", ids));
        foreach (var card in rebuilt) EnsureTimeline(card);
        var trails = Query("SELECT card_id, count(*) FROM board_trail WHERE card_id IN (SELECT value FROM json_each($ids)) GROUP BY card_id;",
            r => (r.GetInt64(0), (int)r.GetInt64(1)), ("$ids", ids)).ToDictionary(x => x.Item1, x => x.Item2);
        var retries = Query("SELECT card_id, deliverable, at FROM board_card_retries WHERE card_id IN (SELECT value FROM json_each($ids)) ORDER BY at, deliverable;",
                r => (Card: r.GetInt64(0), Deliverable: r.GetInt64(1), At: r.GetString(2)), ("$ids", ids))
            .GroupBy(x => x.Card).ToDictionary(g => g.Key, g => (IReadOnlyList<(long Deliverable, string At)>)[.. g.Select(x => (x.Deliverable, x.At))]);
        var hosts = Query("SELECT card_id, host FROM board_card_hosts WHERE card_id IN (SELECT value FROM json_each($ids)) ORDER BY position;",
                r => (Card: r.GetInt64(0), Host: r.GetString(1)), ("$ids", ids))
            .GroupBy(x => x.Card).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)[.. g.Select(x => x.Host)]);
        var lines = Query($"SELECT {TimelineColumns} FROM board_timeline WHERE card_id IN (SELECT value FROM json_each($ids)) ORDER BY at, id;", ReadLine, ("$ids", ids))
            .GroupBy(l => l.CardId!.Value).ToDictionary(g => g.Key, g => (IReadOnlyList<TimelineLine>)[.. g]);
        return new CardExtras(trails, retries, hosts, lines, rebuilt.ToHashSet());
    }

    /// <summary>The text as a LIKE pattern matching only itself: its \ % and _ escaped with \.</summary>
    internal static string EscapeLike(string s) => s.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");

    private static (string, object)[] TeamArg(string? team) => team is null ? [] : [("$t", team)];
}

/// <summary>The Done narrowing of board.list and board.clearDone: the card's member and a search text, each null for none.</summary>
public sealed record DoneFilter(string? Member, string? Q);

/// <summary>
/// A moment in the order the board's time lines arrived (the number of its newest line) and the highest card number given
/// out then. Callers see only an opaque text (<see cref="ToText"/>), handed back as the filter's upTo.
/// </summary>
public sealed record DoneMark(long TimelineId, long CardId)
{
    public string ToText() =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"done|{TimelineId.ToString(CultureInfo.InvariantCulture)}|{CardId.ToString(CultureInfo.InvariantCulture)}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The mark a <see cref="ToText"/> made; null when the text is not one.</summary>
    public static DoneMark? Parse(string text)
    {
        var s = text.Trim().Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        string plain;
        try { plain = Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch (FormatException) { return null; }
        if (!plain.StartsWith("done|", StringComparison.Ordinal)) return null;
        var parts = plain[5..].Split('|');
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var timeline)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var card) ? new DoneMark(timeline, card) : null;
    }
}

/// <summary>What <see cref="BoardStore.ExtrasOf"/> read for a list of cards; a card missing from a map has none.</summary>
public sealed record CardExtras(
    IReadOnlyDictionary<long, int> TrailCounts,
    IReadOnlyDictionary<long, IReadOnlyList<(long Deliverable, string At)>> Retries,
    IReadOnlyDictionary<long, IReadOnlyList<string>> Hosts,
    IReadOnlyDictionary<long, IReadOnlyList<TimelineLine>> Lines,
    IReadOnlySet<long> Rebuilt)
{
    public static readonly CardExtras None = new(
        new Dictionary<long, int>(), new Dictionary<long, IReadOnlyList<(long, string)>>(), new Dictionary<long, IReadOnlyList<string>>(),
        new Dictionary<long, IReadOnlyList<TimelineLine>>(), new HashSet<long>());
}

/// <summary>
/// Where a page of cleared cards ended: the last card's cleared time and id. Callers see it only as an opaque text
/// (<see cref="ToText"/>), handed back as the next call's <c>before</c>.
/// </summary>
public sealed record ClearedCursor(string ClearedAt, long Id)
{
    public string ToText() =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClearedAt}|{Id.ToString(CultureInfo.InvariantCulture)}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The cursor a <see cref="ToText"/> made; null when the text is not one.</summary>
    public static ClearedCursor? Parse(string text)
    {
        var s = text.Trim().Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        string plain;
        try { plain = Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch (FormatException) { return null; }
        var bar = plain.LastIndexOf('|');
        return bar > 0 && long.TryParse(plain[(bar + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? new ClearedCursor(plain[..bar], id) : null;
    }
}
