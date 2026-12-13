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
    public IReadOnlyList<CardRow> ShownCards(string? team, int doneLimit) =>
        Query(ShownCardsSql(team), ReadCard, [.. TeamArg(team), ("$n", (object)doneLimit)]);

    internal static string ShownCardsSql(string? team) =>
        $"""
        SELECT {CardColumns} FROM board_cards WHERE id IN (
            SELECT id FROM board_cards WHERE lane IN ({OpenLanes}) AND cleared_at IS NULL {TeamFilter(team)}
            UNION ALL
            SELECT id FROM (SELECT id FROM board_cards WHERE lane = 'done' AND cleared_at IS NULL {TeamFilter(team)}
                             ORDER BY updated_at DESC, id DESC LIMIT $n))
        ORDER BY updated_at DESC, id DESC;
        """;

    /// <summary>How many uncleared cards the team (or every team) has in Done.</summary>
    public int DoneTotal(string? team) => (int)Scalar(DoneTotalSql(team), TeamArg(team));

    internal static string DoneTotalSql(string? team) =>
        $"SELECT count(*) FROM board_cards WHERE lane = 'done' AND cleared_at IS NULL {TeamFilter(team)};";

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
