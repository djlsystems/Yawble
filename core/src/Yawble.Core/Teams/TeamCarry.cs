using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;

namespace Yawble.Core.Teams;

/// <summary>
/// A host program's approval as a package carries it: the entry's settings the approval goes with (runs at once, the cap
/// per deliverable, the inputs, the passed runs it reuses), who approved it and when, and the pin of what it approved
/// (<see cref="CarriedPin"/>). Null pin: the program had no "Always allow" that still covered what would run.
/// </summary>
public sealed record CarriedProgramApproval(string Name, int RunsAtOnce, int? MaxRunsPerDeliverable, IReadOnlyList<string> Inputs,
    IReadOnlyList<string> ReusePassedOf, string? ApprovedBy, string? Via, string? ApprovedAt, CarriedPin? Pin)
{
    /// <summary>Whether the program goes with an "Always allow" (its pin).</summary>
    public bool AlwaysAllow => Pin is not null;
}

/// <summary>An allow rule of an integration action: the kind (<see cref="TeamCarry.Kinds"/>), the integration's name here and there, and the pattern.</summary>
public sealed record CarriedActionAllow(string Kind, string Name, string Pattern);

/// <summary>A host the team's members may reach, and who allowed it.</summary>
public sealed record CarriedNetworkAllow(string Host, string AddedBy);

/// <summary>A folder the team's members may use: its binding (the name it is bound by) and the access, read or readwrite.</summary>
public sealed record CarriedFolderAllow(string Binding, string Access);

/// <summary>
/// The approvals a team package carries, written into the manifest as <c>approvals</c>: <c>programs</c>, <c>actions</c>
/// (integration, MCP and API action allows), <c>network</c> and <c>folders</c>.
/// </summary>
public sealed record CarriedApprovals(
    IReadOnlyList<CarriedProgramApproval> Programs,
    IReadOnlyList<CarriedActionAllow> Actions,
    IReadOnlyList<CarriedNetworkAllow> Network,
    IReadOnlyList<CarriedFolderAllow> Folders)
{
    public static CarriedApprovals None { get; } = new([], [], [], []);

    public JsonObject ToJson() => new()
    {
        ["programs"] = new JsonArray([.. Programs.Select(p => (JsonNode)new JsonObject
        {
            ["name"] = p.Name,
            ["alwaysAllow"] = p.AlwaysAllow,
            ["runsAtOnce"] = p.RunsAtOnce,
            ["maxRunsPerDeliverable"] = p.MaxRunsPerDeliverable,
            ["inputs"] = Strings(p.Inputs),
            ["reusePassedOf"] = Strings(p.ReusePassedOf),
            ["approvedBy"] = p.ApprovedBy,
            ["via"] = p.Via,
            ["approvedAt"] = p.ApprovedAt,
            ["pin"] = p.Pin is null ? null : JsonNode.Parse(p.Pin.ToJson()),
        })]),
        ["actions"] = new JsonArray([.. Actions.Select(a => (JsonNode)new JsonObject { ["kind"] = a.Kind, ["name"] = a.Name, ["pattern"] = a.Pattern })]),
        ["network"] = new JsonArray([.. Network.Select(n => (JsonNode)new JsonObject { ["host"] = n.Host, ["addedBy"] = n.AddedBy })]),
        ["folders"] = new JsonArray([.. Folders.Select(f => (JsonNode)new JsonObject { ["binding"] = f.Binding, ["access"] = f.Access })]),
    };

    /// <summary>The approvals of a manifest's <c>approvals</c>; null when the package is from before approvals were carried.</summary>
    public static CarriedApprovals? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        static string S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static string? N(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static IReadOnlyList<string> L(JsonNode? n) => [.. (n as JsonArray ?? []).Select(S).Where(s => s.Length > 0)];
        return new CarriedApprovals(
            [.. (o["programs"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new CarriedProgramApproval(
                S(p["name"]),
                p["runsAtOnce"] is JsonValue r && r.TryGetValue<int>(out var runs) ? runs : 1,
                p["maxRunsPerDeliverable"] is JsonValue m && m.TryGetValue<int>(out var cap) ? cap : null,
                L(p["inputs"]), L(p["reusePassedOf"]), N(p["approvedBy"]), N(p["via"]), N(p["approvedAt"]),
                PinOf(p["pin"]))).Where(p => p.Name.Length > 0)],
            [.. (o["actions"] as JsonArray ?? []).OfType<JsonObject>().Select(a => new CarriedActionAllow(S(a["kind"]), S(a["name"]), S(a["pattern"])))
                .Where(a => TeamCarry.Kinds.Contains(a.Kind) && a.Name.Length > 0 && a.Pattern.Length > 0)],
            [.. (o["network"] as JsonArray ?? []).OfType<JsonObject>().Select(n => new CarriedNetworkAllow(S(n["host"]), S(n["addedBy"]))).Where(n => n.Host.Length > 0)],
            [.. (o["folders"] as JsonArray ?? []).OfType<JsonObject>().Select(f => new CarriedFolderAllow(S(f["binding"]), S(f["access"])))
                .Where(f => f.Binding.Length > 0 && f.Access is "read" or "readwrite")]);
    }

    /// <summary>A carried pin; one that cannot be read carries no approval (the program is asked again).</summary>
    private static CarriedPin? PinOf(JsonNode? node)
    {
        if (node is not JsonObject pin) return null;
        try { return CarriedPin.Parse(pin.ToJsonString()); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or NullReferenceException or FormatException) { return null; }
    }

    private static JsonArray Strings(IEnumerable<string> list) => new([.. list.Select(s => (JsonNode?)s)]);
}

/// <summary>What restoring the carried approvals did not restore, each in the person's words.</summary>
public sealed record CarryRestore(IReadOnlyList<string> NotRestored);

/// <summary>
/// The approvals and needs a team package carries, read on the source (<see cref="Collect"/>, <see cref="Needs"/>) and
/// restored on the destination (<see cref="Restore"/>). A program's approval goes in as a carried pin, so it covers a run
/// only once the pin check finds what would run here is what was approved; a folder allow goes in only once its binding
/// is mapped to a folder here; an action allow never by name, only after the person links what it belongs to.
/// </summary>
public static class TeamCarry
{
    public const string Integration = "integration", Mcp = "mcp", Api = "api";

    /// <summary>The kinds of action allows, each with its rules table, its shared table and the rule's link column.</summary>
    public static IReadOnlyList<string> Kinds { get; } = [Integration, Mcp, Api];

    private static (string Rules, string Shared, string Link) TablesOf(string kind) => kind switch
    {
        Integration => ("integration_rules", "integrations", "integration_id"),
        Mcp => ("mcp_rules", "mcp_servers", "server_id"),
        Api => ("api_rules", "apis", "api_id"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "not an action kind"),
    };

    /// <summary>
    /// The team's approvals on this computer. <paramref name="pins"/> is the pin of each program's standing approval that
    /// still covers what would run (by the entry's name; <see cref="HostTaskService.CarriedPinAsync"/>).
    /// </summary>
    public static CarriedApprovals Collect(SqliteConnection c, long teamId, IReadOnlyDictionary<string, CarriedPin>? pins)
    {
        var programs = c.Query("""
            SELECT t.name, t.runs_at_once, t.max_runs_per_deliverable, t.inputs, t.reuse_passed_of, a.approved_by, a.via, a.approved_at
            FROM host_tasks t LEFT JOIN host_task_approvals a ON a.task_id = t.id WHERE t.team_id = $t ORDER BY t.name;
            """,
            r => (Name: r.GetString(0), Runs: r.GetInt32(1), Cap: r.IsDBNull(2) ? (int?)null : r.GetInt32(2), Inputs: Array(r.GetString(3)),
                Reuse: Array(r.GetString(4)), By: r.IsDBNull(5) ? null : r.GetString(5), Via: r.IsDBNull(6) ? null : r.GetString(6), At: r.IsDBNull(7) ? null : r.GetString(7)),
            ("$t", teamId));
        var list = programs.Select(p =>
        {
            var pin = pins is not null && pins.TryGetValue(p.Name, out var found) ? found : null;
            return new CarriedProgramApproval(p.Name, p.Runs, p.Cap, p.Inputs, p.Reuse, pin is null ? null : p.By, pin is null ? null : p.Via, pin is null ? null : p.At, pin);
        }).ToList();

        var actions = new List<CarriedActionAllow>();
        foreach (var kind in Kinds)
        {
            var (rules, shared, link) = TablesOf(kind);
            actions.AddRange(c.Query($"""
                SELECT s.name, r.pattern FROM {rules} r JOIN {shared} s ON s.id = r.{link}
                WHERE r.team_id = $t AND r.decision = 'allow' ORDER BY s.name, r.pattern;
                """, r => new CarriedActionAllow(kind, r.GetString(0), r.GetString(1)), ("$t", teamId)));
        }

        var network = c.Query("SELECT host, added_by FROM team_network_allows WHERE team_id = $t ORDER BY host;",
            r => new CarriedNetworkAllow(r.GetString(0), r.GetString(1)), ("$t", teamId));
        var folders = c.Query("SELECT path, access FROM team_folders WHERE team_id = $t ORDER BY path;",
            r => new CarriedFolderAllow(FolderBinding(r.GetString(0)), r.GetString(1)), ("$t", teamId));
        return new CarriedApprovals(list, actions, network, folders);
    }

    /// <summary>A team folder's binding name: the path itself, as the team_folder binding names it (<see cref="TeamBindings.Backfill"/>).</summary>
    public static string FolderBinding(string path) => path;

    /// <summary>
    /// What the team needs on a computer to work there (<see cref="TeamNeeds"/>): each host program (with the toolchains
    /// recorded for it), each agent member's CLI and model, the Connections the programs read secrets from, and the
    /// folders the team binds.
    /// </summary>
    public static TeamNeeds Needs(SqliteConnection c, long teamId)
    {
        var recorded = c.Query("SELECT t.name, n.needs_json FROM host_task_needs n JOIN host_tasks t ON t.id = n.task_id WHERE t.team_id = $t;",
            r => (r.GetString(0), r.GetString(1)), ("$t", teamId)).ToDictionary(x => x.Item1, x => x.Item2, StringComparer.OrdinalIgnoreCase);
        var programs = new List<TeamProgramNeed>();
        var connections = new Dictionary<string, TeamConnectionNeed>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, program, repo, folder, env) in c.Query(
                     "SELECT name, program, repo, folder, env_from_connections FROM host_tasks WHERE team_id = $t ORDER BY name;",
                     r => (r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4)), ("$t", teamId)))
        {
            var toolchains = recorded.TryGetValue(name, out var json) ? TeamProgramNeed.Parse(json).Toolchains : [];
            programs.Add(new TeamProgramNeed
            {
                Name = name, Program = program, Repo = repo.Length > 0 ? repo : null,
                Folder = folder is { Length: > 0 } ? FolderBinding(folder) : null, Toolchains = toolchains,
            });
            foreach (var binding in Bindings(env))
                if (binding.Name.Length > 0) connections.TryAdd(binding.Name, new TeamConnectionNeed { Id = binding.Id, Name = binding.Name });
        }

        var agents = c.Query("""
            SELECT m.name, m.cli, coalesce(s.model, '') FROM members m LEFT JOIN member_settings s ON s.member_id = m.id
            WHERE m.team_id = $t AND m.kind = 'agent' ORDER BY m.id;
            """, r => new TeamAgentNeed { Member = r.GetString(0), Cli = r.GetString(1), Model = r.GetString(2).Length > 0 ? r.GetString(2) : null }, ("$t", teamId));

        var folders = TeamBindings.Read(c, teamId, TeamBindings.TeamFolder)
            .Select(b => new TeamFolderNeed { Binding = b.Name, SourcePath = b.HostPath }).ToList();
        foreach (var (path, _) in c.Query("SELECT path, access FROM team_folders WHERE team_id = $t ORDER BY path;", r => (r.GetString(0), r.GetString(1)), ("$t", teamId)))
            if (!folders.Any(f => string.Equals(f.Binding, FolderBinding(path), StringComparison.Ordinal)))
                folders.Add(new TeamFolderNeed { Binding = FolderBinding(path), SourcePath = path });

        return new TeamNeeds { Programs = programs, Agents = agents, Connections = [.. connections.Values], Folders = folders };
    }

    private static IEnumerable<(string Id, string Name)> Bindings(string json)
    {
        try
        {
            return (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>()
                .Select(o => (Id: o["connectionId"]?.ToString() ?? "", Name: o["connectionName"]?.ToString() ?? ""))
                .ToList();
        }
        catch (JsonException) { return []; }
    }

    private static IReadOnlyList<string> Array(string json)
    {
        try { return JsonSerializer.Deserialize<string[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>
    /// Restores the carried approvals for the team <paramref name="teamId"/>, in the caller's transaction. The program
    /// entries and the network allows came with the team's rows; this writes each program's approval as a carried pin, each
    /// folder allow whose binding <paramref name="folderFor"/> maps (with the binding). It adds no action allow: those are added
    /// only to what the person linked, with its rules, after the link (the engine, <c>BusEngine.ApplyRules</c>).
    /// </summary>
    /// <param name="folderFor">The folder here a binding maps to, or null when it is not mapped yet.</param>
    /// <param name="addedBy">Who the restored folder allows are recorded as added by.</param>
    public static CarryRestore Restore(SqliteConnection c, SqliteTransaction tx, long teamId, CarriedApprovals approvals, Func<string, string?> folderFor,
        string addedBy, TimeProvider clock, IReadOnlyCollection<string>? asksFirst = null, bool applyPrograms = true)
    {
        var now = clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        var notRestored = new List<string>();

        // A move that creates: a program arrives with no approval and no pin (the person allows it again); the entry itself is the package's.
        foreach (var p in applyPrograms ? [] : approvals.Programs.Where(p => p.Pin is not null))
            notRestored.Add($"{p.Name} asks before each run until you allow it always: its Always allow does not come with a move that creates");

        foreach (var p in approvals.Programs.Where(p => applyPrograms && p.Pin is not null))
        {
            // A program of a copy that kept a Connection runs what the file holds, which may not be what was approved: it asks first.
            if (asksFirst?.Contains(p.Name, StringComparer.OrdinalIgnoreCase) == true)
            {
                notRestored.Add($"The first run of {p.Name} asks: it keeps the Connection it used in the original, so the original's Always allow does not come with the copy");
                continue;
            }
            var taskId = c.ScalarLong(tx, "SELECT coalesce((SELECT id FROM host_tasks WHERE team_id = $t AND name = $n), 0);", ("$t", teamId), ("$n", p.Name));
            if (taskId == 0) { notRestored.Add($"the approval of {p.Name}: the program is not in the file"); continue; }
            c.Exec(tx, "DELETE FROM host_task_approvals WHERE task_id = $i;", ("$i", taskId));
            HostTaskStore.WriteCarriedApproval(c, tx, taskId, p.Pin!, p.ApprovedBy, p.Via, p.ApprovedAt ?? now);
        }

        foreach (var f in approvals.Folders)
        {
            var path = folderFor(f.Binding);
            if (string.IsNullOrWhiteSpace(path))
            {
                notRestored.Add($"Map the folder {f.Binding} to a folder on this computer; until then the members cannot use it");
                continue;
            }
            c.Exec(tx, """
                INSERT INTO team_folders (team_id, path, access, added_by, added_via, added_at) VALUES ($t, $p, $a, $by, 'import', $now)
                ON CONFLICT (team_id, path) DO UPDATE SET access = excluded.access;
                """, ("$t", teamId), ("$p", path), ("$a", f.Access), ("$by", addedBy), ("$now", now));
            TeamBindings.Bind(c, tx, teamId, TeamBindings.TeamFolder, f.Binding, path);
        }

        return new CarryRestore([.. notRestored.Select(n => TeamLinkClean.Text(n, new HashSet<string>(StringComparer.Ordinal), "label")).Distinct(StringComparer.Ordinal)]);
    }
}
