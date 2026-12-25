using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>
/// Whether this computer has the agent programs an arriving team needs, and is signed in to them, for the person who decides about a move: states and a
/// number only. No program, member, path, account or fix is named; those are in the dependency check of the running move.
/// </summary>
/// <param name="Agent"><see cref="Ready"/>, <see cref="Missing"/> or "unknown".</param>
/// <param name="Count">How many members need a program that is missing or not offered here, each once; null when that is not known.</param>
/// <param name="SignIn">The sign-ins of the programs that are here; "unknown" when none of those needed is.</param>
internal sealed record ArrivalAgents(string Agent, int? Count, string SignIn)
{
    public const string Ready = "ready", Missing = "missing";

    /// <summary>Nothing was looked at, or it took too long.</summary>
    public static readonly ArrivalAgents Unknown = new("unknown", null, "unknown");

    /// <summary>The move's own check (<see cref="TeamDependencyCheck.Run"/>), asked of each agent program by itself; no other need and no model is looked at.</summary>
    public static ArrivalAgents Check(TeamNeeds needs, IDependencyProbe probe)
    {
        var without = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool here = false, signedOut = false;
        foreach (var program in TeamDependencyCheck.AgentsToCheck(needs, probe))
        {
            var missing = TeamDependencyCheck.Run(new TeamNeeds { Agents = [.. program] }, probe, modelKnown: (_, _) => true).Missing;
            if (missing.Any(m => m.Kind == TeamDependencyCheck.Cli)) without.UnionWith(program.Select(a => a.Member));
            else
            {
                here = true;
                signedOut |= missing.Any(m => m.Kind == TeamDependencyCheck.SignIn);
            }
        }
        return new ArrivalAgents(without.Count > 0 ? Missing : Ready, without.Count, !here ? "unknown" : signedOut ? Missing : Ready);
    }

    public JsonObject AgentJson()
    {
        var json = new JsonObject { ["state"] = Agent };
        if (Count is { } count) json["count"] = count;
        return json;
    }

    public JsonObject SignInJson() => new() { ["state"] = SignIn };
}
