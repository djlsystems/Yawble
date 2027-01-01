using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// One group of what a team package does not carry, in words for the person: no table name reaches them.
/// </summary>
/// <param name="Key">A short stable name of the group.</param>
/// <param name="Label">What it is, in plain words.</param>
/// <param name="Why">One line: why it is not carried or what happens instead.</param>
/// <param name="Count">How many rows of this team it covers; null for a file made before the count was written.</param>
public sealed record NotCarriedGroup(string Key, string Label, string Why, long? Count);

/// <summary>
/// The groups of the tables a package does not carry. Every table <see cref="TeamPackageSchema.Plan"/> leaves out belongs to one
/// (a test reads the registry), and the export counts the team's rows of each group.
/// </summary>
internal static class TeamNotCarried
{
    private sealed record Group(string Key, string Label, string Why, string[] Tables, string[] Prefixes);

    private static readonly Group[] Groups =
    [
        new("connections", "Connections and integrations",
            "their descriptions are in the file (what each is, its address, its account and your note), but a key, password or token is in the file only when Include secrets is on, and then it is sealed with the passphrase; without it nothing secret leaves this computer and each is connected again on the computer it lands on",
            ["connections"], ["integration", "mcp_", "api", "email_"]),
        new("scriptReports", "What scripts reported and told in their runs",
            "it belongs to runs that happened on this computer",
            ["script_reports", "script_tells"], []),
        new("scriptTools", "Script debugging and code chat",
            "breakpoints, explanations and the chat about a script's code stay with the original script",
            ["script_breakpoints", "script_code_messages", "script_explanations"], []),
        new("queue", "Run queue and wakes",
            "no run is queued or resumed on another computer: the team starts paused, and the work that still waited for a member comes with it and starts when you resume it",
            ["run_queue", "sessions", "wakes"], []),
        new("clones", "Members' working copies",
            "they are rebuilt from the team's repositories on the computer it lands on",
            ["member_clones", "member_extra_clones"], []),
        new("approvals", "Folder bindings and program approvals",
            "folders are chosen again on the computer it lands on, and each host program is checked before its first run",
            ["team_bindings", "team_folders", "host_task_approvals"], []),
        new("oldKeys", "Old team keys",
            "an old key belongs to the organization's reservations, not to a file",
            ["team_key_aliases"], []),
        new("checklist", "The setup checklist",
            "the computer it lands on writes its own",
            ["team_ready_items"], []),
        new("dispatches", "Which deliverable each backlog item started",
            "the backlog items come, but what they started stays on this computer",
            ["backlog_dispatches"], []),
        new("conciergeChats", "Concierge chats",
            "your chats with the Concierge, and what they watch for, are yours and not the team's: they stay on this computer",
            ["concierge_conversations", "concierge_messages", "concierge_watches"], []),
        new("conciergePlans", "Concierge plans and their steps",
            "you agreed to them at this computer, so they never run on another one",
            ["concierge_plans", "concierge_plan_steps"], []),
        new("roles", "The computer's roles",
            "roles are shared by the whole computer and stay on it",
            ["roles"], []),
    ];

    /// <summary>The group a table not carried belongs to, or null when it has none.</summary>
    public static NotCarriedGroup? GroupOf(string table) =>
        Groups.FirstOrDefault(g => g.Tables.Contains(table, StringComparer.Ordinal) || g.Prefixes.Any(p => table.StartsWith(p, StringComparison.Ordinal))) is { } g
            ? new NotCarriedGroup(g.Key, g.Label, g.Why, null) : null;

    /// <summary>
    /// The groups of what this export leaves out that hold rows of the team <paramref name="teamId"/>, with how many rows each holds.
    /// <paramref name="skipped"/> is what the plan left out; the rows are counted with the same conditions the export carries by.
    /// </summary>
    public static IReadOnlyList<NotCarriedGroup> Count(SqliteConnection c, long teamId, string teamName, IEnumerable<string> skipped)
    {
        var where = TeamPackageSchema.TeamRows(c).ToDictionary(t => t.Table, t => t.Where, StringComparer.Ordinal);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in skipped)
        {
            if (!where.TryGetValue(table, out var condition) || GroupOf(table) is not { } group) continue;
            var rows = c.ScalarLong($"SELECT count(*) FROM \"{table}\" WHERE {condition};",
                ("$t", teamId), ("$name", teamName), ("$prefix", TeamPackageSchema.AddressPrefix(teamName)));
            if (rows > 0) counts[group.Key] = counts.GetValueOrDefault(group.Key) + rows;
        }
        return [.. Groups.Where(g => counts.ContainsKey(g.Key)).Select(g => new NotCarriedGroup(g.Key, g.Label, g.Why, counts[g.Key]))];
    }

    /// <summary>The groups of a file made before the groups were written: its table names, each group once, with no count.</summary>
    public static IReadOnlyList<NotCarriedGroup> OfTables(IEnumerable<string> tables) =>
        [.. tables.Select(GroupOf).OfType<NotCarriedGroup>().GroupBy(g => g.Key).Select(g => g.First())];
}
