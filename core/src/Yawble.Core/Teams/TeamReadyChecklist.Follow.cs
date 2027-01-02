using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// What the Connection entries of every team's checklist do when the Connection is renamed or deleted. They are changed in the transaction of the
/// Connection's own row, so a save or delete that is refused changes no entry.
/// </summary>
public sealed partial class TeamReadyChecklist
{
    private sealed record Row(long Team, string Name, string Subject, string Fails, string Fix, string CreatedAt, string LinkEntry)
    {
        public string Base => Subject.Contains(FieldsMark) ? Subject[..Subject.IndexOf(FieldsMark)] : Subject;

        public List<string> Fields => Subject.Contains(FieldsMark)
            ? [.. Subject[(Subject.IndexOf(FieldsMark) + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries)]
            : [];
    }

    private static List<Row> ConnectionRows(SqliteConnection c, SqliteTransaction tx, params string[] names) =>
        [.. c.Query(tx, "SELECT team_id, name, subject, fails, fix, created_at, link_entry FROM team_ready_items WHERE kind = $k ORDER BY team_id, created_at, name, subject;",
                r => new Row(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6)), ("$k", Secret))
            .Where(r => IsConnectionSubject(r.Base) && names.Any(n => string.Equals(r.Name, n, StringComparison.OrdinalIgnoreCase)))];

    private static void Delete(SqliteConnection c, SqliteTransaction tx, Row r) =>
        c.Exec(tx, "DELETE FROM team_ready_items WHERE team_id = $t AND kind = $k AND name = $n AND subject = $s;",
            ("$t", r.Team), ("$k", Secret), ("$n", r.Name), ("$s", r.Subject));

    private static void Insert(SqliteConnection c, SqliteTransaction tx, Row r) =>
        c.Exec(tx, "INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at, link_entry) VALUES ($t, $k, $n, $s, $f, $x, $at, $e);",
            ("$t", r.Team), ("$k", Secret), ("$n", r.Name), ("$s", r.Subject), ("$f", r.Fails), ("$x", r.Fix), ("$at", r.CreatedAt), ("$e", r.LinkEntry));

    /// <summary>
    /// One row for a group of rows that share a team, a name and the sort of subject: the first one's words, every named field of them all, the
    /// earliest creation time and every recorded user.
    /// </summary>
    private static Row Merged(IReadOnlyList<Row> group, string name, string subjectBase, IEnumerable<Row>? fieldsFrom = null)
    {
        var fields = (fieldsFrom ?? group).SelectMany(g => g.Fields).Distinct(StringComparer.Ordinal).ToList();
        var first = group[0];
        return first with
        {
            Name = name,
            Subject = fields.Count == 0 ? subjectBase : subjectBase + FieldsMark + string.Join(',', fields),
            CreatedAt = group.Min(g => g.CreatedAt)!,
            LinkEntry = MergedUsers(group.Select(g => g.LinkEntry)),
        };
    }

    /// <summary>
    /// The entries of the Connection <paramref name="old"/> become the entries of <paramref name="name"/>, in every team (the old name is matched
    /// ignoring case). Where the team already has an entry for the new name the two become one: a skipped-secret entry wins over a plain one, and
    /// the named fields of both are kept. Runs inside the caller's transaction.
    /// </summary>
    internal static void FollowRename(SqliteConnection c, SqliteTransaction tx, string old, string name)
    {
        if (string.Equals(old, name, StringComparison.Ordinal)) return;
        foreach (var team in ConnectionRows(c, tx, old, name).GroupBy(r => r.Team))
        {
            if (!team.Any(r => string.Equals(r.Name, old, StringComparison.OrdinalIgnoreCase))) continue;
            var rows = team.OrderBy(r => string.Equals(r.Name, name, StringComparison.Ordinal) ? 0 : 1).ToList();
            var confirmed = rows.Any(r => IsConfirmSubject(r.Base));
            foreach (var r in rows) Delete(c, tx, r);
            foreach (var group in rows.Where(r => !confirmed || IsConfirmSubject(r.Base)).GroupBy(r => r.Base))
                Insert(c, tx, Merged([.. group], name, group.Key, rows));
        }
    }

    /// <summary>
    /// What a Connection that is being deleted does to the entries of its name, decided per team BEFORE the row goes (the rows that use it then lose
    /// their connection_id): an entry of a team that nothing uses the Connection for is removed; one of a team that still has a user stays, as the plain
    /// entry (there is nothing left to keep or confirm), with the users recorded so a later read can tell when none of them is left. Runs inside the caller's transaction.
    /// </summary>
    internal static void FollowDelete(SqliteConnection c, SqliteTransaction tx, long connectionId, string name)
    {
        foreach (var team in ConnectionRows(c, tx, name).GroupBy(r => r.Team))
        {
            var users = UsersOf(c, tx, connectionId, team.Key);
            var rows = team.ToList();
            foreach (var r in rows) Delete(c, tx, r);
            if (users.Count == 0) continue;
            var record = new JsonObject { ["connection"] = connectionId, ["users"] = users }.ToJsonString();
            foreach (var group in rows.GroupBy(r => PlainOf(r.Base)))
            {
                var merged = Merged([.. group.Select(r => r with { Fails = "", Fix = "", LinkEntry = "" })], group.First().Name, group.Key);
                Insert(c, tx, merged with { LinkEntry = record });
            }
        }
    }

    private static string PlainOf(string subjectBase) => subjectBase switch
    {
        ConfirmConnectionSubject => ConnectionSubject,
        ConfirmTokenSubject => TokenSubject,
        _ => subjectBase,
    };

    private const string UserApi = "api", UserMcp = "mcp", UserEmail = "email", UserProgram = "program";

    /// <summary>
    /// What uses the Connection for the team: an API, website, MCP server or mailbox that is on for it (for every team, or linked to it), and a
    /// program of the team with a variable taken from it (host_tasks.env_from_connections), each as <c>{t, id}</c>.
    /// </summary>
    private static JsonArray UsersOf(SqliteConnection c, SqliteTransaction? tx, long connectionId, long teamId)
    {
        var users = new JsonArray();
        void Add(string type, string sql)
        {
            foreach (var id in c.Query(tx, sql, r => r.GetInt64(0), ("$c", connectionId), ("$t", teamId)))
                users.Add(new JsonObject { ["t"] = type, ["id"] = id });
        }
        Add(UserApi, "SELECT a.id FROM apis a WHERE a.connection_id = $c AND (a.enabled_all = 1 OR EXISTS (SELECT 1 FROM api_teams x WHERE x.api_id = a.id AND x.team_id = $t)) ORDER BY a.id;");
        Add(UserMcp, "SELECT s.id FROM mcp_servers s WHERE s.connection_id = $c AND (s.enabled_all = 1 OR EXISTS (SELECT 1 FROM mcp_server_teams x WHERE x.server_id = s.id AND x.team_id = $t)) ORDER BY s.id;");
        Add(UserEmail, "SELECT e.id FROM email_integrations e WHERE e.connection_id = $c AND (e.enabled_all = 1 OR EXISTS (SELECT 1 FROM email_integration_teams x WHERE x.email_id = e.id AND x.team_id = $t)) ORDER BY e.id;");
        Add(UserProgram, """
            SELECT DISTINCT h.id FROM host_tasks h, json_each(h.env_from_connections) b
            WHERE h.team_id = $t AND CAST(json_extract(b.value, '$.connectionId') AS TEXT) = CAST($c AS TEXT) ORDER BY h.id;
            """);
        return users;
    }

    /// <summary>The users two records name, as one record; an empty text when there are none.</summary>
    private static string MergedUsers(IEnumerable<string> records)
    {
        var users = new JsonArray();
        long? connection = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in records.Where(r => r.Length > 0))
        {
            try
            {
                if (JsonNode.Parse(text) is not JsonObject o || o["users"] is not JsonArray list) continue;
                connection ??= o["connection"] is JsonValue cv && cv.TryGetValue<long>(out var cid) ? cid : null;
                foreach (var u in list.OfType<JsonObject>())
                    if (seen.Add(u.ToJsonString())) users.Add(u.DeepClone());
            }
            catch (JsonException) { /* a record that cannot be read adds no user */ }
        }
        return users.Count == 0 ? "" : new JsonObject { ["connection"] = connection, ["users"] = users }.ToJsonString();
    }

    /// <summary>
    /// Whether the item records users of a Connection that was deleted, and one of them is still there: on for the team and without another Connection.
    /// True when the item records none. A record that cannot be read throws, so the caller says that the item could not be checked.
    /// <paramref name="callsOnly"/> leaves the programs out: only what calls through the Connection counts.
    /// </summary>
    private bool AnyRecordedUserLeft(long teamId, ReadyItem item, bool callsOnly = false)
    {
        if (item.LinkEntry.Length == 0) return true;
        if (JsonNode.Parse(item.LinkEntry) is not JsonObject o || o["users"] is null) return true;
        if (o["users"] is not JsonArray users || o["connection"] is not JsonValue cv || !cv.TryGetValue<long>(out var connectionId))
            throw new InvalidOperationException("the recorded users cannot be read");
        using var c = Db.Open(Cs);
        foreach (var user in users)
        {
            if (user is not JsonObject u || u["t"] is not JsonValue tv || !tv.TryGetValue<string>(out var type) || u["id"] is not JsonValue iv || !iv.TryGetValue<long>(out var id))
                throw new InvalidOperationException("the recorded users cannot be read");
            if (callsOnly && type == UserProgram) continue;
            var sql = type switch
            {
                UserApi => "SELECT count(*) FROM apis a WHERE a.id = $i AND a.connection_id IS NULL AND (a.enabled_all = 1 OR EXISTS (SELECT 1 FROM api_teams x WHERE x.api_id = a.id AND x.team_id = $t));",
                UserMcp => "SELECT count(*) FROM mcp_servers s WHERE s.id = $i AND s.connection_id IS NULL AND (s.enabled_all = 1 OR EXISTS (SELECT 1 FROM mcp_server_teams x WHERE x.server_id = s.id AND x.team_id = $t));",
                UserEmail => "SELECT count(*) FROM email_integrations e WHERE e.id = $i AND e.connection_id IS NULL AND (e.enabled_all = 1 OR EXISTS (SELECT 1 FROM email_integration_teams x WHERE x.email_id = e.id AND x.team_id = $t));",
                UserProgram => """
                    SELECT count(*) FROM host_tasks h, json_each(h.env_from_connections) b
                    WHERE h.id = $i AND h.team_id = $t AND CAST(json_extract(b.value, '$.connectionId') AS TEXT) = CAST($c AS TEXT);
                    """,
                _ => throw new InvalidOperationException("the recorded users cannot be read"),
            };
            if ((type == UserProgram ? c.ScalarLong(sql, ("$i", id), ("$t", teamId), ("$c", connectionId)) : c.ScalarLong(sql, ("$i", id), ("$t", teamId))) > 0) return true;
        }
        return false;
    }
}
