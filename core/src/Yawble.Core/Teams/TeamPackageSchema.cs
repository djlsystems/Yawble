using System.Globalization;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>One table of a team package: what it holds, how a team's rows are picked, and which columns hold ids that move.</summary>
/// <param name="Name">The table.</param>
/// <param name="Columns">Every column, in the database's order.</param>
/// <param name="Where">The condition that picks the team's rows; its parameters are <c>$t</c> (the team's id), <c>$name</c> and <c>$prefix</c>.</param>
/// <param name="Spaces">Column to id space, for each integer column that holds an id of this computer.</param>
internal sealed record PackageTable(string Name, IReadOnlyList<string> Columns, string Where, IReadOnlyDictionary<string, string> Spaces);

/// <summary>What an export leaves out with the deliverables it leaves out (<see cref="TeamPackageSchema.LeftOut"/>).</summary>
/// <param name="Rows">Table to the condition that picks its rows left out.</param>
/// <param name="Cleared">Table and column to the condition under which the column is written as null (the row stays).</param>
/// <param name="Runs">The query of the runs left out (for their transcript files), or null when none are.</param>
internal sealed record PackageLeftOut(IReadOnlyDictionary<string, string> Rows, IReadOnlyDictionary<(string Table, string Column), string> Cleared, string? Runs)
{
    /// <summary>Nothing is left out.</summary>
    public static PackageLeftOut None { get; } = new(new Dictionary<string, string>(), new Dictionary<(string, string), string>(), null);
}

/// <summary>
/// Which tables a team package carries and how a team's rows are found in them and moved into another database. The
/// registry (<see cref="TeamDataRegistry"/>) says how each table belongs to a team; the database's own foreign keys say
/// which tables need which others. A table that needs a row shared by the whole computer (a connection, an integration,
/// a script) is not carried, nor is one that needs such a table, so a package never holds a link to a row the target
/// does not have.
/// </summary>
internal static class TeamPackageSchema
{
    /// <summary>Tables not carried, and why: the computer's own state, runs in flight, clones that are rebuilt, per-computer bindings.</summary>
    private static readonly Dictionary<string, string> Excluded = new(StringComparer.Ordinal)
    {
        ["backlog_dispatches"] = "which deliverable a backlog item started stays on this computer",
        ["team_bindings"] = "folders on this computer are bound again on the target",
        ["team_key_aliases"] = "old keys belong to the organization's reservations",
        ["member_clones"] = "member clones are rebuilt on the target",
        ["member_extra_clones"] = "member clones are rebuilt on the target",
        ["run_queue"] = "nothing is queued after the team is paused",
        ["pending_deliveries"] = "nothing is waiting after the team is paused",
        ["sessions"] = "agent sessions are not resumed on another computer",
        ["wakes"] = "wakes are made again by the target",
        ["script_tells"] = "the tells of a script run are run history",
        ["script_reports"] = "what a script reported in its runs is run history",
        // A chat is the person's, whichever teams it talks about: its messages and watches name a team, its conversation often does not.
        ["concierge_conversations"] = "the person's Concierge chats stay on this computer",
        ["concierge_messages"] = "the messages of a Concierge chat stay with it",
        ["concierge_watches"] = "what a Concierge chat watches for stays with it",
        ["concierge_plans"] = "the person agreed to a plan at this computer; it never runs on another one",
        ["concierge_plan_steps"] = "the steps of a plan stay with it",
        ["team_ready_items"] = "the checklist is of this computer; the target writes its own",
        ["host_task_approvals"] = "approvals go in the manifest's approvals as pins, checked again on the target before any run",
        ["team_folders"] = "folder allows go in the manifest's approvals by binding and are mapped again on the target",
    };

    /// <summary>Whether a table is never carried; a file made when it still was has its rows, and an import leaves them in the file.</summary>
    public static bool NeverCarried(string table) => Excluded.ContainsKey(table);

    private static readonly HashSet<TeamDataGroup> CarriedGroups =
        [TeamDataGroup.Team, TeamDataGroup.TeamId, TeamDataGroup.Member, TeamDataGroup.TeamName, TeamDataGroup.Parent, TeamDataGroup.Bus];

    /// <summary>
    /// Tables of the whole computer whose rows the team's own rows point at and that travel with the team: the scripts the team
    /// uses, and the goals of its deliverables. Each is picked by those references, not by a team column.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> CarriedShared = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["scripts"] = "\"id\" IN (SELECT \"script_id\" FROM \"script_uses\" WHERE \"team_id\" = $t)",
        ["goals"] = GoalsWhere(null),
    };

    /// <summary>The condition that picks the goals of the team's deliverables, less the deliverable-goal rows an export leaves out.</summary>
    public static string GoalsWhere(string? leftOutDeliverableGoals) =>
        "\"id\" IN (SELECT \"goal_id\" FROM \"deliverable_goals\" WHERE \"deliverable\" IN (SELECT \"id\" FROM \"deliverable_heads\" WHERE \"team_id\" = $t)"
        + (leftOutDeliverableGoals is null ? "" : $" AND NOT ({leftOutDeliverableGoals})") + ")";

    /// <summary>A text key a team's rows hold that must differ for a copy beside its original, and how a new value is made.</summary>
    /// <param name="Table">The table that owns the key.</param>
    /// <param name="Column">The key column.</param>
    /// <param name="RefColumn">The name of the columns, in any other table, that refer to it and follow.</param>
    /// <param name="Make">A new value.</param>
    internal sealed record CopyRekey(string Table, string Column, string RefColumn, Func<string> Make);

    /// <summary>
    /// The primary keys and unique values that are text, not ids moved by an offset at the merge: they would collide with the
    /// original when a copy is imported to the computer the original is on, so a copy re-keys them in staging. A team that is no
    /// copy re-keys only those already here: a team deleted here leaves rows behind that keep theirs.
    /// </summary>
    public static readonly IReadOnlyList<CopyRekey> CopyRekeys =
    [
        new("run_records", "run_key", "run_key", () => "r-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()),
    ];

    /// <summary>
    /// Other unique or primary-key columns that are not ids moved at the merge, and why a copy does not collide on them: each
    /// is a value that is new for the copy, or a part of a unique key whose other part is.
    /// </summary>
    public static readonly IReadOnlyDictionary<(string Table, string Column), string> CopyNewValues = new Dictionary<(string, string), string>
    {
        [("teams", "name")] = "the copy has its own name (name_taken blocks the original's)",
        [("teams", "key")] = "the copy gets a free key, checked against keys and old keys",
        [("teams", "uid")] = "the copy gets a new uid when it is staged",
        [("teams", "folder")] = "the copy gets a free folder name",
        [("subscriptions", "subscriber")] = "a member's address, which carries the copy's team name",
        [("cursors", "subscriber")] = "a member's address, which carries the copy's team name",
        [("code_events", "team")] = "the team's name, which the copy's rename changes",
        [("deliverable_teams", "team")] = "the team's name, which the copy's rename changes",
        [("scripts", "key")] = "the import gives each script a key that is free here",
        [("goals", "name")] = "a goal of the same name here is linked and never added again",
        [("skills", "name")] ="the unique index over the name alone covers skills of no team, which a package never carries",
        [("skill_versions", "<expr>")] = "the unique index starts with the team's id, which is moved",
    };

    /// <summary>
    /// Whether a unique key (the columns of a primary key or unique index) cannot collide when a copy lands beside its original:
    /// one of its columns is moved by an offset, is re-keyed, or is a new value of the copy.
    /// </summary>
    public static bool CopySafe(PackageTable table, IReadOnlyList<string> uniqueColumns) =>
        uniqueColumns.Any(c => table.Spaces.ContainsKey(c)
            || CopyRekeys.Any(r => r.Table == table.Name && r.Column == c)
            || CopyNewValues.ContainsKey((table.Name, c)));

    /// <summary>The bus's global message order: a message's <c>seq</c> is also a deliverable's number.</summary>
    public const string Messages = "messages";

    /// <summary>The columns that hold a message's seq (a deliverable is its first message).</summary>
    private static readonly HashSet<string> MessageColumns = new(StringComparer.Ordinal)
    {
        "deliverable", "deliverable_id", "correlation_id", "causation_seq", "since_seq", "position", "dispatched_deliverable",
        "max_seq", "last_end", "last_instr", "first_member", // deliverable_heads: its newest message, end and instruction, its first from a member
        "origin_seq", "fired_seq", "last_seq", "failure_decision_seq",
    };

    /// <summary>Columns that hold a bus run's id.</summary>
    private static readonly HashSet<string> RunColumns = new(StringComparer.Ordinal) { "bus_run_id", "run_number" };

    /// <summary>The tables of a team package in the order they are loaded, and the tables left out with the reason.</summary>
    public static (List<PackageTable> Carried, List<(string Table, string Why)> Skipped) Plan(SqliteConnection c)
    {
        var existing = new Dictionary<string, List<(string Name, string Type, bool Pk)>>(StringComparer.Ordinal);
        using (var cmd = c.Command("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) existing[r.GetString(0)] = [];
        foreach (var table in existing.Keys.ToList())
        {
            using var cmd = c.Command("SELECT name, type, pk FROM pragma_table_info($t);", ("$t", table));
            using var r = cmd.ExecuteReader();
            while (r.Read()) existing[table].Add((r.GetString(0), r.GetString(1), r.GetInt64(2) > 0));
        }

        var skipped = new List<(string, string)>();
        var carried = new List<TeamTable>();
        foreach (var t in TeamDataRegistry.Tables)
        {
            if (!existing.ContainsKey(t.Name)) continue;
            if (Excluded.TryGetValue(t.Name, out var why)) { skipped.Add((t.Name, why)); continue; }
            if (!CarriedGroups.Contains(t.Group) && !CarriedShared.ContainsKey(t.Name))
            {
                if (t.Group == TeamDataGroup.Shared) skipped.Add((t.Name, "shared by the whole computer"));
                continue;
            }
            carried.Add(t);
        }

        // Foreign keys: a table that points at one that is not carried is not carried either.
        var fks = new Dictionary<string, List<(string From, string Parent)>>(StringComparer.Ordinal);
        foreach (var table in existing.Keys)
        {
            var list = new List<(string, string)>();
            using var cmd = c.Command("SELECT \"from\", \"table\" FROM pragma_foreign_key_list($t);", ("$t", table));
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add((r.GetString(0), r.GetString(1)));
            fks[table] = list;
        }
        for (var changed = true; changed;)
        {
            changed = false;
            var names = carried.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var t in carried.ToList())
            {
                var missing = fks[t.Name].FirstOrDefault(f => !names.Contains(f.Parent));
                if (missing.Parent is null) continue;
                carried.Remove(t);
                skipped.Add((t.Name, $"it uses {missing.Parent}, which is shared by the whole computer or not carried"));
                changed = true;
                break;
            }
        }

        var result = new List<PackageTable>();
        var carriedNames = carried.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var t in carried)
        {
            var cols = existing[t.Name];
            var spaces = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, type, pk) in cols)
            {
                if (!type.Contains("INT", StringComparison.OrdinalIgnoreCase)) continue;
                var space = SpaceOf(t, name, pk && cols.Count(x => x.Pk) == 1, fks[t.Name]);
                if (space is not null && carriedNames.Contains(space)) spaces[name] = space;
            }
            result.Add(new PackageTable(t.Name, cols.Select(x => x.Name).ToList(), WhereOf(t, n => existing[n].Select(x => x.Name).ToHashSet(StringComparer.Ordinal)), spaces));
        }
        return (result, skipped);
    }

    /// <summary>
    /// Every table in the database that holds a team's rows (carried or not), with its columns and the condition that picks
    /// the team's rows (parameters as <see cref="PackageTable.Where"/>). Shared and computer tables are not a team's.
    /// </summary>
    public static List<(string Table, IReadOnlyList<string> Columns, string Where)> TeamRows(SqliteConnection c)
    {
        var existing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using (var cmd = c.Command("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) existing[r.GetString(0)] = [];
        foreach (var table in existing.Keys.ToList())
        {
            using var cmd = c.Command("SELECT name FROM pragma_table_info($t);", ("$t", table));
            using var r = cmd.ExecuteReader();
            while (r.Read()) existing[table].Add(r.GetString(0));
        }
        var result = new List<(string, IReadOnlyList<string>, string)>();
        foreach (var t in TeamDataRegistry.Tables)
        {
            if (!existing.TryGetValue(t.Name, out var cols) || !CarriedGroups.Contains(t.Group)) continue;
            if (t.Group == TeamDataGroup.Parent && !cols.Contains("team_id") && !existing.ContainsKey(t.Parent)) continue;
            result.Add((t.Name, cols, WhereOf(t, n => existing.TryGetValue(n, out var x) ? x.ToHashSet(StringComparer.Ordinal) : [])));
        }
        return result;
    }

    /// <summary>The id space of an integer column, or null when its value is not an id of this computer.</summary>
    private static string? SpaceOf(TeamTable t, string column, bool soleKey, List<(string From, string Parent)> fks)
    {
        if (column == "team_id" || (t.Name == "teams" && column == "id")) return "teams";
        if (column == "dispatched_team_id") return "teams";
        if (column == "script_id") return "scripts";
        if (t.Name == Messages && column == "seq") return Messages;
        if (t.Name == "deliverable_heads" && column == "id") return Messages;
        if (column == "id" && soleKey) return t.Name;
        if (column == "member_id") return "members";
        if (MessageColumns.Contains(column)) return Messages;
        if (RunColumns.Contains(column)) return "runs";
        if (fks.FirstOrDefault(f => f.From == column).Parent is { } fk) return fk == "deliverable_heads" ? Messages : fk;
        if (t.Group == TeamDataGroup.Parent && t.Link == column && t.Parent.Length > 0) return t.Parent == "deliverable_heads" ? Messages : t.Parent;
        return null;
    }

    /// <summary>
    /// The team's messages, the stall raises of its deliverables and the messages that end them: the app publishes a raise
    /// and an expiry, and the person's close and the host's completion come from a source with no team, so they name none.
    /// Without a raise the imported deliverable is raised anew and a dismissed "stalled" alert shows again; without the end
    /// the carried deliverable's head names an end that is not there and it counts as open. Such a message goes only with
    /// its cause, which a row may not point past.
    /// </summary>
    private const string TeamMessages =
        "(\"team_id\" = $t OR (\"team_id\" IS NULL AND \"type\" IN ('" + DeliverableStallRules.StalledType + "', '"
        + MessageTypes.DeliverableCompleted + "', '" + MessageTypes.DeliverableClosed + "', '" + MessageTypes.DeliverableExpired + "')"
        + " AND \"correlation_id\" IN (SELECT \"id\" FROM \"deliverable_heads\" WHERE \"team_id\" = $t)"
        + " AND (\"causation_seq\" IS NULL OR \"causation_seq\" IN (SELECT \"seq\" FROM \"messages\" WHERE \"team_id\" = $t))))";

    private static string WhereOf(TeamTable t, Func<string, HashSet<string>> columnsOf)
    {
        if (CarriedShared.TryGetValue(t.Name, out var shared)) return shared;
        var columns = columnsOf(t.Name);
        switch (t.Group)
        {
            case TeamDataGroup.Team: return "\"id\" = $t";
            case TeamDataGroup.TeamId: return "\"team_id\" = $t";
            case TeamDataGroup.Member: return "\"member_id\" IN (SELECT id FROM members WHERE team_id = $t)";
            case TeamDataGroup.TeamName: return columns.Contains("team_id") ? "\"team_id\" = $t" : "\"team\" = $name COLLATE NOCASE";
            case TeamDataGroup.Bus:
                return t.Name == "messages" ? TeamMessages : "\"subscriber\" LIKE $prefix ESCAPE '\\'";
            default:
                if (columns.Contains("team_id")) return "\"team_id\" = $t";
                var parent = TeamDataRegistry.Find(t.Parent) ?? throw new InvalidOperationException($"{t.Name} has no parent in the registry");
                return $"\"{t.Link}\" IN (SELECT \"id\" FROM \"{parent.Name}\" WHERE {WhereOf(parent, columnsOf)})";
        }
    }

    /// <summary>
    /// Columns a row is not left out for: a place in the log (a subscriber's cursor), or a
    /// message the row only names (a deliverable's row goes by its own id).
    /// </summary>
    private static readonly HashSet<(string Table, string Column)> LogMarks =
        [("cursors", "position"), ("backlog_items", "dispatched_deliverable"), ("script_proposals", "script_id"),
         ("deliverable_heads", "max_seq"), ("deliverable_heads", "last_end"), ("deliverable_heads", "last_instr"), ("deliverable_heads", "first_member"),
         ("messages", "origin_seq"), ("wakes", "fired_seq")];

    /// <summary>
    /// Columns that only say which deliverable a row of essentials was written in (a skill version), or which message a row
    /// last had to do with (a trigger's last fire, a script's open decision): when that deliverable is
    /// left out the row stays and the column is cleared.
    /// </summary>
    private static readonly HashSet<(string Table, string Column)> Provenance = [("skill_versions", "deliverable_id"), ("triggers", "last_seq"), ("script_uses", "failure_decision_seq")];

    /// <summary>
    /// The rows an export leaves out with the deliverables <paramref name="deliverables"/> (a query of their ids): their
    /// messages, then every row with an id column (<see cref="PackageTable.Spaces"/>) that points at a row left out, and
    /// every row that points at one of those, until nothing more is left out. A card of such a deliverable goes with its
    /// trail; a run goes with its transcript, events, items and record. A link of a table to its own rows is not followed
    /// (only the messages have one, and a message's cause is in its own deliverable).
    /// </summary>
    public static PackageLeftOut LeftOut(IReadOnlyList<PackageTable> tables, string deliverables)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [Messages] = $"SELECT \"seq\" FROM \"messages\" WHERE \"correlation_id\" IN ({deliverables})",
        };
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        var cleared = new Dictionary<(string, string), string>();
        var passes = 0;
        for (var changed = true; changed;)
        {
            changed = false;
            if (passes++ > tables.Count + 1) throw new InvalidOperationException("the id links between the package's tables make a loop");
            foreach (var t in tables)
            {
                var links = new List<string>();
                foreach (var (column, space) in t.Spaces.OrderBy(s => s.Key, StringComparer.Ordinal))
                {
                    if (space == t.Name && column == Owner(space).Column) continue;
                    if (space == t.Name && t.Name != Messages) continue;
                    if (LogMarks.Contains((t.Name, column)) || !ids.TryGetValue(space, out var left)) continue;
                    // A null id points at nothing: "IS NOT NULL" keeps the test false, never null, so NOT (...) keeps the row.
                    var points = $"(\"{column}\" IS NOT NULL AND \"{column}\" IN ({left}))";
                    if (Provenance.Contains((t.Name, column))) { cleared[(t.Name, column)] = points; continue; }
                    links.Add(points);
                }
                if (links.Count == 0) continue;
                var condition = string.Join(" OR ", links);
                if (rows.TryGetValue(t.Name, out var had) && had == condition) continue;
                rows[t.Name] = condition;
                var own = Owner(t.Name).Column;
                if (t.Name != Messages && t.Spaces.TryGetValue(own, out var ownSpace) && ownSpace == t.Name)
                    ids[t.Name] = $"SELECT \"{own}\" FROM \"{t.Name}\" WHERE {condition}";
                changed = true;
            }
        }
        return new PackageLeftOut(rows, cleared, ids.GetValueOrDefault("runs"));
    }

    /// <summary>The table that owns an id space, and the column that holds its ids.</summary>
    public static (string Table, string Column) Owner(string space) => space == Messages ? (Messages, "seq") : (space, "id");

    /// <summary>The expression that moves one id column by its space's offset; a NULL or non-positive value (no id) stays as it is.</summary>
    public static string Moved(string alias, string column, long offset) =>
        $"CASE WHEN {alias}.\"{column}\" IS NULL OR {alias}.\"{column}\" <= 0 THEN {alias}.\"{column}\" ELSE {alias}.\"{column}\" + {offset.ToString(CultureInfo.InvariantCulture)} END";

    /// <summary>A LIKE pattern for the addresses ("Team/Member") of a team's members.</summary>
    public static string AddressPrefix(string teamName) =>
        teamName.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "/%";
}
