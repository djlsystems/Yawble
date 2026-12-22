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
/// The script itself is not compared here (it is in the file's repository), so such a program gets no carried approval: its first run asks.
/// </summary>
public static class TeamProgramBindings
{
    /// <summary>
    /// Opens the bindings of the team <paramref name="teamId"/> that just arrived (in the caller's transaction, so the team never exists with
    /// a wrong one). <paramref name="originalUid"/>: the uid the file's team had; the team here with that uid, if any, is the original.
    /// Answers how many bindings were opened.
    /// </summary>
    public static OpenedBindings Open(SqliteConnection c, SqliteTransaction tx, long teamId, Guid? originalUid)
    {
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
                var same = kept.TryGetValue(name, out var there) && there.Runs.Length > 0 && there.Runs == runs && there.Bindings.Any(o => Same(o, b));
                if (same || Text(b, "connectionId").Length == 0) continue;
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
