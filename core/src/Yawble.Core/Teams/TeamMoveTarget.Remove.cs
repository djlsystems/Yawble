using System.Globalization;
using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>What Remove would do, for its confirmation.</summary>
/// <param name="Until">Until when all of the items can be removed; null when there are none.</param>
public sealed record MoveRemovePreview(DateTimeOffset? Until, IReadOnlyList<MoveRemoveItem> Items)
{
    public static readonly MoveRemovePreview Nothing = new(null, []);

    /// <summary>As <c>teams.moveRemovePreview</c> answers it: names only, <c>until</c> and <c>keep</c> only when there is one.</summary>
    public JsonObject ToJson()
    {
        static JsonArray Names(IReadOnlyList<string> names) => new([.. names.Select(n => (JsonNode?)n)]);
        var json = new JsonObject();
        if (Until is { } until) json["until"] = until.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        json["items"] = new JsonArray([.. Items.Select(i =>
        {
            var o = new JsonObject
            {
                ["kind"] = i.Type, ["name"] = i.Name, ["holdsSecret"] = i.HoldsSecret,
                ["scripts"] = Names(i.Scripts), ["watches"] = Names(i.Watches), ["programs"] = Names(i.Programs),
            };
            if (i.Keep is not null) o["keep"] = i.Keep;
            return (JsonNode?)o;
        })]);
        return json;
    }
}

/// <summary>
/// The person's Remove of what the moves that brought a team here made: every active move of the team that still has its list, the newest first, each
/// within its own 14 days (<see cref="TeamMoveCreated.RemoveWindow"/>). The notes and the package's code stay until they are dismissed.
/// </summary>
public sealed partial class TeamMoveTarget
{
    // Held for a whole Remove, its preview, and the forgetting of the lists by a dismiss: of two at the same time one finds everything and the other nothing.
    private readonly Lock _removing = new();

    /// <summary>What <see cref="RemoveCreated"/> would do now; nothing is changed. With several moves, <c>Until</c> is the first of their ends.</summary>
    public MoveRemovePreview RemovePreview(string teamUid, long teamId, Func<long, IEnumerable<(string Script, string Code)>>? scriptTexts = null)
    {
        if (created is null) return MoveRemovePreview.Nothing;
        List<(string Script, string Code)>? texts = null;
        lock (_removing)
        {
            var items = new List<MoveRemoveItem>();
            DateTimeOffset? until = null;
            foreach (var (moveId, activeAt) in Removable(ActiveMovesOf(teamUid, teamId)))
            {
                items.AddRange(created.Preview(moveId, teamId, id => texts ??= [.. scriptTexts?.Invoke(id) ?? []]));
                var end = activeAt + TeamMoveCreated.RemoveWindow;
                if (until is null || end < until) until = end;
            }
            return new MoveRemovePreview(until, items);
        }
    }

    /// <summary>Removes what those moves made, by <see cref="TeamMoveCreated.Remove"/>'s rules. Both lists are empty when nothing is left to remove or keep; an entry kept before is kept again, with its reason, until it can be removed.</summary>
    /// <exception cref="MoveRemoveRefused">Code <c>remove_expired</c>: the 14 days are over for every move that brought this team here.</exception>
    public MoveRemoveResult RemoveCreated(string teamUid, long teamId)
    {
        if (created is null) return new MoveRemoveResult([], []);
        lock (_removing)
        {
            var moves = ActiveMovesOf(teamUid, teamId);
            var entries = new List<MoveRemoved>();
            var kept = new List<MoveKept>();
            var removable = Removable(moves);
            // The lists of the moves whose time is over may be gone already, so the moves themselves are asked.
            var ends = moves.Where(r => r.ActiveAt is not null).Select(r => r.ActiveAt!.Value).ToList();
            if (removable.Count == 0 && ends.Count > 0 && !ends.Any(created.CanRemove)) throw Expired();
            var refused = 0;
            foreach (var (moveId, activeAt) in removable)
            {
                try
                {
                    var done = created.Remove(moveId, teamId, activeAt);
                    entries.AddRange(done.Entries);
                    kept.AddRange(done.Kept);
                }
                // Its time ended just now.
                catch (MoveRemoveRefused) { refused++; }
            }
            if (refused > 0 && refused == removable.Count) throw Expired();
            return new MoveRemoveResult([.. entries.Select(e => e.Name)], kept) { Entries = entries };
        }
    }

    private static MoveRemoveRefused Expired() => new("remove_expired", "What the move made can only be removed within 14 days of the move. Remove it by hand in Settings > Integrations.");

    /// <summary>The moves with something on their list whose time is not over, the newest first.</summary>
    private List<(string MoveId, DateTimeOffset ActiveAt)> Removable(List<Record> moves) =>
        [.. moves.Where(r => r.ActiveAt is { } at && created!.CanRemove(at) && created.Rows(r.MoveId).Count > 0)
            .Select(r => (r.MoveId, r.ActiveAt!.Value)).OrderByDescending(m => m.Value)];
}
