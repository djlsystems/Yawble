using Yawble.Core.Storage;

namespace Yawble.Core.Board;

/// <summary>
/// What an import left known about the numbers items had before it: backlog_item_origins (which number an item had) and
/// backlog_text_numbers (which of those an item's text names). The same number can have been two items (two teams, or two
/// imports of one), so a number is only ever followed together with its team and, for a text, its import.
/// </summary>
public sealed partial class BoardStore
{
    /// <summary>A number an item had before an import; <see cref="ImportedAt"/> is null when not known.</summary>
    public sealed record WasNumber(long Number, string? ImportedAt);

    /// <summary>An old number an item's text names, and the item that had it; <see cref="ItemId"/> is null when that one was deleted.</summary>
    public sealed record TextNumber(long Number, long? ItemId);

    /// <summary>The numbers each of these items had, newest import first (one of unknown time last). One statement.</summary>
    public ILookup<long, WasNumber> WasOfItems(IReadOnlyCollection<long> ids) =>
        (ids.Count == 0 ? [] : Query(
            "SELECT item_id, was_number, imported_at FROM backlog_item_origins WHERE item_id IN (SELECT value FROM json_each($ids)) ORDER BY julianday(imported_at) DESC, id;",
            r => (Item: r.GetInt64(0), Was: new WasNumber(r.GetInt64(1), r.StringOrNull(2))), ("$ids", Ids(ids))))
        .ToLookup(x => x.Item, x => x.Was);

    /// <summary>
    /// The old numbers the item's title and spec name, by number; only those of the team <paramref name="teamId"/> when it is
    /// given. A mark whose import has no row for the number (the item was not in the file) says nothing and is left out.
    /// </summary>
    public IReadOnlyList<TextNumber> NumbersInText(long itemId, long? teamId = null) =>
        [.. Query(
            "SELECT t.was_number, o.item_id FROM backlog_text_numbers t " +
            "JOIN backlog_item_origins o ON o.team_id = t.team_id AND o.import_uid = t.import_uid AND o.was_number = t.was_number " +
            "WHERE t.item_id = $i AND ($t = 0 OR t.team_id = $t) ORDER BY t.was_number, o.item_id IS NULL, o.id;",
            r => new TextNumber(r.GetInt64(0), r.LongOrNull(1)), ("$i", itemId), ("$t", teamId ?? 0))
            .DistinctBy(n => n.Number)];

    /// <summary>The items of the team's imports that had this number: one entry each, null for deleted ones.</summary>
    public IReadOnlyList<long?> ItemsThatWere(long number, long teamId) =>
        [.. Query("SELECT item_id FROM backlog_item_origins WHERE team_id = $t AND was_number = $n ORDER BY id;",
            r => r.LongOrNull(0), ("$t", teamId), ("$n", number)).Distinct()];
}
