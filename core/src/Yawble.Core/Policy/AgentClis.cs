namespace Yawble.Core.Policy;

/// <summary>The agent CLI presets by id, as stored in members.cli and shown in the UI.</summary>
public static class AgentClis
{
    public const string Claude = "claude";
    public const string Grok = "grok";
    public const string GrokUnified = "grok-unified";
    public const string Codex = "codex";
    public const string Copilot = "copilot";
    public const string Antigravity = "antigravity";
    public const string YawbleAgent = "yawble-agent";

    /// <summary>Every preset, in the order the UI lists them.</summary>
    public static IReadOnlyList<string> Ids { get; } = [Claude, Grok, GrokUnified, Codex, Copilot, Antigravity, YawbleAgent];

    /// <summary>
    /// The one switch: the agents Yawble does not offer. They are known everywhere (<see cref="Ids"/>, <see cref="Parse"/>,
    /// what is stored and what runs) but left out of what a person is offered to choose. Empty it and they are offered again.
    /// </summary>
    public static IReadOnlyList<string> NotOffered { get; } = [GrokUnified];

    /// <summary>The same words on every system, wherever a not-offered agent is named to a person.</summary>
    public const string NotOfferedNotice = "Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.";

    /// <summary>The agent a person is sent to from a not-offered one.</summary>
    public const string SwitchTo = Grok;

    public static bool IsOffered(string id) => !NotOffered.Contains((id ?? "").Trim().ToLowerInvariant(), StringComparer.Ordinal);

    public static bool IsOffered(this AgentCli cli) => IsOffered(cli.Id());

    /// <summary>Whether <paramref name="id"/> is a built-in agent that is not offered (a custom agent's name is not).</summary>
    public static bool IsNotOfferedBuiltIn(string? id) => NotOffered.Contains((id ?? "").Trim().ToLowerInvariant(), StringComparer.Ordinal);

    /// <summary>
    /// Who uses an agent that is not offered, then the notice: "Ada uses Grok (unified). Yawble does not offer ...", or for a
    /// custom agent based on it (<paramref name="custom"/>, its name) "Ada uses My Grok, which is based on Grok (unified). ...".
    /// With no names, "Members of this team". Shown by an import's dependency check and the Ready checklist, on every system.
    /// </summary>
    public static string NotOfferedUse(string id, IReadOnlyCollection<string> members, string? custom = null)
    {
        var name = Parse(id).DisplayName();
        var who = members.Count == 0 ? "Members of this team" : string.Join(", ", members);
        var what = custom is null ? name : $"{custom}, which is based on {name}";
        return $"{who} {(members.Count == 1 ? "uses" : "use")} {what}. {NotOfferedNotice}";
    }

    /// <summary>What a person does about a not-offered agent in use, in the Ready checklist's "fix" words.</summary>
    public static string NotOfferedFix => $"switch to {Parse(SwitchTo).DisplayName()}";

    /// <summary>Every preset that is offered, in the order of <see cref="Ids"/>.</summary>
    public static IReadOnlyList<string> OfferedIds => [.. Ids.Where(IsOffered)];

    public static string Id(this AgentCli cli) => cli switch
    {
        AgentCli.Claude => Claude,
        AgentCli.Grok => Grok,
        AgentCli.GrokUnified => GrokUnified,
        AgentCli.Codex => Codex,
        AgentCli.Copilot => Copilot,
        AgentCli.Antigravity => Antigravity,
        AgentCli.YawbleAgent => YawbleAgent,
        _ => throw new ArgumentOutOfRangeException(nameof(cli)),
    };

    /// <summary>The preset for a stored id. Throws for an unknown one (never silently another CLI).</summary>
    public static AgentCli Parse(string id) => (id ?? "").Trim().ToLowerInvariant() switch
    {
        Claude => AgentCli.Claude,
        Grok => AgentCli.Grok,
        GrokUnified => AgentCli.GrokUnified,
        Codex => AgentCli.Codex,
        Copilot => AgentCli.Copilot,
        Antigravity => AgentCli.Antigravity,
        YawbleAgent => AgentCli.YawbleAgent,
        _ => throw new ArgumentException($"'{id}' is not an agent CLI preset ({string.Join(", ", OfferedIds)})"),
    };

    /// <summary>The name people know it by.</summary>
    public static string DisplayName(this AgentCli cli) => cli switch
    {
        AgentCli.Claude => "Claude Code",
        AgentCli.Grok => "Grok Build (xAI)",
        AgentCli.GrokUnified => "Grok (unified)",
        AgentCli.Codex => "Codex",
        AgentCli.Copilot => "GitHub Copilot",
        AgentCli.Antigravity => "Antigravity",
        AgentCli.YawbleAgent => "Yawble Agent",
        _ => cli.ToString(),
    };

    /// <summary>Either Grok agent: both run xAI's grok with the same output, sign-in file and gateway host.</summary>
    public static bool IsGrok(this AgentCli cli) => cli is AgentCli.Grok or AgentCli.GrokUnified;
}
