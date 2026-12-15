using System.Text.Json;
using Yawble.Core.Connections;

namespace Yawble.Core.Bus;

/// <summary>One field of a Connection in the manifest: its key and label, and whether it is a secret. Never a value.</summary>
public sealed record ManifestField(string Key, string Label, bool Secret);

/// <summary>A Connection the team reaches, as the manifest names it: <paramref name="Uid"/> is the text of connections.uid.</summary>
public sealed record ManifestConnection(string? Uid, string Name, string Kind, IReadOnlyList<ManifestField> Fields);

/// <summary>What a team needs re-entered or re-connected on another computer: only names.</summary>
public sealed record SecretsManifest(IReadOnlyList<string> Env, IReadOnlyList<ManifestConnection> Connections, IReadOnlyList<string> AgentClis);

public sealed partial class BusStore
{
    /// <summary>
    /// The team's secrets manifest, from the database rows alone: the team's variable names, the Connections its APIs, MCP
    /// servers, mailboxes and host tasks reach (or that are offered to every team), and the agent CLIs of its members. It
    /// reads no value: not a variable's, and nothing from the credential store.
    /// </summary>
    public SecretsManifest TeamSecretsManifest(long teamId)
    {
        var env = Yawble.Core.Teams.TeamEnv.Parse(TeamEnvJson(teamId)).Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();
        var connections = new List<ManifestConnection>();
        using (var cmd = Command("""
            SELECT c.uid, c.name, c.kind, c.fields FROM connections c WHERE c.id IN (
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
            while (r.Read())
                connections.Add(new ManifestConnection(ConnectionUids.Text(r.IsDBNull(0) ? null : (byte[])r[0]), r.GetString(1), r.GetString(2), FieldsOf(r.GetString(3))));
        var clis = new List<string>();
        using (var cmd = Command("SELECT DISTINCT cli FROM members WHERE team_id = $t AND cli <> '' ORDER BY cli COLLATE NOCASE;", ("$t", teamId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) clis.Add(r.GetString(0));
        return new SecretsManifest(env, connections, clis);
    }

    /// <summary>The key, label and secret flag of each field in a Connection's stored fields; the stored values are not read out.</summary>
    private static List<ManifestField> FieldsOf(string json)
    {
        var list = new List<ManifestField>();
        try
        {
            foreach (var e in JsonDocument.Parse(json).RootElement.EnumerateArray())
            {
                var key = e.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()! : "";
                if (key.Length == 0) continue;
                var label = e.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : key;
                list.Add(new ManifestField(key, label, e.TryGetProperty("secret", out var s) && s.ValueKind == JsonValueKind.True));
            }
        }
        catch (JsonException) { }
        return list;
    }
}
