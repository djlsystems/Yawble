using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;

namespace Yawble.Core.Teams;

/// <summary>What <see cref="TeamProgramBindings.Open"/> did: the bindings it opened, and the programs that keep a working binding.</summary>
public sealed record OpenedBindings(int Opened, IReadOnlyList<string> Working);

/// <summary>
/// A program's Connections (host_tasks.env_from_connections) as an import or a move leaves them. A Connection's row number means nothing
/// on another computer: in a file it can be another Connection here. So an arriving binding has no Connection (its number is empty, its
/// name stays for display and for the link) until the person links it. The one exception is a copy whose original team is on this computer
/// and has a program of the same name that runs the same thing (everything the approval pin compares, and the folder, which the import copies as the file held it) with the very same binding: that binding keeps working, as it did before the copy.
/// Off this computer's window, a kept binding also takes away the confirmation of the Connection it reads, since the program arrived from outside it; a binding that is opened leaves its Connection alone.
/// The script itself is not compared here (it is in the file's repository), so such a program gets no carried approval: its first run asks.
/// </summary>
public static class TeamProgramBindings
{
    /// <summary>
    /// Opens the bindings of the team <paramref name="teamId"/> that just arrived (in the caller's transaction, so the team never exists with
    /// a wrong one). <paramref name="originalUid"/>: the uid the file's team had; the team here with that uid, if any, is the original.
    /// Answers how many bindings were opened.
    /// </summary>
    public static OpenedBindings Open(SqliteConnection c, SqliteTransaction tx, long teamId, Guid? originalUid, bool keepKeys = false, bool? atWindow = null)
    {
        var window = atWindow ?? Connections.ConnectionService.AtWindow;
        var original = originalUid is { } uid
            ? c.ScalarLong(tx, "SELECT coalesce((SELECT id FROM main.teams WHERE uid = $u AND id <> $t), 0);", ("$u", TeamKeys.UidBytes(uid)), ("$t", teamId))
            : 0;
        var kept = new Dictionary<string, (string Runs, List<JsonObject> Bindings)>(StringComparer.Ordinal);
        if (original != 0)
            foreach (var (name, runs, env) in Rows(c, tx, original))
                kept[name] = (runs, Objects(env));

        var opened = 0;
        var working = new List<string>();
        foreach (var (name, runs, env) in Rows(c, tx, teamId))
        {
            var bindings = Objects(env);
            if (bindings.Count == 0) continue;
            var changed = 0;
            foreach (var b in bindings)
            {
                // In a move that creates there is no such exception: every binding opens with its key, and only the id map of the move binds it.
                var same = !keepKeys && kept.TryGetValue(name, out var there) && there.Runs.Length > 0 && there.Runs == runs && there.Bindings.Any(o => Same(o, b));
                if (same)
                {
                    // A kept binding makes a program that arrived from off the window read this Connection: only the window may leave it confirmed.
                    if (!window && long.TryParse(Text(b, "connectionId"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var keptId))
                        Connections.ConnectionService.EntryChanged(c, tx, keptId, atWindow: false);
                    continue;
                }
                if (Text(b, "connectionId").Length == 0) continue;
                // A move that creates keeps the package's key of the Connection (as the setup names it), so it can be bound through the id map and never by name.
                if (keepKeys) b[KeyProperty] = "connection:" + Text(b, "connectionId");
                b["connectionId"] = "";
                changed++;
            }
            if (bindings.Any(b => Text(b, "connectionId").Length > 0)) working.Add(name);
            if (changed == 0) continue;
            opened += changed;
            c.Exec(tx, "UPDATE main.host_tasks SET env_from_connections = $e WHERE name = $n AND team_id = $t;", ("$e", new JsonArray([.. bindings]).ToJsonString()), ("$n", name), ("$t", teamId));
        }
        return new OpenedBindings(opened, working);
    }

    /// <summary>The property an opened binding of a move that creates keeps: the package's key of the Connection it read.</summary>
    internal const string KeyProperty = "connectionKey";

    /// <summary>One binding of a program, by names only: the program, the variable it fills and the Connection it reads (as the package named it).</summary>
    public sealed record ProgramBinding(string Program, string Variable, string Connection);

    /// <summary>What <see cref="BindThroughIds"/> did: the bindings it set, and those that stay open (no Connection of the package maps to one made or reused here).</summary>
    public sealed record BoundBindings(IReadOnlyList<ProgramBinding> Bound, IReadOnlyList<ProgramBinding> Open);

    /// <summary>
    /// After a move that creates: binds each open binding of the team's programs that kept the package's key (see <see cref="Open"/> with
    /// <c>keepKeys</c>) to the Connection <paramref name="ids"/> maps that key to (<see cref="LinkCreateResult.Ids"/>: made or reused by this move), and
    /// ONLY so: never through <c>connectionName</c>, so a Connection of the same name that was here before the move is never read. A binding with no
    /// mapped id (or whose Connection is gone) stays open and is answered by name. Its Connection's name is set from the row here, since the move may
    /// have renamed it. Runs in the caller's transaction.
    /// </summary>
    public static BoundBindings BindThroughIds(SqliteConnection c, SqliteTransaction tx, long teamId, IReadOnlyDictionary<string, long> ids)
    {
        var bound = new List<ProgramBinding>();
        var open = new List<ProgramBinding>();
        foreach (var (name, env) in c.Query(tx, "SELECT name, env_from_connections FROM main.host_tasks WHERE team_id = $t ORDER BY name;", r => (r.GetString(0), r.GetString(1)), ("$t", teamId)))
        {
            var bindings = Objects(env);
            var changed = false;
            foreach (var b in bindings)
            {
                if (Text(b, "connectionId").Length > 0) continue;   // already has a Connection: linked, or set by hand
                var key = Text(b, KeyProperty);
                string? here = null;
                if (key.Length > 0 && ids.TryGetValue(key, out var id))
                    here = c.Query(tx, "SELECT name FROM main.connections WHERE id = $i;", r => r.GetString(0), ("$i", id)).FirstOrDefault();
                var item = new ProgramBinding(name, Text(b, "name"), Text(b, "connectionName"));
                if (here is not null)
                {
                    b["connectionId"] = ids[key].ToString(System.Globalization.CultureInfo.InvariantCulture);
                    // A move is never the window: a program that starts to read a Connection that was here before loses that Connection's confirmation.
                    c.Exec(tx, "UPDATE main.connections SET confirmed_at = NULL WHERE id = $i AND confirmed_at IS NOT NULL;", ("$i", ids[key]));
                    b["connectionName"] = here;
                    bound.Add(item);
                }
                else open.Add(item);
                if (b.Remove(KeyProperty)) changed = true;
                if (here is not null) changed = true;
            }
            if (changed) c.Exec(tx, "UPDATE main.host_tasks SET env_from_connections = $e WHERE name = $n AND team_id = $t;", ("$e", new JsonArray([.. bindings]).ToJsonString()), ("$n", name), ("$t", teamId));
        }
        return new BoundBindings(bound, open);
    }

    /// <summary>
    /// Each program of a team: its name, everything that decides what it runs, and its bindings. The definition is the one the approval pin
    /// compares (<see cref="ApprovalPin.Portable"/>) plus the folder it leaves out, so a field added to it later is compared here too. A row
    /// that cannot be read has an empty definition, which equals none.
    /// </summary>
    private static List<(string Name, string Runs, string Env)> Rows(SqliteConnection c, SqliteTransaction tx, long team) =>
        [.. c.Query(tx, $"SELECT {HostTaskStore.TaskColumns} FROM main.host_tasks WHERE team_id = $t;", r =>
        {
            var env = r.GetString(14);
            try
            {
                var task = HostTaskStore.ReadTask(r);
                return (task.Def.Name, ApprovalPin.Portable(task.Def) + char.ConvertFromUtf32(31) + (task.Def.Folder ?? ""), env);
            }
            catch (JsonException) { return (r.GetString(2), "", env); }
        }, ("$t", team))];

    private static bool Same(JsonObject a, JsonObject b) =>
        Text(a, "name") == Text(b, "name") && Text(a, "connectionId") == Text(b, "connectionId") && Text(a, "field") == Text(b, "field")
        && Text(a, "connectionName") == Text(b, "connectionName") && Text(a, "connectionId").Length > 0;

    private static string Text(JsonObject o, string key) => o[key] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : "";

    private static List<JsonObject> Objects(string json)
    {
        try { return [.. (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone())]; }
        catch (JsonException) { return []; }
    }
}
