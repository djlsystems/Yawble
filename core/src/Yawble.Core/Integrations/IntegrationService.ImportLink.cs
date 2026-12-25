using System.Text.Json.Nodes;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>
/// Linking an integration to a team that an import brought here: the same team link and the same checks as linking it by hand
/// (integrations.enable, mcpEnable, apiEnable, emailEnable), except that a CLI must already have its row and nothing is detected,
/// started or called.
/// </summary>
public sealed partial class IntegrationService
{
    /// <summary>
    /// Links the CLI, MCP server, API, website or email integration with row <paramref name="id"/> to the team. Refuses (ArgumentException)
    /// when it is gone, is not of that sort or the team is gone. Answers the call a person would have made, for the audit.
    /// </summary>
    public (string Method, JsonObject Params) LinkFromImport(string type, long id, long teamId)
    {
        var (call, table, extra) = LinkTarget(type);
        var name = NameOfLinkTarget(table, extra, id);
        if (name is null) throw new ArgumentException($"the {type} you chose is not on this computer any more");
        if (Scalar("SELECT count(*) FROM teams WHERE id = $t;", ("$t", teamId)) == 0) throw new ArgumentException($"no team {teamId}");
        var parameters = new JsonObject { ["name"] = name, ["teamId"] = teamId, ["on"] = true };
        switch (type)
        {
            case "cli":
                Exec("INSERT OR IGNORE INTO integration_teams (integration_id, team_id) VALUES ($i, $t);", ("$i", id), ("$t", teamId));
                return (call, parameters);
            case "mcp": McpEnable(name, null, teamId, true); return (call, parameters);
            case "email": EnableEmailIntegration(name, null, teamId, true); return (call, parameters);
            default: ApiEnable(name, null, teamId, true); return (call, parameters);
        }
    }

    /// <summary>
    /// The call a person would have made to link this integration (for the audit entry of a link that was refused too): its method and the
    /// parameters, with the name when the row is still here, else its number.
    /// </summary>
    public (string Method, JsonObject Params) LinkCallOf(string type, long id, long teamId)
    {
        var (call, table, extra) = LinkTarget(type);
        var parameters = new JsonObject { ["teamId"] = teamId, ["on"] = true };
        if (NameOfLinkTarget(table, extra, id) is { } name) parameters["name"] = name; else parameters["id"] = id;
        return (call, parameters);
    }

    /// <summary>
    /// Adds the "allow" pattern of an entry to the CLI, MCP server, API or website with row <paramref name="id"/>, for the team only, as the
    /// person adds one by hand: a CLI's by integrations.saveRule, an MCP server's by integrations.mcpSaveRule (both after
    /// <see cref="CliRules.Problem(string, string?)"/>), an API's or website's as the checklist saves it (integrations.saveChecklist: the
    /// pattern must be one of its operations, the team must be offered it, a credential row is refused). Creates nothing but the rule; a refusal
    /// is an ArgumentException with the reason. Answers the call, for the audit entry. <paramref name="byMove"/>: a team move writes it, so a CLI's
    /// ask or deny is marked and holds against a commit rule for all teams.
    /// </summary>
    public (string Method, JsonObject Params) RuleFromImport(string type, long id, long teamId, string pattern, string decision = Decisions.Allow, bool byMove = false)
    {
        var call = RuleCallOf(type, id, teamId, pattern, decision);
        if (call.Params["name"] is null) throw new ArgumentException($"the {type} is not on this computer any more");
        var name = call.Params["name"]!.GetValue<string>();
        if (Scalar("SELECT count(*) FROM teams WHERE id = $t;", ("$t", teamId)) == 0) throw new ArgumentException($"no team {teamId}");
        switch (type)
        {
            case "cli": SaveRule(name, teamId, pattern, decision, byMove); break;
            case "mcp": McpSaveRule(name, teamId, pattern, decision); break;
            default:
                Discover.CheckApiTeamOffered(name, teamId);
                Discover.SaveApiChoices(name, teamId, [new RowChoice(pattern, RowStates.FromDecision(decision))]);
                break;
        }
        return call;
    }

    /// <summary>
    /// The call a person would have made to add this rule (for the audit entry of a rule that was refused too). <paramref name="decision"/> is allow,
    /// ask or deny; allow when left out.
    /// </summary>
    public (string Method, JsonObject Params) RuleCallOf(string type, long id, long teamId, string pattern, string decision = Decisions.Allow)
    {
        var (_, table, extra) = LinkTarget(type);
        var parameters = new JsonObject { ["teamId"] = teamId };
        if (NameOfLinkTarget(table, extra, id) is { } name) parameters["name"] = name; else parameters["id"] = id;
        switch (type)
        {
            case "cli":
            case "mcp":
                parameters["pattern"] = pattern;
                parameters["decision"] = decision;
                return (type == "cli" ? "integrations.saveRule" : "integrations.mcpSaveRule", parameters);
            case "api":
            case "website":
                parameters["kind"] = "api";
                parameters["choices"] = new JsonArray(new JsonObject { ["path"] = pattern, ["state"] = RowStates.FromDecision(decision) });
                return ("integrations.saveChecklist", parameters);
            default:
                throw new ArgumentException($"a {type} has no rules");
        }
    }

    /// <summary>
    /// The checks <see cref="RuleFromImport"/> makes, and nothing written: why this rule would be refused for the entry with row <paramref name="id"/>,
    /// or null. A CLI's and an MCP server's pattern passes the checks of a save by hand; an API's or website's must be one of its actions here and not
    /// a sign-in action.
    /// </summary>
    public string? RuleProblem(string type, long id, string pattern, string decision)
    {
        if (!Decisions.All.Contains(decision)) return "decision is allow, ask or deny";
        var (_, table, extra) = LinkTarget(type);
        if (NameOfLinkTarget(table, extra, id) is not { } name) return $"the {type} is not on this computer any more";
        return type switch
        {
            "cli" => CliRules.Problem(pattern, decision),
            "mcp" => CliRules.Problem(pattern),
            "api" or "website" => Discover.ApiRuleProblem(name, pattern),
            _ => $"a {type} has no rules",
        };
    }

    /// <summary>The rows for every team (no team) that the CLI, MCP server, API or website with row <paramref name="id"/> has here: pattern and decision.</summary>
    public IReadOnlyList<(string Pattern, string Decision)> AllTeamsRules(string type, long id)
    {
        var (table, column) = type switch
        {
            "cli" => ("integration_rules", "integration_id"),
            "mcp" => ("mcp_rules", "server_id"),
            "api" or "website" => ("api_rules", "api_id"),
            _ => throw new ArgumentException($"a {type} has no rules"),
        };
        using var c = Open();
        return c.Query($"SELECT pattern, decision FROM {table} WHERE {column} = $i AND team_id IS NULL ORDER BY id;", r => (r.GetString(0), r.GetString(1)), ("$i", id));
    }

    /// <summary>The checks of a send policy as <see cref="SetSendPolicy"/> makes them, and nothing written; the reason it would be refused, or null.</summary>
    public string? SendPolicyProblem(string name, long teamId, JsonObject? policy)
    {
        try { CheckSendPolicy(name, teamId, policy); return null; }
        catch (ArgumentException e) { return e.Message; }
    }

    // ---- the checks of a save by hand, for an entry a move creates (nothing is saved, started or called)

    /// <summary>An API's or website's address as a save by hand takes it: an absolute http or https address with a host.</summary>
    internal static bool IsWebAddress(string? text) => HttpUrl(text) is not null;

    /// <summary>An MCP server's address as a save by hand takes it (https, or http to this computer; no user-info); throws ArgumentException with the reason.</summary>
    internal static string CheckMcpAddress(string? text) => CleanMcpUrl(text);

    /// <summary>An MCP server's name as a save by hand takes it (the same rule as a command name); throws ArgumentException with the reason.</summary>
    internal static string CheckMcpName(string? name) => CheckName(name ?? "");

    /// <summary>A CLI's name as adding it by hand takes it (<see cref="AddableEntry"/>'s check); throws ArgumentException with the reason.</summary>
    internal static string CheckCliName(string? name) => DiscoverService.CheckAddable(name ?? "");

    /// <summary>An MCP server's sign-in type as a save by hand takes it; throws ArgumentException with the reason.</summary>
    internal static (string Type, string? Header) CheckMcpAuth(string? type, string? header)
    {
        var a = CleanMcpAuth(new JsonObject { ["type"] = type ?? "none", ["header"] = header });
        return (a.Type, a.Header);
    }

    /// <summary>An MCP server's environment as its row keeps it: a secret has no value.</summary>
    internal static string McpEnvText(IEnumerable<(string Name, string? Value, bool Secret)> env) =>
        McpEnvJson(env.Select(e => new McpEnvVar(e.Name, e.Value, e.Secret))).ToJsonString();

    /// <summary>An MCP server's sign-in as its row keeps it.</summary>
    internal static string McpAuthText(string type, string? header) => McpAuthJson(new McpAuth(type, header)).ToJsonString();

    /// <summary>Whether a name is an environment variable name, as a save by hand takes it.</summary>
    internal static bool IsEnvName(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$");

    private static (string Call, string Table, string Extra) LinkTarget(string type) => type switch
    {
        "cli" => ("integrations.enable", "integrations", ""),
        "mcp" => ("integrations.mcpEnable", "mcp_servers", ""),
        "api" => ("integrations.apiEnable", "apis", " AND kind = 'http'"),
        "website" => ("integrations.apiEnable", "apis", " AND kind = 'website'"),
        "email" => ("integrations.emailEnable", "email_integrations", ""),
        _ => throw new ArgumentException($"'{type}' cannot be linked here"),
    };

    private string? NameOfLinkTarget(string table, string extra, long id)
    {
        using var c = Open();
        return c.Query($"SELECT name FROM {table} WHERE id = $i{extra};", r => r.GetString(0), ("$i", id)).FirstOrDefault();
    }
}
