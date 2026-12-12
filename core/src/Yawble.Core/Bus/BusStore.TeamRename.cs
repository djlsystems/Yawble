using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Bus;

/// <summary>
/// A team's rename (teams.rename). The row keeps its id, key, uid and folder (0100 teams.folder): nothing on disk moves.
/// Its branches keep the part they had (0100 teams.branch_name). What still names the team in text follows the new name,
/// in the same transaction:
/// <list type="bullet">
/// <item>every value that is one of its members' addresses ("Team/Member") or instruction types
///   (agent.instruction.Team/Member), in any table that is not append-only: the bus's subscriptions, cursors and waiting
///   deliveries, the message log's sources and types, asks and call history;</item>
/// <item>the name columns of the tables linked by the team's id (<see cref="TeamLink"/>), and any other team-name column
///   that holds the old name.</item>
/// </list>
/// </summary>
public sealed partial class BusStore
{
    /// <summary>The columns that hold a member's address or an instruction type ("Team/Member").</summary>
    private static readonly string[] AddressColumns =
        ["subscriber", "source", "type", "member", "first_member", "asked_by", "requested_by", "started_by", "proposed_by", "created_by", "added_by",
         "dispatched_by", "updated_by"];

    /// <summary>The columns that hold a team's name.</summary>
    private static readonly string[] TeamNameColumns = ["team", "dispatched_team"];

    /// <summary>
    /// Renames the team (checked by the caller: the name rules, no other team with the name in any letter case). Returns
    /// the old name. Call inside a transaction.
    /// </summary>
    public string RenameTeam(long teamId, string newName)
    {
        var old = Scalar<string?>("SELECT name FROM teams WHERE id = $id;", ("$id", teamId))
            ?? throw new BusRefusal("no_such_team", $"there is no team {teamId}");
        var members = TeamMembers(teamId);
        // The branch part is kept from the first name on: team/<part> and members/<part>/<name> stay where they are.
        Exec("UPDATE teams SET name = $n, branch_name = coalesce(branch_name, $b) WHERE id = $id;",
            ("$n", newName), ("$b", Yawble.Core.Teams.TeamRepos.SlugOf(old)), ("$id", teamId));

        Exec("CREATE TEMP TABLE IF NOT EXISTS team_rename_map (old TEXT PRIMARY KEY COLLATE NOCASE, new TEXT NOT NULL) WITHOUT ROWID;");
        Exec("DELETE FROM temp.team_rename_map;");
        foreach (var m in members)
        {
            var from = $"{old}/{m.Name}";
            var to = $"{newName}/{m.Name}";
            Exec("INSERT OR REPLACE INTO temp.team_rename_map (old, new) VALUES ($o, $n);", ("$o", from), ("$n", to));
            Exec("INSERT OR REPLACE INTO temp.team_rename_map (old, new) VALUES ($o, $n);",
                ("$o", MessageTypes.InstructionPrefix + from), ("$n", MessageTypes.InstructionPrefix + to));
        }
        var linked = TeamLink.Links.Select(l => (l.Table, l.NameColumn)).ToHashSet();
        foreach (var (table, columns) in TextColumns(AddressColumns.Concat(TeamNameColumns)))
        {
            var addresses = columns.Where(c => AddressColumns.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
            if (addresses.Count > 0 && members.Count > 0)
            {
                var set = string.Join(", ", addresses.Select(c => $"\"{c}\" = coalesce((SELECT r.new FROM temp.team_rename_map r WHERE r.old = \"{table}\".\"{c}\"), \"{c}\")"));
                var where = string.Join(" OR ", addresses.Select(c => $"\"{c}\" COLLATE NOCASE IN (SELECT old FROM temp.team_rename_map)"));
                Exec($"UPDATE OR IGNORE \"{table}\" SET {set} WHERE {where};");
            }
            foreach (var c in columns.Where(c => TeamNameColumns.Contains(c, StringComparer.OrdinalIgnoreCase)))
            {
                if (linked.Contains((table, c)))
                {
                    var idColumn = TeamLink.Links.First(l => l.Table == table && l.NameColumn == c).IdColumn;
                    // deliverable_teams keeps the name in lower case.
                    var value = table == "deliverable_teams" ? "lower($n)" : "$n";
                    Exec($"UPDATE OR IGNORE \"{table}\" SET \"{c}\" = {value} WHERE \"{idColumn}\" = $id;", ("$n", newName), ("$id", teamId));
                }
                else
                {
                    Exec($"UPDATE OR IGNORE \"{table}\" SET \"{c}\" = $n WHERE \"{c}\" = $o COLLATE NOCASE;", ("$n", newName), ("$o", old));
                }
            }
        }
        Exec("DROP TABLE temp.team_rename_map;");
        return old;
    }

    /// <summary>The part a renamed team's branches keep (0100 teams.branch_name); null while it has its first name.</summary>
    public string? TeamBranchName(long teamId) => Scalar<string?>("SELECT branch_name FROM teams WHERE id = $id;", ("$id", teamId));

    /// <summary>The team's folder name under teams/ (0100 teams.folder); null when there is no such team.</summary>
    public string? TeamFolder(long teamId) => Scalar<string?>("SELECT folder FROM teams WHERE id = $id;", ("$id", teamId));

    /// <summary>
    /// The database's tables that have any of <paramref name="names"/> as a column, with those columns: ordinary tables
    /// only, never one that refuses an update (an append-only log).
    /// </summary>
    private List<(string Table, List<string> Columns)> TextColumns(IEnumerable<string> names)
    {
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tables = new List<string>();
        using (var cmd = Command("""
            SELECT m.name FROM sqlite_master m
            WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite_%' AND m.sql NOT LIKE 'CREATE VIRTUAL%'
              AND NOT EXISTS (SELECT 1 FROM sqlite_master t WHERE t.type = 'trigger' AND t.tbl_name = m.name
                              AND t.sql LIKE '%BEFORE UPDATE%' AND t.sql LIKE '%RAISE%')
            ORDER BY m.name;
            """))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) tables.Add(r.GetString(0));
        var list = new List<(string, List<string>)>();
        foreach (var table in tables)
        {
            var columns = new List<string>();
            using var cmd = Command("SELECT name, type FROM pragma_table_info($t);", ("$t", table));
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (wanted.Contains(r.GetString(0)) && !r.GetString(1).Contains("INT", StringComparison.OrdinalIgnoreCase)) columns.Add(r.GetString(0));
            if (columns.Count > 0) list.Add((table, columns));
        }
        return list;
    }
}
