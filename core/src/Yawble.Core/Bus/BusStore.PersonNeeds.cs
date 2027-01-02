using System.Globalization;

namespace Yawble.Core.Bus;

/// <summary>The stored lists of what deliverables will need from the person, and the state of the requests they name.</summary>
public sealed partial class BusStore
{
    public void SavePersonNeeds(long teamId, long deliverable, string lines, string at) => Exec(
        """
        INSERT INTO person_needs (team_id, deliverable, lines, updated_at) VALUES ($t, $d, $l, $at)
        ON CONFLICT (team_id, deliverable) DO UPDATE SET lines = excluded.lines, updated_at = excluded.updated_at;
        """,
        ("$t", teamId), ("$d", deliverable), ("$l", lines), ("$at", at));

    /// <summary>A deliverable's list as stored; null when the Manager gave none.</summary>
    public (string Lines, string UpdatedAt)? PersonNeeds(long teamId, long deliverable)
    {
        using var cmd = Command("SELECT lines, updated_at FROM person_needs WHERE team_id = $t AND deliverable = $d;", ("$t", teamId), ("$d", deliverable));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1)) : null;
    }

    /// <summary>The teams that have a list at all.</summary>
    public IReadOnlySet<long> TeamsWithPersonNeeds()
    {
        using var cmd = Command("SELECT DISTINCT team_id FROM person_needs;");
        using var r = cmd.ExecuteReader();
        var teams = new HashSet<long>();
        while (r.Read()) teams.Add(r.GetInt64(0));
        return teams;
    }

    /// <summary>
    /// A team's request as it stands, waiting or answered; null when the team has none of that id. Reads only.
    /// </summary>
    /// <param name="askKind">network, tool, folder or approval: each has its own table.</param>
    public PersonAsk? PersonRequest(long teamId, string askKind, long id)
    {
        var (table, what, lineKind) = askKind switch
        {
            "network" => ("network_asks", "host", "host"),
            "tool" => ("tool_asks", "tool", "tool"),
            "folder" => ("folder_asks", "path", "folder"),
            "approval" => ("integration_asks", "integration", "cloud"),
            _ => throw new ArgumentOutOfRangeException(nameof(askKind), askKind, "no such kind of request"),
        };
        using var cmd = Command($"SELECT state, deliverable, at, {what} FROM {table} WHERE id = $id AND team_id = $t;", ("$id", id), ("$t", teamId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var state = r.GetString(0) switch
        {
            "pending" or "installing" => PersonNeedRules.Waiting,
            "allowed" or "approved" or "installed" => PersonNeedRules.Allowed,
            _ => PersonNeedRules.Declined,
        };
        DateTimeOffset? since = DateTimeOffset.TryParse(r.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
        return new PersonAsk(askKind, id, r.IsDBNull(1) ? 0 : r.GetInt64(1), state, since, lineKind, r.GetString(3));
    }
}
