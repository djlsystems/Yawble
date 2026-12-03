using Yawble.Core.Gateway;

namespace Yawble.Core.Bus;

/// <summary>
/// What could leave through a team's Read the web: a GET carries data out in its address (path and query), so the
/// person is warned when the team's runs hold something worth keeping in.
/// </summary>
/// <param name="Repository">The team works in a repository of the person's (its main one is not the app's own empty one), or has an added one.</param>
/// <param name="Variables">The names of the team's environment variables (Team settings > Environment): each value is in every run.</param>
/// <param name="Connections">The Connections (sign-ins) an API, MCP server, mailbox or host task offered to the team uses, by name.</param>
public sealed record ReadWebRisks(bool Repository, IReadOnlyList<string> Variables, IReadOnlyList<string> Connections)
{
    /// <summary>Whether turning Read the web on needs the person's explicit confirmation.</summary>
    public bool Any => Repository || Variables.Count > 0 || Connections.Count > 0;
}

public sealed partial class BusStore
{
    /// <summary>teams.read_web and teams.read_web_passthrough (0081) as stored; off and none for no such team.</summary>
    public (bool On, string PassthroughJson) TeamReadWeb(long teamId)
    {
        using var cmd = Command("SELECT read_web, read_web_passthrough FROM teams WHERE id = $id;", ("$id", teamId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetInt64(0) != 0, r.GetString(1)) : (false, "[]");
    }

    public void SetTeamReadWeb(long teamId, bool on) =>
        Exec("UPDATE teams SET read_web = $v WHERE id = $id;", ("$v", on ? 1 : 0), ("$id", teamId));

    public void SetTeamReadWebPassthrough(long teamId, string json) =>
        Exec("UPDATE teams SET read_web_passthrough = $v WHERE id = $id;", ("$v", json), ("$id", teamId));

    /// <summary>What the team's runs hold that a GET could carry out (<see cref="ReadWebRisks"/>).</summary>
    public ReadWebRisks TeamReadWebRisks(long teamId)
    {
        var repository = Scalar<long>("""
            SELECT (SELECT count(*) FROM team_repos WHERE team_id = $t AND managed = 0)
                 + (SELECT count(*) FROM team_extra_repos WHERE team_id = $t);
            """, ("$t", teamId)) > 0;
        var variables = Yawble.Core.Teams.TeamEnv.Parse(TeamEnvJson(teamId)).Select(e => e.Key).ToList();
        var connections = new List<string>();
        using (var cmd = Command("""
            SELECT c.name FROM connections c WHERE c.id IN (
              SELECT a.connection_id FROM apis a
               WHERE a.connection_id IS NOT NULL AND (a.enabled_all = 1 OR EXISTS (SELECT 1 FROM api_teams x WHERE x.api_id = a.id AND x.team_id = $t))
              UNION SELECT s.connection_id FROM mcp_servers s
               WHERE s.connection_id IS NOT NULL AND (s.enabled_all = 1 OR EXISTS (SELECT 1 FROM mcp_server_teams x WHERE x.server_id = s.id AND x.team_id = $t))
              UNION SELECT e.connection_id FROM email_integrations e
               WHERE e.connection_id IS NOT NULL AND (e.enabled_all = 1 OR EXISTS (SELECT 1 FROM email_integration_teams x WHERE x.email_id = e.id AND x.team_id = $t))
              UNION SELECT CAST(json_extract(b.value, '$.connectionId') AS INTEGER) FROM host_tasks h, json_each(h.env_from_connections) b
               WHERE h.team_id = $t)
            ORDER BY c.name COLLATE NOCASE;
            """, ("$t", teamId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) connections.Add(r.GetString(0));
        return new ReadWebRisks(repository, variables, connections);
    }

    /// <summary>The team's Read the web requests by host (<see cref="GatewayLog.ReadWebHosts(string, DateTimeOffset?)"/>), in this store's transaction if one is open.</summary>
    public IReadOnlyList<ReadWebHostTotal> ReadWebHosts(string team, DateTimeOffset? since = null) => GatewayLog.ReadWebHosts(() => Command(""), team, since);

    /// <summary>Every run's Read the web requests, one group per run and host (<see cref="GatewayLog.ReadWebGroups"/>).</summary>
    public IReadOnlyList<ReadWebGroup> ReadWebGroups(DateTimeOffset since, int limit) => GatewayLog.ReadWebGroups(() => Command(""), since, limit);
}
