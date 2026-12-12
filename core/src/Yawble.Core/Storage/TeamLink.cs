using Microsoft.Data.Sqlite;

namespace Yawble.Core.Storage;

/// <summary>
/// The tables that once named their team only by its name in a text column (board cards, backlog items and dispatches,
/// code events, deliverable teams, tool calls, Concierge messages and watches, run records, script tells) also hold the
/// team's id (0099). Every insert writes it, and every read that filters or joins by team goes by it, so a team can be
/// renamed without losing its rows. The name column is still written as before; no read depends on it.
/// SQL fragments for those reads and writes: teams.name is UNIQUE COLLATE NOCASE, so a name matches its team in any
/// letter case, through the name's own index.
/// </summary>
public static class TeamLink
{
    /// <summary>The id of the team the parameter names, in any letter case; NULL when no team has that name.</summary>
    public static string IdOf(string parameter) => $"(SELECT id FROM teams WHERE name = {parameter})";

    /// <summary>The id column is that of the team the parameter names (never true for a name no team has).</summary>
    public static string Is(string idColumn, string parameter) => $"{idColumn} = {IdOf(parameter)}";

    /// <summary>
    /// The team's name as it is now, read through the id column; the row's own name column when the row has no team id
    /// (a name no team had when it was written, or a team since deleted).
    /// </summary>
    public static string NameOf(string idColumn, string nameColumn) =>
        $"coalesce((SELECT name FROM teams WHERE id = {idColumn}), {nameColumn})";

    /// <summary>The tables 0099 linked, each with its name column and its id column.</summary>
    public static IReadOnlyList<(string Table, string NameColumn, string IdColumn)> Links { get; } =
    [
        ("board_cards", "team", "team_id"),
        ("backlog_items", "team", "team_id"),
        ("backlog_items", "dispatched_team", "dispatched_team_id"),
        ("backlog_dispatches", "team", "team_id"),
        ("code_events", "team", "team_id"),
        ("deliverable_teams", "team", "team_id"),
        ("integration_calls", "team", "team_id"),
        ("concierge_messages", "team", "team_id"),
        ("concierge_watches", "team", "team_id"),
        ("run_records", "team", "team_id"),
        ("script_tells", "team", "team_id"),
    ];

    /// <summary>
    /// For each linked column: how many rows name a team and got its id, and how many name a team that does not exist
    /// (their id stays NULL). A row with no name (the person's own backlog item, a call made for no team) is in neither.
    /// </summary>
    public static IReadOnlyList<(string Table, string Column, long Linked, long Unlinked)> Counts(SqliteConnection c, SqliteTransaction? tx)
    {
        var list = new List<(string, string, long, long)>();
        foreach (var (table, name, id) in Links)
        {
            using var cmd = c.Command(tx,
                $"SELECT count({id}), count(*) - count({id}) FROM {table} WHERE {name} IS NOT NULL AND {name} <> '';");
            using var r = cmd.ExecuteReader();
            r.Read();
            list.Add((table, name, r.GetInt64(0), r.GetInt64(1)));
        }
        return list;
    }

    /// <summary>After 0099: one log line per linked column, saying how many rows were linked and how many name no team.</summary>
    internal static void LogBackfill(SqliteConnection c, SqliteTransaction tx, Action<string> log)
    {
        foreach (var (table, column, linked, unlinked) in Counts(c, tx))
            log($"team links: {table}.{column}: {linked} linked to their team, {unlinked} name no team (left unlinked)");
    }
}
