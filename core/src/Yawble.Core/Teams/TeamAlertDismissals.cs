using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// The bell notifications the person dismissed, carried with their team. An export takes only the dismissals that are
/// this team's; an import writes them again with the team's new name and id and the rows' new numbers, so an alert that
/// comes back with the team stays dismissed. The list in a package is untrusted: what is not understood is dropped.
/// Ids and fingerprints keep the format app.overview gives them.
/// </summary>
internal static class TeamAlertDismissals
{
    /// <summary>The manifest's field; an app that does not know it passes over it.</summary>
    public const string ManifestField = "dismissedAlerts";

    public const int MaxEntries = 500, MaxId = 400, MaxFingerprint = 16_384;

    /// <summary>The kinds whose id is an ask's row number, and the table of the row.</summary>
    private static readonly Dictionary<string, string> Asks = new(StringComparer.Ordinal)
    {
        ["approval"] = "integration_asks", ["program"] = "integration_asks", ["host"] = "network_asks",
        ["tool"] = "tool_asks", ["folder"] = "folder_asks",
    };

    /// <summary>This team's kept dismissals, the newest <see cref="MaxEntries"/>.</summary>
    public static JsonArray Collect(SqliteConnection c, long teamId, string teamName)
    {
        var mine = new List<AlertDismissal>();
        foreach (var d in Read(c.ScalarString("SELECT value FROM app_meta WHERE key = $k;", ("$k", BusStore.AlertDismissalsKey))))
        {
            var ours = d.Kind switch
            {
                "card" => Split(d.Id) is (var name, var deliverable) && string.Equals(name, teamName, StringComparison.OrdinalIgnoreCase)
                    && Number(deliverable) is { } n && c.ScalarLong("SELECT count(*) FROM deliverable_heads WHERE id = $d AND team_id = $t;", ("$d", n), ("$t", teamId)) > 0,
                "stalled" => Split(d.Id) is (var team, _) && Number(team) == teamId,
                "sync" => string.Equals(d.Id, teamName, StringComparison.OrdinalIgnoreCase),
                _ => Asks.TryGetValue(d.Kind, out var table) && Number(d.Id) is { } ask
                    && c.ScalarLong($"SELECT count(*) FROM {table} WHERE id = $i AND team_id = $t;", ("$i", ask), ("$t", teamId)) > 0,
            };
            if (ours && Fits(d)) mine.Add(d);
        }
        return ToJson(mine.TakeLast(MaxEntries));
    }

    /// <summary>
    /// Keeps the package's dismissals beside those of this computer, inside the merge's transaction. <c>stg</c> is the
    /// staged team (under <paramref name="teamName"/>, with the package's numbers): an entry that names a row it does not
    /// hold is dropped. <paramref name="moved"/> gives a table's new number for a staged one.
    /// </summary>
    public static void Restore(SqliteConnection main, SqliteTransaction tx, JsonNode? list, long sourceTeamId, string sourceName, string teamName,
        long newTeamId, Func<string, long, long> moved)
    {
        if (list is not JsonArray rows) return;
        bool Holds(string table, long id) =>
            main.ScalarLong(tx, $"SELECT count(*) FROM stg.{table} WHERE id = $id AND team_id = $team;", ("$id", id), ("$team", sourceTeamId)) > 0;
        string Text(long n) => n.ToString(CultureInfo.InvariantCulture);
        // A deliverable's staged cards, read once: a fingerprint can name thousands of numbers.
        var staged = new Dictionary<long, HashSet<long>>();
        HashSet<long> CardsOf(long deliverable)
        {
            if (!staged.TryGetValue(deliverable, out var cards))
                staged[deliverable] = cards = [.. main.Query(tx, "SELECT id FROM stg.board_cards WHERE deliverable = $d AND team = $n COLLATE NOCASE;",
                    r => r.GetInt64(0), ("$d", deliverable), ("$n", teamName))];
            return cards;
        }

        var carried = new List<AlertDismissal>();
        foreach (var row in rows.Take(MaxEntries))
        {
            if (Entry(row) is not { } d || !Fits(d)) continue;
            AlertDismissal? here = null;
            if (d.Kind == "card")
            {
                if (Split(d.Id) is not (var name, var deliverableText) || !string.Equals(name, sourceName, StringComparison.OrdinalIgnoreCase)
                    || Number(deliverableText) is not { } deliverable || !Holds("deliverable_heads", deliverable)) continue;
                var cards = new HashSet<long>();
                var onDeliverable = CardsOf(deliverable);
                // A card named twice drops the entry: the app never writes one.
                if (!d.Fingerprint.Split(',').All(text => Number(text) is { } card && onDeliverable.Contains(card) && cards.Add(card))) continue;
                here = new("card", $"{teamName}/{Text(moved("deliverable_heads", deliverable))}",
                    string.Join(",", cards.Select(n => moved("board_cards", n)).Order().Select(Text)));
            }
            else if (d.Kind == "stalled")
            {
                if (Split(d.Id) is not (var team, var stalledText) || Number(team) != sourceTeamId
                    || Number(stalledText) is not { } stalled || !Holds("deliverable_heads", stalled)) continue;
                here = d with { Id = $"{Text(newTeamId)}/{Text(moved("deliverable_heads", stalled))}" };
            }
            else if (d.Kind == "sync")
            {
                if (string.Equals(d.Id, sourceName, StringComparison.OrdinalIgnoreCase)) here = d with { Id = teamName };
            }
            else if (Asks.TryGetValue(d.Kind, out var table) && Number(d.Id) is { } ask && Holds(table, ask))
                here = d with { Id = Text(moved(table, ask)) };
            if (here is not null) carried.Add(here);
        }
        if (carried.Count == 0) return;
        // One per alert, the last the file names, as a dismissal made here replaces the one before it.
        carried = [.. carried.GroupBy(d => (d.Kind, d.Id)).Select(g => g.Last())];

        var kept = Read(main.Query(tx, "SELECT value FROM main.app_meta WHERE key = $k;", r => r.GetString(0), ("$k", BusStore.AlertDismissalsKey)).FirstOrDefault())
            .Where(x => !carried.Any(d => d.Kind == x.Kind && d.Id == x.Id));
        main.Exec(tx, "INSERT INTO main.app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;",
            ("$k", BusStore.AlertDismissalsKey), ("$v", ToJson(kept.Concat(carried)).ToJsonString()));
    }

    private static List<AlertDismissal> Read(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        try { return JsonNode.Parse(text) is JsonArray rows ? [.. rows.Select(Entry).OfType<AlertDismissal>()] : []; }
        catch (JsonException) { return []; }
    }

    private static AlertDismissal? Entry(JsonNode? row)
    {
        try
        {
            return row is JsonObject o && o["kind"] is JsonValue k && k.TryGetValue<string>(out var kind)
                && o["id"] is JsonValue i && i.TryGetValue<string>(out var id)
                && o["fingerprint"] is JsonValue f && f.TryGetValue<string>(out var fingerprint)
                ? new AlertDismissal(kind, id, fingerprint) : null;
        }
        // A key written twice, or text that is not valid: the entry is dropped.
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return null; }
    }

    private static JsonArray ToJson(IEnumerable<AlertDismissal> list) =>
        new([.. list.Select(d => (JsonNode)new JsonObject { ["kind"] = d.Kind, ["id"] = d.Id, ["fingerprint"] = d.Fingerprint })]);

    private static bool Fits(AlertDismissal d) => d.Id.Length <= MaxId && d.Fingerprint.Length <= MaxFingerprint;

    /// <summary>"left/right" at the last '/'; null when there is none.</summary>
    private static (string Left, string Right)? Split(string id) =>
        id.LastIndexOf('/') is var i and >= 0 ? (id[..i], id[(i + 1)..]) : null;

    private static long? Number(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
}
