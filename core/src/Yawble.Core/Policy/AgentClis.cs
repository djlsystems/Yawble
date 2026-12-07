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
        _ => throw new ArgumentException($"'{id}' is not an agent CLI preset ({string.Join(", ", Ids)})"),
    };

    /// <summary>The name people know it by.</summary>
    public static string DisplayName(this AgentCli cli) => cli switch
    {
        AgentCli.Claude => "Claude Code",
        AgentCli.Grok => "Grok",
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
