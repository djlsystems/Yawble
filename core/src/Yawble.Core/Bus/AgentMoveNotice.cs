using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Yawble.Core.Bus;

/// <summary>
/// One thing the move to the one Grok agent changed, or whose agent it changed. <paramref name="Kind"/> is member, hire,
/// role, agentDefault, customAgent, chat, script or appDefault; <paramref name="Team"/> is null where there is none. The agents
/// are the stored ids or a custom agent's name (a custom agent's own entry holds its base).
/// </summary>
public sealed record AgentMoveItem(string Kind, string? Team, string? Name, string? FromAgent, string? ToAgent, string? FromModel, string? ToModel,
    IReadOnlyList<string>? RemovedArgs, bool CredentialReset);

/// <summary>
/// The one-time notice of what the move to the one Grok agent changed, kept as JSON in app_defaults
/// (<see cref="Key"/>) until the person closes it. It asks nothing of the person.
/// </summary>
public sealed record AgentMoveNotice(string Id, DateTimeOffset At, IReadOnlyList<AgentMoveItem> Items)
{
    /// <summary>The app_defaults entry the notice is kept in; closing the notice deletes it.</summary>
    public const string Key = "agents.moveNotice";

    /// <summary>What Grok needs to run here, said once above the list.</summary>
    public const string NeedsText = "Grok needs Grok 2.x on this computer and a Grok (xAI) sign-in that Yawble can use. "
        + "Settings > Agents shows what this computer has.";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>The notice as it is stored.</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>The stored notice, or null with the reason when the text is not one.</summary>
    public static AgentMoveNotice? Read(string json, out string? problem)
    {
        problem = null;
        try
        {
            var n = JsonSerializer.Deserialize<AgentMoveNotice>(json, Options);
            if (n is null || string.IsNullOrWhiteSpace(n.Id)) problem = "it has no id";
            else if (n.Items is null || n.Items.Count == 0) problem = "it lists nothing";
            else if (n.Items.Any(i => i is null || string.IsNullOrWhiteSpace(i.Kind))) problem = "an item has no kind";
            return problem is null ? n : null;
        }
        catch (JsonException e)
        {
            problem = e.Message;
            return null;
        }
    }

    /// <summary>"Grok is one agent now: 6 members and 3 settings were moved": everything that is not a member is a setting.</summary>
    [JsonIgnore]
    public string Title
    {
        get
        {
            var members = Items.Count(i => i.Kind == "member");
            var settings = Items.Count - members;
            var parts = new List<string>();
            if (members > 0) parts.Add(members == 1 ? "1 member" : $"{members} members");
            if (settings > 0) parts.Add(settings == 1 ? "1 setting" : $"{settings} settings");
            return $"Grok is one agent now: {string.Join(" and ", parts)} {(Items.Count == 1 ? "was" : "were")} moved";
        }
    }

    /// <summary>
    /// What the window shows when the notice is opened: { needs, groups: [{ team, items: [{ what, changes: [line] }] }] }.
    /// The teams come by name and what belongs to no team last (team null); inside one, the stored order stands.
    /// </summary>
    public JsonObject Details() => new()
    {
        ["needs"] = NeedsText,
        ["groups"] = new JsonArray([.. Items
            .GroupBy(i => string.IsNullOrWhiteSpace(i.Team) ? null : i.Team)
            .OrderBy(g => g.Key is null).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => (JsonNode)new JsonObject
            {
                ["team"] = g.Key,
                ["items"] = new JsonArray([.. g.Select(i => (JsonNode)new JsonObject
                {
                    ["what"] = What(i),
                    ["changes"] = new JsonArray([.. Changes(i).Select(c => (JsonNode)JsonValue.Create(c)!)]),
                })]),
            })]),
    };

    /// <summary>How many moved things <see cref="ImportLine"/> names; the import's preview listed them all.</summary>
    private const int NamedInALine = 20;

    /// <summary>What an import says it moved, in one line: the counts, each by name with what changed besides the agent, and what Grok needs here.</summary>
    public static string ImportLine(IReadOnlyList<AgentMoveItem> items)
    {
        static string One(AgentMoveItem i)
        {
            var line = What(i);
            var (from, to) = (Text(i.FromModel), Text(i.ToModel));
            if (from != to) line += $", model {from ?? "not set"} → {to ?? "not set"}";
            return i.CredentialReset ? line + ", sign-in choice reset to the default" : line;
        }
        var named = string.Join("; ", items.Take(NamedInALine).Select(One));
        var more = items.Count > NamedInALine ? $"; and {items.Count - NamedInALine} more" : "";
        return $"{new AgentMoveNotice("", default, items).Title} ({named}{more}). {NeedsText}";
    }

    private static string What(AgentMoveItem i)
    {
        var label = i.Kind switch
        {
            "member" => "Member",
            "hire" => "Hire list",
            "role" => "Role",
            "agentDefault" => "Agent default",
            "customAgent" => "Custom agent",
            "chat" => "Concierge chat",
            "script" => "Script",
            "appDefault" => "App default",
            _ => "Setting",
        };
        return string.IsNullOrWhiteSpace(i.Name) ? label : $"{label}: {i.Name}";
    }

    private static IEnumerable<string> Changes(AgentMoveItem i)
    {
        var agent = i.Kind == "customAgent" ? "Based on" : "Agent";
        var (from, to) = (AgentBefore(i.FromAgent), AgentAfter(i.ToAgent));
        if (from is not null || to is not null) yield return $"{agent}: {BeforeAfter(from, to)}";
        var (fromModel, toModel) = (Text(i.FromModel), Text(i.ToModel));
        if (fromModel is not null || toModel is not null) yield return $"Model: {BeforeAfter(fromModel, toModel, "the agent's default")}";
        else if (i.Kind is "member" or "hire" or "role" or "script" or "customAgent") yield return "Model: the agent's default";
        if (i.RemovedArgs is { Count: > 0 } args) yield return $"Arguments taken out: {string.Join(" ", args)}";
        if (i.CredentialReset) yield return "Sign-in choice: reset to the default";
    }

    /// <summary>"a → b", or "a (not changed)" when they are the same; a side that is not set reads as <paramref name="unset"/>.</summary>
    private static string BeforeAfter(string? from, string? to, string unset = "not set") =>
        from == to ? $"{from} (not changed)" : $"{from ?? unset} → {to ?? unset}";

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The agent before the move: either Grok by what it ran, a custom agent by its name.</summary>
    private static string? AgentBefore(string? stored) => Text(stored) switch
    {
        null => null,
        var s when s.Equals("grok", StringComparison.OrdinalIgnoreCase) => "Grok (1.0.x)",
        var s when s.Equals("grok-unified", StringComparison.OrdinalIgnoreCase) || s.Equals("GrokUnified", StringComparison.OrdinalIgnoreCase) => "Grok (unified)",
        var s => s,
    };

    private static string? AgentAfter(string? stored) =>
        Text(stored) is { } s && s.Equals("grok", StringComparison.OrdinalIgnoreCase) ? "Grok (2.x)" : Text(stored);
}
