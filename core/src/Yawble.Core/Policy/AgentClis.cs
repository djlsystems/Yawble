namespace Yawble.Core.Policy;

/// <summary>A built-in agent Yawble knows but does not offer, and what a person is told about it.</summary>
/// <param name="Cli">Its id.</param>
/// <param name="Notice">The same words on every system, wherever it is named to a person.</param>
/// <param name="Fix">What a person does about it when it is in use, in the Ready checklist's "fix" words.</param>
/// <param name="SwitchTo">The id of the agent a person is sent to.</param>
/// <param name="ChooseAgent">The person chooses any other agent: no one agent stands in for it, and <paramref name="SwitchTo"/> is only filled for a window that does not know this.</param>
/// <param name="StillRuns">Where it is already set it goes on running. False: no run of any kind starts on it, and nothing looks for it on this computer.</param>
public sealed record NotOfferedAgent(string Cli, string Notice, string Fix, string SwitchTo, bool ChooseAgent, bool StillRuns);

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
    /// what is stored) but left out of what a person is offered to choose; whether one still runs where it is set is its
    /// row's <see cref="NotOfferedAgent.StillRuns"/>. Empty it and they are offered again.
    /// </summary>
    public static IReadOnlyList<NotOfferedAgent> NotOfferedAgents { get; } =
    [
        new(GrokUnified, GrokUnifiedNotice, "switch to Grok Build (xAI)", Grok, ChooseAgent: false, StillRuns: true),
        new(Antigravity, "Yawble does not support Antigravity.", "choose another agent", Claude, ChooseAgent: true, StillRuns: false),
    ];

    /// <summary>
    /// Why nothing runs on a CLI, by its id: its notice, for one that is not offered and does not run where it is set
    /// either. Null for every CLI that runs. A final answer: only choosing another agent changes it.
    /// </summary>
    public static string? RunRefusal(string? id) =>
        NotOfferedAgents.FirstOrDefault(a => !a.StillRuns && string.Equals(a.Cli, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase))?.Notice;

    /// <summary><see cref="RunRefusal(string?)"/> for a CLI.</summary>
    public static string? RunRefusal(this AgentCli cli) => RunRefusal(cli.Id());

    /// <summary>Whether a run ended because its agent does not run (<see cref="RunRefusal(string?)"/>): its reason is that agent's notice.</summary>
    public static bool IsRunRefusal(string? failureClass, string? reason) =>
        failureClass == Bus.FailureClasses.StartFailed && NotOfferedAgents.Any(a => !a.StillRuns && a.Notice == reason);

    /// <summary>The ids of <see cref="NotOfferedAgents"/>.</summary>
    public static IReadOnlyList<string> NotOffered { get; } = [.. NotOfferedAgents.Select(a => a.Cli)];

    /// <summary>Grok (unified)'s notice (<see cref="NotOfferedAgent.Notice"/>).</summary>
    public const string GrokUnifiedNotice = "Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.";

    /// <summary>The words for a CLI that is not offered, by its id (a custom agent's is its base's). Throws for one that is offered.</summary>
    public static NotOfferedAgent NotOfferedWords(string id) =>
        NotOfferedAgents.FirstOrDefault(a => string.Equals(a.Cli, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"'{id}' is not an agent Yawble leaves out");

    public static bool IsOffered(string id) => !NotOffered.Contains((id ?? "").Trim().ToLowerInvariant(), StringComparer.Ordinal);

    public static bool IsOffered(this AgentCli cli) => IsOffered(cli.Id());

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
        return $"{who} {(members.Count == 1 ? "uses" : "use")} {what}. {NotOfferedWords(id).Notice}";
    }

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
