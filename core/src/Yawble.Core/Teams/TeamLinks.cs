using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>One thing on this computer an entry could be linked to (<see cref="TeamLinks.Candidates"/>): the part of an entry the match needs, already cleaned.</summary>
/// <param name="TakesSignIn">Whether it has a Connection or fields: an account can be confirmed.</param>
/// <param name="EveryTeam">Whether it is on for every team.</param>
/// <param name="Works">False for a Connection that needs to be reconnected.</param>
public sealed record LinkCandidateData(long Id, string Type, string Name, LinkService Service, string? Account, bool TakesSignIn, bool EveryTeam, bool Works);

/// <summary>One field a Connection takes: its key and label, and whether it is secret. Never a value.</summary>
public sealed record LinkField(string Key, string Label, bool Secret);

/// <summary>The service an entry is about, only the parts that exist: an address, a command with its arguments, a mailbox's imap and smtp (host:port), an OAuth provider.</summary>
public sealed record LinkService(string? Address = null, string? Command = null, IReadOnlyList<string>? Args = null, string? Imap = null, string? Smtp = null, string? Provider = null)
{
    /// <summary>One display line, "" when nothing is known.</summary>
    public string Line()
    {
        if (!string.IsNullOrEmpty(Address)) return Address;
        if (!string.IsNullOrEmpty(Command)) return string.Join(' ', new[] { Command }.Concat(Args ?? []));
        if (!string.IsNullOrEmpty(Imap) || !string.IsNullOrEmpty(Smtp)) return string.Join(" \u00b7 ", new[] { Imap, Smtp }.Where(x => !string.IsNullOrEmpty(x)));
        return Provider ?? "";
    }
}

/// <summary>
/// One Connection or integration the exported team uses, as the file describes it (contract: manifest <c>links</c>). Never a secret value:
/// <see cref="Hidden"/> names the parts that had something left out because it looked like one.
/// </summary>
/// <param name="Connection">The key of the entry for the Connection it uses, or null.</param>
public sealed record LinkEntryData(string Key, string Type, string Name, LinkService Service, string? Account, IReadOnlyList<LinkField> Fields, IReadOnlyList<string> Scopes,
    string? Connection, IReadOnlyList<string> NeededBy, string Note, IReadOnlyList<string> Hidden, IReadOnlyList<string> Rules)
{
    /// <summary>What the file says about how it is set up, cleaned; null in an older file.</summary>
    public LinkFileSetup? Setup { get; init; }

    /// <summary>The entry of the Connection it uses, kept with a stored Ready item (the file's other entries are gone by then). Never read from a manifest.</summary>
    public LinkEntryData? Uses { get; init; }
}

/// <summary>
/// The Connections and integrations a team uses, described for a team file (and for <c>teams.exportLinks</c>): one entry for each Connection, CLI,
/// MCP server, API, website and email integration that is linked to the team, on for every team, or used by one of the team's programs
/// (through a Connection) or by another entry. Another team's integration is not in it. Everything is read from the database: no credential
/// store is opened, no command is started and no address is called, and each text is cleaned by <see cref="TeamLinkClean"/> before it is cut.
/// </summary>
public static class TeamLinks
{
    public const string Connection = "connection", Cli = "cli", Mcp = "mcp", Api = "api", Website = "website", Email = "email";

    public static IReadOnlyList<string> Types { get; } = [Connection, Cli, Mcp, Api, Website, Email];

    public const int MaxEntries = 500, MaxFields = 50, MaxList = 50, MaxNote = 500, MaxName = 100, MaxLabel = 80, MaxAccount = 200, MaxService = 300, MaxPattern = 200, MaxArgs = 50, MaxNeededBy = 50;

    /// <summary>
    /// A Connection's name as an entry of a file carries it (cleaned of anything that looks like a secret, then cut): what a program's
    /// binding is compared with, so a name the file shortened still finds its programs.
    /// </summary>
    public static string EntryName(string name) =>
        TeamLinkClean.Cut(TeamLinkClean.Text(name, new HashSet<string>(StringComparer.Ordinal), "label"), MaxName);

    private static readonly string[] AccountKeys = ["address", "user", "username", "email", "account", "login"];

    private sealed record ConnRow(long Id, string Name, string Kind, string FieldsJson, string Note);

    private static bool Has(SqliteConnection c, string table) =>
        c.ScalarLong("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = $n;", ("$n", table)) > 0;

    /// <summary>The team's entries, in a fixed order: Connections first, then by sort and name.</summary>
    public static IReadOnlyList<LinkEntryData> Collect(SqliteConnection c, long teamId) => Collect(c, teamId, false);

    /// <summary>What this computer has that an entry could be linked to: every Connection and every CLI, MCP server, API, website and email integration, each cleaned like an exported entry. The id is the row's (<see cref="IdOf"/>).</summary>
    public static IReadOnlyList<LinkCandidateData> Candidates(SqliteConnection c)
    {
        var entries = Collect(c, 0, true);
        var everyTeam = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (table, type) in new[] { ("integrations", Cli), ("mcp_servers", Mcp), ("email_integrations", Email) })
            if (Has(c, table))
                foreach (var id in c.Query($"SELECT id FROM {table} WHERE enabled_all = 1;", r => r.GetInt64(0))) everyTeam.Add(type + ":" + id.ToString(CultureInfo.InvariantCulture));
        if (Has(c, "apis"))
            foreach (var (id, kind) in c.Query("SELECT id, kind FROM apis WHERE enabled_all = 1;", r => (r.GetInt64(0), r.GetString(1))))
                everyTeam.Add((kind == "website" ? Website : Api) + ":" + id.ToString(CultureInfo.InvariantCulture));
        var notWorking = new HashSet<string>(StringComparer.Ordinal);
        if (Has(c, "connections"))
            foreach (var id in c.Query("SELECT id FROM connections WHERE status = 'needs_reconnect';", r => r.GetInt64(0))) notWorking.Add("connection:" + id.ToString(CultureInfo.InvariantCulture));
        return [.. entries.Select(e => new LinkCandidateData(IdOf(e.Key), e.Type, e.Name, e.Service, e.Account, e.Connection is not null || e.Fields.Count > 0, everyTeam.Contains(e.Key), !notWorking.Contains(e.Key)))];
    }

    /// <summary>The row id in an entry key ("api:3" is 3).</summary>
    public static long IdOf(string key) => long.TryParse(key[(key.IndexOf(':') + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static IReadOnlyList<LinkEntryData> Collect(SqliteConnection c, long teamId, bool everything)
    {
        var connections = Has(c, "connections")
            ? c.Query("SELECT id, name, kind, fields, setup_note FROM connections;", r => new ConnRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4))).ToDictionary(x => x.Id)
            : [];
        var entries = new List<LinkEntryData>();
        // connection id -> who needs it ("integration Billing", "program build")
        var needs = new Dictionary<long, List<string>>();
        void Need(long? id, string who)
        {
            if (id is not { } i) return;
            if (!needs.TryGetValue(i, out var list)) needs[i] = list = [];
            if (!list.Contains(who)) list.Add(who);
        }

        string? Key(long? id) => id is { } i && connections.ContainsKey(i) ? "connection:" + i.ToString(CultureInfo.InvariantCulture) : null;
        string Linked(bool all, bool team) => team ? "the team" : "every team";

        // ---- the integrations
        if (Has(c, "integrations"))
            foreach (var (id, name, path, note, all, team) in c.Query("""
                SELECT i.id, i.name, i.path, i.setup_note, i.enabled_all, EXISTS (SELECT 1 FROM integration_teams t WHERE t.integration_id = i.id AND t.team_id = $t)
                FROM integrations i WHERE $e = 1 OR i.enabled_all = 1 OR EXISTS (SELECT 1 FROM integration_teams t WHERE t.integration_id = i.id AND t.team_id = $t) ORDER BY i.name COLLATE NOCASE;
                """, r => (r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetInt64(4) != 0, r.GetInt64(5) != 0), ("$t", teamId), ("$e", everything ? 1 : 0)))
            {
                var hidden = new HashSet<string>(StringComparer.Ordinal);
                var rules = RulesOf(c, "integration_rules", "integration_id", id, teamId, hidden);
                entries.Add(Build(Cli, id, name, new LinkService(Command: CommandName(path ?? name, hidden)), null, [], [], null, [Linked(all, team)], note, hidden, rules));
            }

        if (Has(c, "mcp_servers"))
            foreach (var (id, name, command, args, url, env, conn, note, all, team, auth) in c.Query("""
                SELECT s.id, s.name, s.command, s.args, s.url, s.env, s.connection_id, s.setup_note, s.enabled_all, EXISTS (SELECT 1 FROM mcp_server_teams t WHERE t.server_id = s.id AND t.team_id = $t), s.auth
                FROM mcp_servers s WHERE $e = 1 OR s.enabled_all = 1 OR EXISTS (SELECT 1 FROM mcp_server_teams t WHERE t.server_id = s.id AND t.team_id = $t) ORDER BY s.name COLLATE NOCASE;
                """, r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), r.IsDBNull(6) ? (long?)null : r.GetInt64(6),
                    r.GetString(7), r.GetInt64(8) != 0, r.GetInt64(9) != 0, r.IsDBNull(10) ? null : r.GetString(10)), ("$t", teamId), ("$e", everything ? 1 : 0)))
            {
                var hidden = new HashSet<string>(StringComparer.Ordinal);
                LinkService service;
                if (!string.IsNullOrWhiteSpace(url)) service = new LinkService(Address: TeamLinkClean.Cut(TeamLinkClean.Url(url, hidden, "address"), MaxService));
                else service = new LinkService(Command: CommandName(command, hidden), Args: ArgsOf(args, hidden));
                // environment variables: their names only, never a value
                var fields = Array(env).OfType<JsonObject>().Select(o => (Name: Str(o, "name"), Secret: o["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b))
                    .Where(v => v.Name.Length > 0).Take(MaxFields)
                    .Select(v => new LinkField(TeamLinkClean.Cut(v.Name, MaxLabel), TeamLinkClean.Cut(v.Name, MaxLabel), v.Secret || TeamLinkClean.SecretName(v.Name))).ToList();
                var rules = RulesOf(c, "mcp_rules", "server_id", id, teamId, hidden);
                var mcpAuth = ParseObject(auth);
                entries.Add(Build(Mcp, id, name, service, AccountOf(conn, connections, hidden), fields, [], Key(conn), [Linked(all, team)], note, hidden, rules,
                    new LinkFileSetup(AuthType: mcpAuth is null ? "none" : Str(mcpAuth, "type"), AuthName: mcpAuth is null ? null : Str(mcpAuth, "header"))));
                Need(conn, "integration " + name);
            }

        if (Has(c, "apis"))
            foreach (var (id, name, baseUrl, kind, conn, auth, note, all, team, docs) in c.Query("""
                SELECT a.id, a.name, a.base_url, a.kind, a.connection_id, a.auth, a.setup_note, a.enabled_all, EXISTS (SELECT 1 FROM api_teams t WHERE t.api_id = a.id AND t.team_id = $t), a.docs_url
                FROM apis a WHERE $e = 1 OR a.enabled_all = 1 OR EXISTS (SELECT 1 FROM api_teams t WHERE t.api_id = a.id AND t.team_id = $t) ORDER BY a.name COLLATE NOCASE;
                """, r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? (long?)null : r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5),
                    r.GetString(6), r.GetInt64(7) != 0, r.GetInt64(8) != 0, r.IsDBNull(9) ? null : r.GetString(9)), ("$t", teamId), ("$e", everything ? 1 : 0)))
            {
                var hidden = new HashSet<string>(StringComparer.Ordinal);
                var authJson = ParseObject(auth);
                var address = string.IsNullOrWhiteSpace(baseUrl) ? null : TeamLinkClean.Cut(TeamLinkClean.Url(baseUrl, hidden, "address"), MaxService);
                var scopes = StringsOf(authJson?["scopes"], hidden, "label");
                var provider = authJson is not null ? ProviderOf(authJson, hidden) : null;
                var rules = RulesOf(c, "api_rules", "api_id", id, teamId, hidden);
                entries.Add(Build(kind == "website" ? Website : Api, id, name, new LinkService(Address: address, Provider: provider), AccountOf(conn, connections, hidden), [], scopes, Key(conn),
                    [Linked(all, team)], note, hidden, rules,
                    new LinkFileSetup(DocsUrl: docs, AuthType: authJson is null ? null : Str(authJson, "type"), AuthName: authJson is null ? null : Str(authJson, "name"))));
                Need(conn, (kind == "website" ? "website " : "API ") + name);
            }

        if (Has(c, "email_integrations"))
            foreach (var (id, name, conn, note, all, team) in c.Query("""
                SELECT e.id, e.name, e.connection_id, e.setup_note, e.enabled_all, EXISTS (SELECT 1 FROM email_integration_teams t WHERE t.email_id = e.id AND t.team_id = $t)
                FROM email_integrations e WHERE $e = 1 OR e.enabled_all = 1 OR EXISTS (SELECT 1 FROM email_integration_teams t WHERE t.email_id = e.id AND t.team_id = $t) ORDER BY e.name COLLATE NOCASE;
                """, r => (r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? (long?)null : r.GetInt64(2), r.GetString(3), r.GetInt64(4) != 0, r.GetInt64(5) != 0), ("$t", teamId), ("$e", everything ? 1 : 0)))
            {
                var hidden = new HashSet<string>(StringComparer.Ordinal);
                var service = conn is { } cid && connections.TryGetValue(cid, out var cr) ? ServiceOf(cr, hidden) : new LinkService();
                // A mailbox has no dialog of its own to write a note in: its Connection's note describes it when its own is empty.
                var mailNote = string.IsNullOrWhiteSpace(note) && conn is { } nid && connections.TryGetValue(nid, out var noted) ? noted.Note : note;
                entries.Add(Build(Email, id, name, service, AccountOf(conn, connections, hidden), [], [], Key(conn), [Linked(all, team)], mailNote, hidden, []));
                Need(conn, "email " + name);
            }

        // ---- a program reads a Connection through its environment
        if (Has(c, "host_tasks"))
            foreach (var (name, env) in c.Query("SELECT name, env_from_connections FROM host_tasks WHERE team_id = $t ORDER BY name;", r => (r.GetString(0), r.GetString(1)), ("$t", teamId)))
                foreach (var b in Array(env).OfType<JsonObject>())
                {
                    long? id = long.TryParse(Str(b, "connectionId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
                    if (id is null || !connections.ContainsKey(id.Value))
                        id = connections.Values.FirstOrDefault(x => string.Equals(x.Name, Str(b, "connectionName"), StringComparison.OrdinalIgnoreCase))?.Id;
                    Need(id, "program " + name);
                }

        // ---- the Connections: those a program or an entry above uses, each with its own entry
        var result = new List<LinkEntryData>();
        foreach (var cr in connections.Values.Where(x => everything || needs.ContainsKey(x.Id)).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            var hidden = new HashSet<string>(StringComparer.Ordinal);
            var fields = Array(ParseArray(cr.FieldsJson)).OfType<JsonObject>().Take(MaxFields).Select(f =>
                new LinkField(TeamLinkClean.Cut(TeamLinkClean.Text(Str(f, "key"), hidden, "label"), MaxLabel), TeamLinkClean.Cut(TeamLinkClean.Text(Str(f, "label"), hidden, "label"), MaxLabel),
                    f["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b)).ToList();
            result.Add(Build(Connection, cr.Id, cr.Name, ServiceOf(cr, hidden), AccountOf(cr.Id, connections, hidden), fields, [], null, needs.TryGetValue(cr.Id, out var users) ? users : [], cr.Note, hidden, [],
                new LinkFileSetup(ConnectionKind: cr.Kind)));
        }
        result.AddRange(entries);
        return [.. result.Take(MaxEntries)];

        LinkEntryData Build(string type, long id, string name, LinkService service, string? account, IReadOnlyList<LinkField> fields, IReadOnlyList<string> scopes, string? connection,
            IReadOnlyList<string> neededBy, string note, HashSet<string> hidden, IReadOnlyList<string> rules, LinkFileSetup? setup = null)
        {
            var label = TeamLinkClean.Cut(TeamLinkClean.Text(name, hidden, "label"), MaxName);
            var cleanNote = TeamLinkClean.Cut(TeamLinkClean.Text(note, hidden, "note"), MaxNote);
            var order = new[] { "address", "args", "account", "note", "label" };
            return new LinkEntryData(type + ":" + id.ToString(CultureInfo.InvariantCulture), type, label, service, account, [.. fields.Take(MaxFields)], [.. scopes.Take(MaxList)], connection,
                [.. neededBy.Take(MaxNeededBy).Select(x => TeamLinkClean.Cut(TeamLinkClean.Text(x, hidden, "label"), MaxName))], cleanNote,
                [.. order.Where(hidden.Contains)], [.. rules.Take(MaxList)]) { Setup = setup is null ? null : TeamLinkGuide.Clean(type, service, setup) };
        }
    }

    // ---- reading

    private static string CommandName(string? command, ISet<string> hidden) =>
        TeamLinkClean.Cut(TeamLinkClean.Text(TeamLinkClean.FileName(command), hidden, "args"), MaxName);

    private static List<string> ArgsOf(string json, ISet<string> hidden) =>
        [.. TeamLinkClean.Args([.. Array(ParseArray(json)).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "").Take(MaxArgs)], hidden)
            .Select(a => TeamLinkClean.Cut(a, MaxService))];

    private static List<string> RulesOf(SqliteConnection c, string table, string link, long id, long teamId, ISet<string> hidden)
    {
        if (!Has(c, table)) return [];
        var patterns = c.Query($"SELECT pattern FROM {table} WHERE {link} = $i AND team_id = $t AND decision = 'allow' ORDER BY pattern;", r => r.GetString(0), ("$i", id), ("$t", teamId));
        var kept = new List<string>();
        foreach (var p in patterns.Take(MaxList))
        {
            var one = new HashSet<string>(StringComparer.Ordinal);
            var clean = TeamLinkClean.Text(p, one, "label");
            // A pattern that cleaning changed or that is longer than a rule can be written is left out whole: a cut or reworded pattern can
            // allow more than the original did.
            if (one.Count > 0 || clean != p || clean.Length > MaxPattern) { hidden.Add("label"); continue; }
            kept.Add(clean);
        }
        return kept;
    }

    private static LinkService ServiceOf(ConnRow row, ISet<string> hidden)
    {
        if (row.Kind != "email") return new LinkService();
        string? Pair(string host, string port)
        {
            var h = FieldValue(row, host);
            if (h.Length == 0) return null;
            var p = FieldValue(row, port);
            return TeamLinkClean.Cut(TeamLinkClean.Text(h, hidden, "address"), MaxName) + (p.Length > 0 ? ":" + TeamLinkClean.Cut(TeamLinkClean.Text(p, hidden, "address"), 10) : "");
        }
        return new LinkService(Imap: Pair("imapHost", "imapPort"), Smtp: Pair("smtpHost", "smtpPort"));
    }

    private static string? AccountOf(long? connectionId, Dictionary<long, ConnRow> connections, ISet<string> hidden)
    {
        if (connectionId is not { } id || !connections.TryGetValue(id, out var row)) return null;
        foreach (var key in AccountKeys)
        {
            var f = Array(ParseArray(row.FieldsJson)).OfType<JsonObject>().FirstOrDefault(o => string.Equals(Str(o, "key"), key, StringComparison.OrdinalIgnoreCase)
                && !(o["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b));
            var value = f is null ? "" : Str(f, "value").Trim();
            if (value.Length == 0) continue;
            var one = new HashSet<string>(StringComparer.Ordinal);
            var clean = TeamLinkClean.Text(value, one, "account");
            if (one.Count > 0 || TeamLinkClean.TokenLike(value)) { hidden.Add("account"); return null; } // a secret typed as an account: no account is written
            return TeamLinkClean.Cut(clean, MaxAccount);
        }
        return null;
    }

    private static string FieldValue(ConnRow row, string key)
    {
        var f = Array(ParseArray(row.FieldsJson)).OfType<JsonObject>().FirstOrDefault(o => string.Equals(Str(o, "key"), key, StringComparison.Ordinal)
            && !(o["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b));
        return f is null ? "" : Str(f, "value").Trim();
    }

    private static string? ProviderOf(JsonObject auth, ISet<string> hidden)
    {
        foreach (var key in new[] { "authorizationUrl", "authUrl", "authorizeUrl", "tokenUrl" })
            if (Str(auth, key) is { Length: > 0 } text && Uri.TryCreate(text, UriKind.Absolute, out var u) && u.Host.Length > 0)
                return TeamLinkClean.Cut(TeamLinkClean.Text(u.Host.ToLowerInvariant(), hidden, "address"), MaxName);
        return null;
    }

    private static List<string> StringsOf(JsonNode? node, ISet<string> hidden, string part) =>
        [.. (node as JsonArray ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Take(MaxList)
            .Select(s => TeamLinkClean.Cut(TeamLinkClean.Text(s, hidden, part), MaxPattern))];

    private static string Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : o[key] is JsonValue n && !n.TryGetValue<string>(out _) ? n.ToString() : "";

    private static JsonArray ParseArray(string? json)
    {
        try { return JsonNode.Parse(json ?? "[]") as JsonArray ?? []; }
        catch (JsonException) { return []; }
    }

    private static JsonObject? ParseObject(string? json)
    {
        try { return json is null ? null : JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static JsonArray Array(string json) => ParseArray(json);

    private static JsonArray Array(JsonArray a) => a;

    // ---- writing

    /// <summary>The manifest's <c>links</c>: each entry as the contract's file shape (the Connection it uses as its key).</summary>
    public static JsonArray ToFileJson(IEnumerable<LinkEntryData> entries)
    {
        var list = new JsonArray();
        foreach (var e in entries)
        {
            var service = new JsonObject();
            if (!string.IsNullOrEmpty(e.Service.Address)) service["address"] = e.Service.Address;
            if (!string.IsNullOrEmpty(e.Service.Command)) service["command"] = e.Service.Command;
            if (e.Service.Args is { Count: > 0 } args) service["args"] = new JsonArray(args.Select(a => (JsonNode?)a).ToArray());
            if (!string.IsNullOrEmpty(e.Service.Imap)) service["imap"] = e.Service.Imap;
            if (!string.IsNullOrEmpty(e.Service.Smtp)) service["smtp"] = e.Service.Smtp;
            if (!string.IsNullOrEmpty(e.Service.Provider)) service["provider"] = e.Service.Provider;
            var entry = new JsonObject
            {
                ["key"] = e.Key, ["type"] = e.Type, ["name"] = e.Name, ["service"] = service, ["account"] = e.Account,
                ["fields"] = new JsonArray(e.Fields.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret }).ToArray()),
                ["scopes"] = Strings(e.Scopes), ["connection"] = e.Connection, ["neededBy"] = Strings(e.NeededBy), ["note"] = e.Note,
                ["hidden"] = Strings(e.Hidden), ["rules"] = Strings(e.Rules),
            };
            if (TeamLinkGuide.ToFile(e.Setup) is { } setup) entry["setup"] = setup;
            list.Add(entry);
        }
        return list;
    }

    /// <summary><c>teams.exportLinks</c>: <c>{links: LinkEntry[]}</c>, the entries an export would write, with the service as one line and the Connection by its name.</summary>
    public static JsonObject ToExportJson(IReadOnlyList<LinkEntryData> entries)
    {
        var names = entries.Where(e => e.Type == Connection).ToDictionary(e => e.Key, e => e.Name, StringComparer.Ordinal);
        var list = new JsonArray();
        foreach (var e in entries)
            list.Add(new JsonObject
            {
                ["key"] = e.Key, ["type"] = e.Type, ["name"] = e.Name, ["service"] = e.Service.Line(), ["account"] = e.Account,
                ["fields"] = new JsonArray(e.Fields.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret }).ToArray()),
                ["scopes"] = Strings(e.Scopes), ["connection"] = e.Connection is { } k && names.TryGetValue(k, out var n) ? n : null, ["neededBy"] = Strings(e.NeededBy),
                ["note"] = e.Note, ["hidden"] = Strings(e.Hidden), ["rules"] = Strings(e.Rules),
            });
        return new JsonObject { ["links"] = list };
    }

    private static JsonArray Strings(IEnumerable<string> items) => new(items.Select(s => (JsonNode?)s).ToArray());
}
