using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Policy;

namespace Yawble.Core.Link;

/// <summary>The agent and model a policy names as the default for a computer with no choice of its own.</summary>
public sealed record PolicyDefault(string Agent, string Model);

/// <summary>
/// The computer policy as an overlay: the applied policy (<see cref="ComputerPolicyStore"/>) answers what this computer may
/// run and which settings are locked, and every enforcement point asks here instead of reading the file. The person's own
/// settings are never rewritten; with no policy, a detached computer or an unmanaged key, every answer is "free".
/// <c>agents.allowed</c> is <c>{ "&lt;agentId&gt;": ["&lt;model&gt;", ...] | ["*"] }</c>: an agent that is not a key is not allowed,
/// a named list is exact (ordinal), and <c>["*"]</c> is every model. A value that cannot be read allows nothing (it never
/// loosens).
/// </summary>
public sealed class PolicyView(ComputerPolicyStore store)
{
    public const string AllowedKey = "agents.allowed";
    public const string DefaultKey = "agents.default";
    public const string RequireLatestKey = "desktop.requireLatest";
    public const string SignedCallsKey = "desktop.signedCalls";
    public const string AllModels = "*";

    /// <summary>The keys this version of Yawble enforces itself (besides the agent.* ones it passes to Yawble Agent).</summary>
    public static IReadOnlyList<string> DesktopKeys { get; } = [AllowedKey, DefaultKey, RequireLatestKey, SignedCallsKey];

    private JsonObject? Settings => store.Current is { Managed: true } p ? p.Settings : null;

    /// <summary>Whether a managed policy is applied.</summary>
    public bool Managed => Settings is not null;

    public int? Version => store.Current?.Version;

    /// <summary>The org's name as the person knows it; null when no policy is applied.</summary>
    public string? Org => store.Current?.ShownOrg;

    /// <summary>Whether the applied policy manages <paramref name="key"/>.</summary>
    public bool ManagedBy(string key) => Settings?.ContainsKey(key) == true;

    /// <summary>The org that manages <paramref name="key"/> (for "Set by"); null when the key is not managed.</summary>
    public string? ManagedByOrg(string key) => ManagedBy(key) ? Org : null;

    /// <summary>
    /// The allowed agents and their models (null: every model); null when <c>agents.allowed</c> is not managed.
    /// A model list that is not a list of names is an agent with no model allowed.
    /// </summary>
    private Dictionary<string, HashSet<string>?>? Allowed()
    {
        if (Settings is not { } s || !s.ContainsKey(AllowedKey)) return null;
        var result = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        if (s[AllowedKey] is not JsonObject agents) return result;
        // The old name of the one Grok agent is another key for "grok": when both are keys, the "grok-unified" list is the one used.
        var viaOldName = false;
        foreach (var (agent, models) in agents)
        {
            var key = AgentClis.Canonical(agent);
            var old = key == AgentClis.Grok && !agent.Trim().Equals(AgentClis.Grok, StringComparison.Ordinal);
            if (key == AgentClis.Grok && viaOldName && !old) continue;
            if (old) viaOldName = true;
            if (models is not JsonArray list) { result[key] = []; continue; }
            var names = list.Select(n => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : null).Where(t => t is not null).Select(t => t!).ToList();
            result[key] = names.Contains(AllModels, StringComparer.Ordinal) ? null : [.. names];
        }
        return result;
    }

    public bool IsAgentAllowed(AgentCli agent) => IsAgentAllowed(agent.Id());

    public bool IsAgentAllowed(string agentId) => Allowed() is not { } a || a.ContainsKey(AgentClis.Canonical(agentId));

    /// <summary>Whether a run of <paramref name="agentId"/> on <paramref name="model"/> may start. An empty model (the CLI picks) counts only when every model is allowed.</summary>
    public bool IsModelAllowed(string agentId, string? model)
    {
        if (Allowed() is not { } a) return true;
        if (!a.TryGetValue(AgentClis.Canonical(agentId), out var models)) return false;
        if (models is null) return true;
        return !string.IsNullOrWhiteSpace(model) && models.Contains(model.Trim());
    }

    public bool IsModelAllowed(AgentCli agent, string? model) => IsModelAllowed(agent.Id(), model);

    /// <summary>The policy's default agent and model; null when not managed or not readable.</summary>
    public PolicyDefault? Default()
    {
        if (Settings?[DefaultKey] is not JsonObject d) return null;
        var agent = Text(d["agent"]);
        var model = Text(d["model"]);
        if (agent is not { Length: > 0 } || model is not { Length: > 0 } || !AgentModels.IsValidModel(model)) return null;
        return new PolicyDefault(AgentClis.Canonical(agent), model);
    }

    /// <summary>The policy's default model for <paramref name="agent"/>: only when the default is for that agent and allowed.</summary>
    public string? DefaultModelFor(AgentCli agent) =>
        Default() is { } d && d.Agent == agent.Id() && IsModelAllowed(d.Agent, d.Model) ? d.Model : null;

    /// <summary>"off", "warn" or "required" when the policy manages the signed-calls mode; null otherwise (the computer's own).</summary>
    public string? SigningMode() =>
        Settings?[SignedCallsKey] is JsonValue v && v.TryGetValue<string>(out var m) && m is "off" or "warn" or "required" ? m : null;

    /// <summary>The grace in days when <c>desktop.requireLatest</c> is managed (1 to 30); null otherwise.</summary>
    public int? GraceDays() =>
        Settings?[RequireLatestKey] is JsonObject o && o["graceDays"] is JsonValue v && v.TryGetValue<int>(out var d) && d is >= 1 and <= 30 ? d : null;

    /// <summary>What a person is told when a choice is refused: "Acme does not allow codex / gpt-5 here. Choose an allowed one."</summary>
    public string Refusal(string agentId, string? model)
    {
        var what = string.IsNullOrWhiteSpace(model) ? agentId : $"{agentId} / {model.Trim()}";
        return $"{Org ?? "Your organization"} does not allow {what} here. Choose an allowed one.";
    }

    /// <summary>The reason shown on a disallowed picker item ("Not allowed by Acme"); null when it is allowed.</summary>
    public string? DisallowedReason(string agentId, string? model) =>
        IsAgentAllowed(agentId) && (model is null || IsModelAllowed(agentId, model)) ? null : $"Not allowed by {Org ?? "your organization"}";

    /// <summary>
    /// What the window shows of the policy (policy.view): the managed state, the allowed agents with their models (["*"]: every
    /// model), the default, the signing mode, the update requirement and whether this computer meets it. No team or member names.
    /// </summary>
    public JsonObject Describe()
    {
        var allowed = new JsonObject();
        if (Allowed() is { } a)
            foreach (var (agent, models) in a.OrderBy(k => k.Key, StringComparer.Ordinal))
                allowed[agent] = new JsonArray((models is null ? new[] { AllModels } : models.Order(StringComparer.Ordinal).ToArray()).Select(m => (JsonNode?)m).ToArray());
        var def = Default();
        var grace = GraceDays();
        var (update, due) = Updates?.Compliance() ?? (PolicyLinkMessages.Ok, null);
        return new JsonObject
        {
            ["managed"] = Managed,
            ["org"] = Org,
            ["version"] = Version,
            ["restrictsAgents"] = ManagedBy(AllowedKey),
            ["allowed"] = allowed,
            ["default"] = def is null ? null : new JsonObject { ["agent"] = def.Agent, ["model"] = def.Model },
            ["signingMode"] = SigningMode(),
            ["requireLatest"] = grace is null ? null : new JsonObject { ["graceDays"] = grace },
            // Whether what the policy names agrees with itself here: its default is one it allows.
            ["compliance"] = new JsonObject
            {
                ["defaultAllowed"] = def is null ? null : IsModelAllowed(def.Agent, def.Model),
                ["agentsLimited"] = ManagedBy(AllowedKey),
                // From the latest release and the grace, worked out here: ok, update_due or out_of_policy.
                ["update"] = update,
                ["updateDueBy"] = due?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            },
        };
    }

    /// <summary>The latest release and the update state, from the policy2 link messages; null: always ok.</summary>
    public PolicyLinkMessages? Updates { get; set; }

    /// <summary>The answer of <see cref="Describe"/> when no policy is applied (or this core has none).</summary>
    public static JsonObject DescribeUnmanaged() => new()
    {
        ["managed"] = false, ["org"] = null, ["version"] = null, ["restrictsAgents"] = false, ["allowed"] = new JsonObject(),
        ["default"] = null, ["signingMode"] = null, ["requireLatest"] = null,
        ["compliance"] = new JsonObject { ["defaultAllowed"] = null, ["agentsLimited"] = false, ["update"] = PolicyLinkMessages.Ok, ["updateDueBy"] = null },
    };

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var t) ? t.Trim() : null;
}
