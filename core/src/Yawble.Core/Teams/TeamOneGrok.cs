using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>
/// A team that arrives from before the move to the one Grok agent: its "grok" is the 1.0.x agent and it can still name
/// "grok-unified", so its agents go through the same move as this computer's own settings did (<see cref="GrokMove"/>).
/// </summary>
internal static class TeamOneGrok
{
    /// <summary>
    /// Whether the package was made before the move: its manifest's list of schema steps lacks the move's, or there is no such
    /// list. The one place that decides it for a file.
    /// </summary>
    public static bool MadeBefore(JsonObject manifest) =>
        !(manifest["schema"] is JsonObject schema && schema["migrations"] is JsonArray steps
          && steps.Any(n => n is JsonValue v && v.TryGetValue<string>(out var name) && name == GrokMove.Migration));

    /// <summary>
    /// The custom agents of this computer, for a package that names one. Their arguments and base were moved here already, so one
    /// based on Grok is judged like the 2.x agent: only a retired model is replaced. Null: based on another agent.
    /// </summary>
    public static IReadOnlyDictionary<string, GrokOrigin?> CustomHere(SqliteConnection c)
    {
        var here = new Dictionary<string, GrokOrigin?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, based) in c.Query("SELECT name, base_cli FROM agent_profiles WHERE custom = 1;", r => (r.GetString(0), r.GetString(1))))
            here[name.Trim()] = GrokMove.OriginOf(based) is null ? null : GrokOrigin.Unified;
        return here;
    }

    /// <summary>The needs of a team from before the move, with its members' agents and models as they will be here.</summary>
    public static TeamNeeds Moved(TeamNeeds needs, IReadOnlyDictionary<string, GrokOrigin?>? customHere) => needs with
    {
        Agents = [.. needs.Agents.Select(a =>
        {
            var to = GrokMove.Rule(a.Cli, a.Model, name => customHere?.GetValueOrDefault(name));
            return to.Origin is null ? a : a with { Cli = to.Agent ?? a.Cli, Model = to.Model };
        })],
    };

    /// <summary>What moved, with every text of the file cleaned: it is shown to the person.</summary>
    public static IReadOnlyList<AgentMoveItem> Cleaned(IReadOnlyList<AgentMoveItem> items) =>
        [.. items.Select(i => i with
        {
            Name = Clean(i.Name), FromAgent = Clean(i.FromAgent), ToAgent = Clean(i.ToAgent), FromModel = Clean(i.FromModel), ToModel = Clean(i.ToModel),
        })];

    /// <summary>A text of the file without anything that looks like a secret.</summary>
    public static string? Clean(string? text) => text is null ? null : TeamLinkClean.Text(text, new HashSet<string>(StringComparer.Ordinal), "label");

    /// <summary>
    /// The tables the move reads, with only the columns it uses: the preview loads the package's rows into them in memory and
    /// runs the move itself there, so it lists exactly what the import will do without making a whole database.
    /// </summary>
    public const string PreviewTables = """
        CREATE TABLE teams (id INTEGER PRIMARY KEY, name);
        CREATE TABLE members (id INTEGER PRIMARY KEY, team_id, name, role, kind DEFAULT 'agent', cli);
        CREATE TABLE member_settings (member_id INTEGER PRIMARY KEY, model DEFAULT '', credential DEFAULT 'default', updated_at);
        CREATE TABLE team_hire_list (team_id, position, role, agent, model);
        CREATE TABLE concierge_conversations (id, title, cli, team_id, created_at);
        CREATE TABLE scripts (id INTEGER PRIMARY KEY, key, name, code_agent, code_model);
        CREATE TABLE roles (id INTEGER PRIMARY KEY, name, agent, model, updated_at);
        CREATE TABLE agent_defaults (cli, default_model, updated_at);
        CREATE TABLE agent_profiles (id INTEGER PRIMARY KEY, name, base_cli, custom, default_model, args_before, args_after, removed_args, updated_at);
        CREATE TABLE app_defaults (key PRIMARY KEY, value, updated_at);
        CREATE TABLE team_ready_items (team_id, kind, name, subject, fails, fix, created_at, link_entry);
        """;
}
