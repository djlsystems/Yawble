namespace Yawble.Core.Policy;

/// <summary>The agent CLI presets by id, as stored in members.cli and shown in the UI.</summary>
public static class AgentClis
{
    public const string Claude = "claude";
    public const string Grok = "grok";
    /// <summary>The id the one Grok agent was briefly stored under: read everywhere as <see cref="Grok"/>, never written, and no custom agent may take it.</summary>
    public const string GrokUnified = "grok-unified";
    public const string Codex = "codex";
    public const string Copilot = "copilot";
    public const string Antigravity = "antigravity";
    public const string YawbleAgent = "yawble-agent";

    /// <summary>Every preset, in the order the UI lists them.</summary>
    public static IReadOnlyList<string> Ids { get; } = [Claude, Grok, Codex, Copilot, Antigravity, YawbleAgent];

    public static string Id(this AgentCli cli) => cli switch
    {
        AgentCli.Claude => Claude,
        AgentCli.Grok => Grok,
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
        GrokUnified or "grokunified" => AgentCli.Grok,
        Codex => AgentCli.Codex,
        Copilot => AgentCli.Copilot,
        Antigravity => AgentCli.Antigravity,
        YawbleAgent => AgentCli.YawbleAgent,
        _ => throw new ArgumentException($"'{id}' is not an agent CLI preset ({string.Join(", ", Ids)})"),
    };

    /// <summary>The name people know it by.</summary>
    public static string DisplayName(this AgentCli cli) => cli switch
    {
        AgentCli.Claude => "Claude Code",
        AgentCli.Grok => "Grok",
        AgentCli.Codex => "Codex",
        AgentCli.Copilot => "GitHub Copilot",
        AgentCli.Antigravity => "Antigravity",
        AgentCli.YawbleAgent => "Yawble Agent",
        _ => cli.ToString(),
    };

    /// <summary>The id as it is stored and listed: "grok-unified" (any letter case, spaces around it) and the enum name "GrokUnified" are "grok". Anything else is returned trimmed and unchanged.</summary>
    public static string Canonical(string? id)
    {
        var t = (id ?? "").Trim();
        return t.Equals(GrokUnified, StringComparison.OrdinalIgnoreCase) || t.Equals("GrokUnified", StringComparison.OrdinalIgnoreCase) ? Grok : t;
    }

    /// <summary>Whether this is the Grok agent.</summary>
    public static bool IsGrok(this AgentCli cli) => cli is AgentCli.Grok;
}
