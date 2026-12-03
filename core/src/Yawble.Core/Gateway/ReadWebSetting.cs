using System.Text.Json;
using Yawble.Core.Storage;

namespace Yawble.Core.Gateway;

/// <summary>
/// A team's "Read the web" setting as a run's gateway reads it: on or off, and the hosts the person made plain tunnels
/// (passthrough: a client that pins its certificates cannot read through the interception).
/// </summary>
public sealed record ReadWebTeamSetting(bool On, IReadOnlyList<string> Passthrough)
{
    public static readonly ReadWebTeamSetting Off = new(false, []);
}

/// <summary>Where the launcher's gateway factory reads a team's setting (by team name).</summary>
public interface IReadWebSettings
{
    ReadWebTeamSetting For(string team);
}

/// <summary>
/// teams.read_web and teams.read_web_passthrough (0081). Read and write only: the RPC and the screen that change it
/// (and audit the change) build on this. A passthrough host is kept as a lower-case host name; a name the network
/// asks would not ask about (an IP address, a private or app host, a trailing dot) is refused.
/// </summary>
public sealed class ReadWebSetting(string connectionString) : IReadWebSettings
{
    /// <summary>At most this many passthrough hosts per team.</summary>
    public const int MaxPassthrough = 200;

    public ReadWebTeamSetting For(string team)
    {
        using var c = Db.Open(connectionString);
        using var cmd = c.Command("SELECT read_web, read_web_passthrough FROM teams WHERE name = $t COLLATE NOCASE;", ("$t", team));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return ReadWebTeamSetting.Off;
        return new ReadWebTeamSetting(r.GetInt64(0) != 0, ParseHosts(r.GetString(1)));
    }

    public ReadWebTeamSetting ForTeam(long teamId)
    {
        using var c = Db.Open(connectionString);
        using var cmd = c.Command("SELECT read_web, read_web_passthrough FROM teams WHERE id = $id;", ("$id", teamId));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return ReadWebTeamSetting.Off;
        return new ReadWebTeamSetting(r.GetInt64(0) != 0, ParseHosts(r.GetString(1)));
    }

    /// <summary>Turns the team's setting on or off; false when there is no such team.</summary>
    public bool SetOn(long teamId, bool on)
    {
        using var c = Db.Open(connectionString);
        return c.Exec("UPDATE teams SET read_web = $v WHERE id = $id;", ("$v", on ? 1 : 0), ("$id", teamId)) == 1;
    }

    /// <summary>Replaces the team's passthrough hosts. Throws <see cref="ArgumentException"/> naming each refused host.</summary>
    public bool SetPassthrough(long teamId, IEnumerable<string> hosts)
    {
        var list = new List<string>();
        var problems = new List<string>();
        foreach (var raw in hosts)
        {
            if (PassthroughProblem(raw) is { } p) { problems.Add(p); continue; }
            var h = Integrations.NetworkAskFilter.Normalize(raw);
            if (!list.Contains(h, StringComparer.Ordinal)) list.Add(h);
        }
        if (list.Count > MaxPassthrough) problems.Add($"at most {MaxPassthrough} passthrough hosts");
        if (problems.Count > 0) throw new ArgumentException(string.Join("; ", problems));
        using var c = Db.Open(connectionString);
        return c.Exec("UPDATE teams SET read_web_passthrough = $v WHERE id = $id;", ("$v", JsonSerializer.Serialize(list)), ("$id", teamId)) == 1;
    }

    /// <summary>Why a host cannot be a passthrough host (null when it can): the same names the network asks refuse.</summary>
    public static string? PassthroughProblem(string host) => Integrations.NetworkAskFilter.Problem(host);

    internal static IReadOnlyList<string> ParseHosts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? [])
                .Where(h => h is not null && PassthroughProblem(h) is null)
                .Select(Integrations.NetworkAskFilter.Normalize).Distinct(StringComparer.Ordinal).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
