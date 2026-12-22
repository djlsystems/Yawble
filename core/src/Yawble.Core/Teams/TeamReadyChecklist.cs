using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;

namespace Yawble.Core.Teams;

/// <summary>One open item of a team's "Ready on this computer" checklist.</summary>
/// <param name="Kind">One of <see cref="TeamReadyChecklist.Kinds"/>.</param>
/// <param name="Name">The team variable or Connection, the CLI, the folder binding or the program entry it is about.</param>
/// <param name="Fails">What does not work until it is done.</param>
/// <param name="Fix">What the person does.</param>
/// <param name="Subject">For a secret: <see cref="TeamReadyChecklist.EnvSubject"/> (a team variable), <see cref="TeamReadyChecklist.ConnectionSubject"/> or <see cref="TeamReadyChecklist.TokenSubject"/> (an oauth Connection); empty otherwise.</param>
/// <param name="Fields">For a Connection: the secret fields the import named; none named: any one secret stored is enough.</param>
public sealed record ReadyItem(string Kind, string Name, string Fails, string Fix, string Subject = "", IReadOnlyList<string>? Fields = null)
{
    /// <summary>The named fields, never null.</summary>
    public IReadOnlyList<string> NamedFields => Fields ?? [];

    /// <summary>One item of <c>teams.readyChecklist</c>: <c>{kind, name, fails, fix}</c>.</summary>
    public JsonObject ToJson() => new() { ["kind"] = Kind, ["name"] = Name, ["fails"] = Fails, ["fix"] = Fix };
}

/// <summary>
/// A team's "Ready on this computer" checklist (team_ready_items): written after the team is imported or moved here, and
/// checked again each time it is read, so an item the person has done is no longer shown. An empty checklist shows
/// nothing. The team can be resumed with open items.
/// </summary>
public sealed class TeamReadyChecklist(string connectionString, TimeProvider? clock = null)
{
    public const string Secret = "secret", SignIn = "signIn", PathToMap = "path", ProgramWaitingKind = "programWaiting", CliMissing = "cliMissing", NotLinked = "notLinked";

    /// <summary>Every kind an item can have.</summary>
    public static IReadOnlyList<string> Kinds { get; } = [Secret, SignIn, PathToMap, ProgramWaitingKind, CliMissing, NotLinked];

    /// <summary>A notLinked item's subject (the sort of integration); its one field is the integration's id.</summary>
    public const string CliSort = "cli", McpSort = "mcp", ApiSort = "api", WebsiteSort = "website", EmailSort = "email";

    /// <summary>A secret's subject: a team variable, a Connection, or the sign-in of an oauth Connection (integrationToken).</summary>
    public const string EnvSubject = "env", ConnectionSubject = "connection", TokenSubject = "integrationToken";

    // The Connection's named fields ride in the subject column after this mark ("connection|key,key"), so no schema changes.
    private const char FieldsMark = '|';

    // What the checklist said before it told a team variable from a Connection: a Connection's secret was written as a variable.
    private const string LegacyVariablesText = "in Team settings > Variables";

    private static string StoredSubject(ReadyItem i) =>
        i.NamedFields.Count == 0 ? i.Subject : i.Subject + FieldsMark + string.Join(',', i.NamedFields);

    private static ReadyItem WithStoredSubject(ReadyItem i, string stored)
    {
        var at = stored.IndexOf(FieldsMark);
        return at < 0 ? i with { Subject = stored } : i with { Subject = stored[..at], Fields = [.. stored[(at + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries)] };
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>What is on this computer: sign-ins, CLIs, Connections and folder bindings are asked of it on each read.</summary>
    public IDependencyProbe Probe { get; set; } = new DependencyProbe();

    /// <summary>
    /// What a team's program (by its entry's name) still waits for here, from the host programs (<see cref="HostTaskService.WaitingFor"/>):
    /// "waiting: ..." or null when it waits for nothing or is gone. Unset: a program item stays as it was written.
    /// </summary>
    public Func<long, string, string?>? WaitingOf { get; set; }

    /// <summary>Replaces the team's checklist with <paramref name="items"/> (none: the team shows no checklist).</summary>
    public void Write(long teamId, IEnumerable<ReadyItem> items)
    {
        var now = _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        using var c = Db.Open(connectionString);
        c.InTransaction(tx =>
        {
            c.Exec(tx, "DELETE FROM team_ready_items WHERE team_id = $t;", ("$t", teamId));
            foreach (var i in items)
                c.Exec(tx, """
                    INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at) VALUES ($t, $k, $n, $s, $f, $x, $at)
                    ON CONFLICT (team_id, kind, name, subject) DO UPDATE SET fails = excluded.fails, fix = excluded.fix;
                    """, ("$t", teamId), ("$k", i.Kind), ("$n", i.Name), ("$s", StoredSubject(i)), ("$f", i.Fails), ("$x", i.Fix), ("$at", now));
        });
    }

    /// <summary>The items as written, none checked again.</summary>
    public IReadOnlyList<ReadyItem> Stored(long teamId)
    {
        using var c = Db.Open(connectionString);
        return c.Query("SELECT kind, name, fails, fix, subject FROM team_ready_items WHERE team_id = $t ORDER BY created_at, kind, name, subject;",
            r => WithStoredSubject(new ReadyItem(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), r.GetString(4)), ("$t", teamId));
    }

    /// <summary>
    /// The items that are still open, each checked again now. <paramref name="envSet"/> says whether a team variable has a
    /// value here; without it a variable's item stays open. <paramref name="envKnown"/> says whether the name is one of the
    /// team's variables: a row written before a Connection's secret had its own subject (stored as a variable, with the old
    /// "Team settings > Variables" fix) whose name is no variable of the team but a Connection here is read as that Connection's item.
    /// </summary>
    public IReadOnlyList<ReadyItem> Read(long teamId, Func<string, bool>? envSet = null, Func<string, bool>? envKnown = null)
    {
        var open = new List<ReadyItem>();
        foreach (var item in Stored(teamId))
            if (StillOpen(teamId, item, envSet, envKnown) is { } still) open.Add(still);
        return open;
    }

    /// <summary>The item as it stands now, or null when it is done.</summary>
    private ReadyItem? StillOpen(long teamId, ReadyItem item, Func<string, bool>? envSet, Func<string, bool>? envKnown)
    {
        switch (item.Kind)
        {
            case Secret when item.Subject == EnvSubject:
                if (envKnown is not null && !envKnown(item.Name) && item.Fix.Contains(LegacyVariablesText, StringComparison.Ordinal)
                    && Probe.ConnectionStateOf(teamId, item.Name, []) != ConnectionState.Missing)
                    return ConnectionItem(teamId, item with { Subject = ConnectionSubject });
                return envSet?.Invoke(item.Name) == true ? null : item;
            case Secret when item.Subject is ConnectionSubject or TokenSubject:
                return ConnectionItem(teamId, item);
            case SignIn:
                return Probe.CliSignedIn(item.Name) ? null : item;
            case CliMissing:
                return Probe.CliInstalled(item.Name) ? null : item;
            case PathToMap:
                return Probe.FolderMappable(teamId, item.Name) ? null : item;
            case ProgramWaitingKind:
                if (WaitingOf is null) return item;
                return WaitingOf(teamId, item.Name) is { } waiting ? item with { Fails = Capital(waiting) } : null;
            case NotLinked:
                return NotLinkedItem(teamId, item);
            default:
                return item;
        }
    }

    private static string? NotLinkedTable(string sort) => sort switch
    {
        CliSort => "integrations", McpSort => "mcp_servers", ApiSort or WebsiteSort => "apis", EmailSort => "email_integrations", _ => null,
    };

    private static string? NotLinkedLinks(string sort) => sort switch
    {
        CliSort => "integration_teams WHERE integration_id", McpSort => "mcp_server_teams WHERE server_id",
        ApiSort or WebsiteSort => "api_teams WHERE api_id", EmailSort => "email_integration_teams WHERE email_id", _ => null,
    };

    /// <summary>The text of an integration the team is not linked to; <paramref name="team"/> empty: without the team's name.</summary>
    public static ReadyItem NotLinkedText(ReadyItem item, string name, string team)
    {
        var where = item.Subject switch
        {
            CliSort => "Settings > Integrations > CLIs",
            McpSort => "Settings > Integrations > MCP servers",
            ApiSort or WebsiteSort => "Settings > Integrations > APIs",
            _ => "Settings > Integrations > Connections",
        };
        var who = team.Length > 0 ? $"{team}'s members and scripts" : "members and scripts of this team";
        return item with
        {
            Name = name,
            Fails = $"{who} cannot use {name}: it is not offered to this team",
            Fix = item.Subject == EmailSort ? $"turn the mailbox {name} on for this team in {where}" : $"offer {name} to this team in {where}",
        };
    }

    /// <summary>The item as it stands now: null once the integration is linked to the team, offered to every team or gone.</summary>
    private ReadyItem? NotLinkedItem(long teamId, ReadyItem item)
    {
        if (NotLinkedTable(item.Subject) is not { } table || NotLinkedLinks(item.Subject) is not { } links
            || item.NamedFields.Count != 1 || !long.TryParse(item.NamedFields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return null;
        using var c = Db.Open(connectionString);
        var row = c.Query($"SELECT name, enabled_all FROM {table} WHERE id = $i;", r => (Name: r.GetString(0), All: r.GetInt64(1) != 0), ("$i", id));
        if (row.Count == 0 || row[0].All) return null;
        if (c.ScalarLong($"SELECT count(*) FROM {links} = $i AND team_id = $t;", ("$i", id), ("$t", teamId)) > 0) return null;
        var team = c.Query("SELECT name FROM teams WHERE id = $t;", r => r.GetString(0), ("$t", teamId)).FirstOrDefault() ?? "";
        return NotLinkedText(item, row[0].Name, team);
    }

    /// <summary>
    /// The integrations the original team is linked to on this computer and the copy is not: one item per integration (not
    /// offered to every team, not linked to the copy). Empty when the original is not here.
    /// </summary>
    public static IReadOnlyList<ReadyItem> NotLinkedItems(string connectionString, Guid originalUid, long copyTeamId)
    {
        using var c = Db.Open(connectionString);
        var original = c.Query("SELECT id FROM teams WHERE uid = $u;", r => r.GetInt64(0), ("$u", TeamKeys.UidBytes(originalUid)));
        if (original.Count == 0 || original[0] == copyTeamId) return [];
        var team = c.Query("SELECT name FROM teams WHERE id = $t;", r => r.GetString(0), ("$t", copyTeamId)).FirstOrDefault() ?? "";
        var items = new List<ReadyItem>();
        void Sort(string sort, string table, string links, string where = "")
        {
            var rows = c.Query($"""
                SELECT t.id, t.name FROM {table} t
                WHERE t.enabled_all = 0 {where}
                  AND EXISTS (SELECT 1 FROM {links} = t.id AND team_id = $o)
                  AND NOT EXISTS (SELECT 1 FROM {links} = t.id AND team_id = $c)
                ORDER BY t.name;
                """, r => (Id: r.GetInt64(0), Name: r.GetString(1)), ("$o", original[0]), ("$c", copyTeamId));
            foreach (var (id, name) in rows)
                items.Add(NotLinkedText(new ReadyItem(NotLinked, name, "", "", sort, [id.ToString(CultureInfo.InvariantCulture)]), name, team));
        }
        Sort(CliSort, "integrations", "integration_teams WHERE integration_id");
        Sort(McpSort, "mcp_servers", "mcp_server_teams WHERE server_id");
        Sort(ApiSort, "apis", "api_teams WHERE api_id", "AND t.kind = 'http'");
        Sort(WebsiteSort, "apis", "api_teams WHERE api_id", "AND t.kind = 'website'");
        Sort(EmailSort, "email_integrations", "email_integration_teams WHERE email_id");
        return items;
    }

    /// <summary>A Connection's (or oauth sign-in's) item as it stands now: null when it works here, else with the text for where it is.</summary>
    private ReadyItem? ConnectionItem(long teamId, ReadyItem item)
    {
        var state = Probe.ConnectionStateOf(teamId, item.Name, item.NamedFields);
        return state == ConnectionState.Ready ? null : ConnectionText(item, state);
    }

    private static ReadyItem ConnectionText(ReadyItem item, ConnectionState state)
    {
        var name = item.Name;
        const string where = "in Settings > Integrations > Connections";
        // The text follows the Connection that is here: a sign-in for one signed out, a secret for one that has none stored.
        var signIn = state == ConnectionState.SignedOut || (state == ConnectionState.Missing && item.Subject == TokenSubject);
        if (signIn)
            return item with
            {
                Fails = $"calls through the integration {name} fail: it is not signed in",
                Fix = state == ConnectionState.Missing ? $"sign in to {name} {where}" : $"sign in to {name} again {where}",
            };
        return item with
        {
            Fails = $"calls through the Connection {name} fail",
            Fix = state == ConnectionState.Missing ? $"add the Connection {name} {where}" : $"enter the secret of the Connection {name} {where}",
        };
    }

    /// <summary>
    /// The checklist for a team that just arrived here with <paramref name="needs"/>: the team variables still to set, the
    /// Connections and sign-ins that are not working here, the CLIs to install or sign in to, the folders to map and the
    /// programs that wait for a dependency. Empty when the team is ready.
    /// </summary>
    /// <param name="envToSet">The team variables that came without a value (their secret was not carried).</param>
    public static IReadOnlyList<ReadyItem> Items(TeamNeeds needs, IDependencyProbe probe, long teamId, IEnumerable<string>? envToSet = null) =>
        Items(needs, probe, teamId, (envToSet ?? []).Select(n => new SecretToSet(SecretItem.TeamEnvKind, n, "")));

    /// <summary>
    /// The same, from what the import reports to set again (<see cref="ImportedSecrets.SetAgainItems"/>), by kind: never one it
    /// restored or kept. One item per Connection, also when <paramref name="needs"/> names it too and several of its fields are
    /// missing; it is listed only while it does not work here (<see cref="IDependencyProbe.ConnectionStateOf"/>).
    /// </summary>
    public static IReadOnlyList<ReadyItem> Items(TeamNeeds needs, IDependencyProbe probe, long teamId, IEnumerable<SecretToSet> toSet)
    {
        var items = new List<ReadyItem>();
        var secrets = toSet.Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
        foreach (var name in secrets.Where(s => s.Kind == SecretItem.TeamEnvKind).Select(s => s.Name).Distinct(StringComparer.Ordinal))
            items.Add(new ReadyItem(Secret, name, $"programs and members that use {name} get no value for it",
                $"set {name} in Team settings > Environment", EnvSubject));
        // A Connection is told by its name, as the person sees it, whatever the kind of its secrets.
        var connections = new Dictionary<string, (string Name, bool Token, List<string> Fields)>(StringComparer.OrdinalIgnoreCase);
        void Connection(string name, bool token, string field)
        {
            if (!connections.TryGetValue(name, out var c)) connections[name] = c = (name, false, []);
            if (token) c.Token = true;
            if (field.Length > 0 && !c.Fields.Contains(field)) c.Fields.Add(field);
            connections[name] = c;
        }
        foreach (var s in secrets.Where(s => s.Kind != SecretItem.TeamEnvKind))
            Connection(s.Name, s.Kind == SecretItem.IntegrationTokenKind, s.Ref);
        foreach (var c in needs.Connections.Where(c => !c.CarriedSealed))
        {
            var name = c.Name.Length > 0 ? c.Name : c.Id;
            if (!connections.ContainsKey(name)) Connection(name, false, "");
        }
        foreach (var (name, token, fields) in connections.Values)
        {
            var state = probe.ConnectionStateOf(teamId, name, fields);
            if (state == ConnectionState.Ready) continue;
            items.Add(ConnectionText(new ReadyItem(Secret, name, "", "", token ? TokenSubject : ConnectionSubject, fields), state));
        }
        foreach (var cli in needs.Agents.Where(a => !string.IsNullOrWhiteSpace(a.Cli)).GroupBy(a => a.Cli.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var who = string.Join(", ", cli.Select(a => a.Member).Where(m => m.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
            var members = who.Length > 0 ? who : "the members who use it";
            if (!probe.CliInstalled(cli.Key))
                items.Add(new ReadyItem(CliMissing, cli.Key, $"{members} cannot run: the {cli.Key} CLI is not installed", $"install the {cli.Key} CLI"));
            else if (!probe.CliSignedIn(cli.Key))
                items.Add(new ReadyItem(SignIn, cli.Key, $"{members} cannot run: the {cli.Key} CLI is not signed in", $"sign in to the {cli.Key} CLI"));
        }
        foreach (var f in needs.Folders.Where(f => !string.IsNullOrWhiteSpace(f.Binding)))
            if (!probe.FolderMappable(teamId, f.Binding))
                items.Add(new ReadyItem(PathToMap, f.Binding, $"what uses the folder {f.Binding} cannot reach it",
                    f.SourcePath.Length > 0 ? $"map the folder {f.Binding} (it was {f.SourcePath}) to a folder on this computer" : $"map the folder {f.Binding} to a folder on this computer"));
        foreach (var p in needs.Programs)
        {
            var name = p.Name.Length > 0 ? p.Name : p.Program;
            if (ProgramWaiting.Text(ProgramWaiting.Missing(p, probe)) is { } waiting)
                items.Add(new ReadyItem(ProgramWaitingKind, name, Capital(waiting),
                    "install what it waits for; it keeps its approval and runs once that is on this computer"));
        }
        return items;
    }

    /// <summary>The checklist as <c>teams.readyChecklist</c> answers it: <c>{items: [{kind, name, fails, fix}]}</c>.</summary>
    public static JsonObject ToJson(IReadOnlyList<ReadyItem> items) => new() { ["items"] = new JsonArray([.. items.Select(i => (JsonNode)i.ToJson())]) };

    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
