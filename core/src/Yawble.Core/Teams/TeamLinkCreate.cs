using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Connections;
using Yawble.Core.Credentials;
using Yawble.Core.Email;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>What a move that creates is asked to do: the entries of <c>setup.json</c>, the manifest's <c>links</c> to match them with, and the secrets (null: none were sent).</summary>
public sealed record LinkCreateRequest(string MoveId, long TeamId, SetupData Setup, IReadOnlyList<LinkEntryData> Links, IReadOnlyList<SecretItem>? Secrets);

/// <summary>An entry that exists here after the move (made or reused), by its key in the package, its name here and its id here.</summary>
public sealed record LinkMade(string Key, string Type, string Name, long Id)
{
    /// <summary>A reused MCP server or CLI that is on for all teams of this computer, and so for the moved team too: nothing waits for the person's Allow.</summary>
    public bool OnForAll { get; init; }
}

/// <summary>An entry that was made under another name because its own was taken.</summary>
public sealed record LinkRenamed(string Key, string Type, string Name, string As);

/// <summary>An entry that was not made, and why. An empty <paramref name="Key"/> is an entry the file left out.</summary>
public sealed record LinkNotCreated(string Key, string Type, string Name, string Why)
{
    /// <summary>The names the team's scripts called it by that another entry has here: they are refused for the team, so no call falls to that other entry.</summary>
    public IReadOnlyList<string> NamesRefused { get; init; } = [];
}

/// <summary>What a Connection the move made still needs: the names of its secret fields and of its non-secret fields that were left open. Never a value.</summary>
public sealed record LinkMissing(string Key, string Name, IReadOnlyList<string> SecretFields, IReadOnlyList<string> OpenFields);

/// <summary>An entry made without the Connection the package gave it, because this move did not make that Connection.</summary>
public sealed record LinkUnbound(string Key, string Type, string Name, string ConnectionKey);

/// <summary>What <see cref="TeamLinkCreate.Apply"/> did, by names and ids only. <see cref="Ids"/> maps the key of each entry of the package to its id here.</summary>
public sealed record LinkCreateResult(
    IReadOnlyList<LinkMade> Created, IReadOnlyList<LinkMade> Reused, IReadOnlyList<LinkRenamed> Renamed, IReadOnlyList<LinkNotCreated> NotCreated,
    IReadOnlyList<LinkMissing> Missing, IReadOnlyList<LinkUnbound> Unbound, IReadOnlyList<string> NeedsReconnect, IReadOnlyList<string> SecretsDropped,
    IReadOnlyDictionary<string, long> Ids, IReadOnlyList<LinkRules> Rules)
{
    /// <summary>How many values that came with the move were written into entries made here.</summary>
    public int ValuesWritten { get; init; }
}

/// <summary>
/// Makes the Connections and integrations of a package's <c>setup.json</c> on this computer. An entry that <see cref="TeamLinkMatch"/> calls
/// <c>same</c> is reused; every other state makes a new one. Each entry and its <c>move_created</c> record are one transaction; an entry that fails the
/// checks of a save by hand for its kind is "not created: reason", never a failed move. Nothing is started, probed or called; an MCP server or a CLI
/// is never linked to a team; an API, website or mailbox, made or reused, is linked to the moved team only. Secrets are written after every row is
/// committed, through <see cref="ConnectionService.Save"/>, and only to a Connection this move made. No Connection is tested here or by
/// the move: the person presses Test.
/// </summary>
public sealed partial class TeamLinkCreate(string connectionString, ConnectionService connections, TimeProvider? clock = null, IntegrationService? integrations = null)
{
    private const int MaxNameTries = 200;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private sealed class CreateFailure(string message) : Exception(message);

    private sealed record ConnectionMade(long Id, string Name, SetupEntry Entry);

    /// <summary>An MCP server this move made (never a reused one): its dropped variables are written into it, and what still has no value is listed.</summary>
    private sealed record McpMade(long Id, string Name, SetupEntry Entry);

    /// <param name="checkpoint">Called after each entry is committed ("row:name") and after each Connection's secrets are written ("secret:name"); a test stops the run from there.</param>
    public LinkCreateResult Apply(LinkCreateRequest req, Action<string>? checkpoint = null)
    {
        var created = new List<LinkMade>();
        var reused = new List<LinkMade>();
        var renamed = new List<LinkRenamed>();
        var notCreated = new List<LinkNotCreated>();
        var unbound = new List<LinkUnbound>();
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        var madeConnections = new Dictionary<string, ConnectionMade>(StringComparer.Ordinal);
        var madeMcp = new List<McpMade>();

        IReadOnlyList<LinkMatchResult> matches;
        using (var c = Db.Open(connectionString)) matches = TeamLinkMatch.Match(req.Links, TeamLinks.Candidates(c));
        var matchOf = new Dictionary<string, LinkMatchResult>(StringComparer.Ordinal);
        foreach (var m in matches) matchOf.TryAdd(m.Entry.Key, m);

        foreach (var s in req.Setup.Skipped) notCreated.Add(new LinkNotCreated("", "", s.Name, s.Why));
        // the entries that are not created, each with its place in the list and its own row when it is here all the same
        var lost = new List<(int At, SetupEntry Entry, long? Here)>();
        void Not(SetupEntry e, string why, long? here = null)
        {
            lost.Add((notCreated.Count, e, here));
            notCreated.Add(new LinkNotCreated(e.Key, e.Type, e.Name, why));
        }
        // Connections first: an integration is given only a Connection that this move made, so those must be there.
        foreach (var e in req.Setup.Entries.Where(e => e.Type == TeamLinks.Connection).Concat(req.Setup.Entries.Where(e => e.Type != TeamLinks.Connection)))
        {
            if (e.NotCreated is not null) { Not(e, e.NotCreated); continue; }
            if (HiddenWhy(e) is { } hidden) { Not(e, hidden); continue; }

            // A match counts only for an entry of its own type: a key is the same text for a Connection of the manifest and an API of the setup.
            if (matchOf.TryGetValue(e.Key, out var match) && match.Entry.Type == e.Type && SameOf(match, e.Name) is { } same)
            {
                if (e.Type != TeamLinks.Connection)
                {
                    // linked to the moved team only; under another name here, the team's scripts reach it by the old one (an alias row, in the same transaction)
                    if (LinkReused(req, e, same) is not { } hereName)
                    {
                        Not(e, "it is here, but it could not be linked to this team", same.Id);
                        continue;
                    }
                    ids[e.Key] = same.Id;
                    reused.Add(new LinkMade(e.Key, e.Type, hereName, same.Id) { OnForAll = OnForAll(e.Type, same.Id) });
                    if (TeamMoveCreated.AliasKind(e.Type) is not null && !string.Equals(hereName, e.Name, StringComparison.OrdinalIgnoreCase))
                        renamed.Add(new LinkRenamed(e.Key, e.Type, e.Name, hereName));
                    continue;
                }
                ids[e.Key] = same.Id;
                reused.Add(new LinkMade(e.Key, e.Type, same.Name, same.Id));
                continue;
            }

            try
            {
                var (id, name, wasReused) = Create(req, e, madeConnections, ids, unbound);
                ids[e.Key] = id;
                if (wasReused) { reused.Add(new LinkMade(e.Key, e.Type, name, id) { OnForAll = OnForAll(e.Type, id) }); continue; }
                created.Add(new LinkMade(e.Key, e.Type, name, id));
                if (e.Type == TeamLinks.Mcp) madeMcp.Add(new McpMade(id, name, e));
                if (!string.Equals(name, e.Name, StringComparison.OrdinalIgnoreCase)) renamed.Add(new LinkRenamed(e.Key, e.Type, e.Name, name));
            }
            catch (Exception ex) when (ex is CreateFailure or ArgumentException or SqliteException)
            {
                Not(e, ex is SqliteException ? "it could not be saved here" : ex.Message);
                continue;
            }
            checkpoint?.Invoke("row:" + created[^1].Name);
        }
        WriteRefused(req);
        foreach (var (at, e, here) in lost)
            if (RefuseTaken(req, e, here) is { Count: > 0 } names) notCreated[at] = notCreated[at] with { NamesRefused = names };
        checkpoint?.Invoke("rows");

        // The rules and the send policy, for the moved team only, under the entry's name here; after every row, before the secrets.
        var rules = new List<LinkRules>();
        foreach (var e in req.Setup.Entries.Where(e => e.Type != TeamLinks.Connection && e.NotCreated is null))
        {
            var madeNow = created.FirstOrDefault(m => m.Key == e.Key);
            var made = madeNow ?? reused.FirstOrDefault(m => m.Key == e.Key);
            if (made is null) continue;
            var packageHasRules = e.Rules.Count > 0 || e.SendPolicy is not null || e.StrictRulesLeftOut || e.RulesLeftOut > 0;
            // A reused entry is always joined: the package having no rule for it does not stop the all-teams rows already here from being copied for the team.
            if (!packageHasRules && (madeNow is not null || e.Type == TeamLinks.Email)) continue;
            if (integrations is null && madeNow is null && e.Type != TeamLinks.Email) CheckNoAllTeamsRows(e, made);
            var written = TeamLinkRules.Write(integrations, req.TeamId, e, made.Id, made.Name, madeNow is not null);
            if (packageHasRules || written.Copied > 0 || written.Written > 0 || written.NotCarried.Count > 0 || written.Stricter.Count > 0 || written.EveryActionAsks || written.PolicyNotWritten is not null)
                rules.Add(written);
        }
        checkpoint?.Invoke("rules");

        var (missing, dropped, reconnect, valuesWritten) = WriteSecrets(req, madeConnections, madeMcp, checkpoint);
        return new LinkCreateResult(created, reused, renamed, notCreated, missing, unbound, reconnect, dropped, ids, rules)
        {
            ValuesWritten = valuesWritten,
        };
    }

    /// <summary>
    /// Without an <see cref="IntegrationService"/> the all-teams rows of a reused entry cannot be joined for the team, and an all-teams allow or ask
    /// would then cover calls the team's own rows never decided: the move stops, as for an ask that could not be written.
    /// </summary>
    private void CheckNoAllTeamsRows(SetupEntry e, LinkMade made)
    {
        var (table, column) = e.Type switch
        {
            TeamLinks.Cli => ("integration_rules", "integration_id"),
            TeamLinks.Mcp => ("mcp_rules", "server_id"),
            _ => ("api_rules", "api_id"),
        };
        using var c = Db.Open(connectionString);
        var row = c.Query($"SELECT pattern, decision FROM {table} WHERE {column} = $i AND team_id IS NULL AND decision IN ('allow', 'ask') ORDER BY id LIMIT 1;",
            r => (Pattern: r.GetString(0), Decision: r.GetString(1)), ("$i", made.Id)).FirstOrDefault();
        if (row.Pattern is not null) throw new LinkRuleWriteFailed(made.Name, row.Pattern, row.Decision, "the rules cannot be written here");
    }

    private bool OnForAll(string type, long id)
    {
        using var c = Db.Open(connectionString);
        return IsOnForAll(c, type, id);
    }

    /// <summary>Whether an MCP server or CLI here is on for all teams (the one switch of the two that a move leaves as it is); false for every other kind.</summary>
    private static bool IsOnForAll(SqliteConnection c, string type, long id) => type is TeamLinks.Mcp or TeamLinks.Cli
        && c.ScalarLong($"SELECT count(*) FROM {TeamMoveCreated.TableOf(type)} WHERE id = $i AND enabled_all = 1;", ("$i", id)) > 0;

    // ------------------------------------------------------------------ the checks before any row is made

    /// <summary>Hidden characters in anything a row would hold: the reader checked once, the target checks again before a row is made.</summary>
    private static string? HiddenWhy(SetupEntry e)
    {
        IEnumerable<string?> Texts()
        {
            yield return e.Name; yield return e.BaseUrl; yield return e.DocsUrl; yield return e.SpecUrl; yield return e.Title;
            yield return e.Command; yield return e.Url; yield return e.AuthHeader; yield return e.Transport; yield return e.ConnectionKind;
            foreach (var a in e.Args.Concat(e.Calls).Concat(e.KindCalls)) yield return a;
            foreach (var f in e.Fields.Concat(e.Env)) { yield return f.Key; yield return f.Label; yield return f.Value; }
            foreach (var a in e.Actions) { yield return a.Path; yield return a.Method; yield return a.Route; yield return a.Summary; yield return a.Tag; yield return a.Scopes; }
            foreach (var s in Strings(e.Auth)) yield return s;
        }
        return Texts().Any(TeamLinkSetup.HasHiddenCharacters) || TeamLinkSetup.ShowsNothing(e.Name) ? TeamLinkSetup.HiddenCharactersWhy : null;
    }

    private static IEnumerable<string> Strings(JsonNode? node)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var s): yield return s; break;
            case JsonObject o: foreach (var (k, n) in o) { yield return k; foreach (var s in Strings(n)) yield return s; } break;
            case JsonArray a: foreach (var n in a) foreach (var s in Strings(n)) yield return s; break;
        }
    }

    // ------------------------------------------------------------------ one entry

    private (long Id, string Name, bool Reused) Create(LinkCreateRequest req, SetupEntry e, Dictionary<string, ConnectionMade> madeConnections, Dictionary<string, long> ids, List<LinkUnbound> unbound)
    {
        switch (e.Type)
        {
            case TeamLinks.Connection: return CreateConnection(req, e, madeConnections);
            case TeamLinks.Api or TeamLinks.Website: return CreateApi(req, e, madeConnections, ids, unbound);
            case TeamLinks.Email: return CreateMailbox(req, e, madeConnections, ids, unbound);
            case TeamLinks.Mcp: return CreateMcp(req, e, madeConnections, ids, unbound);
            case TeamLinks.Cli: return CreateCli(req, e);
            default: throw new CreateFailure("its kind is not known here");
        }
    }

    private (long Id, string Name, bool Reused) CreateConnection(LinkCreateRequest req, SetupEntry e, Dictionary<string, ConnectionMade> madeConnections)
    {
        var kind = e.ConnectionKind ?? "secret";
        var fields = e.Fields.Select(f => new ConnectionField(f.Key, f.Label.Length > 0 ? f.Label : f.Key, f.Secret, f.Secret ? null : f.Open ? "" : f.Value ?? "")).ToList();
        var open = e.Fields.Where(f => f.Open && !f.Secret).Select(f => f.Key).ToList();
        if (kind == EmailConnection.Kind && open.Count == 0) CheckMailboxFields(e);
        var (id, name, _) = MakeEntry(req, e, Suffix, WithoutValue(e.Fields), (c, tx, n) =>
        {
            var made = connections.CreateForMove(tx, req.MoveId, n, kind, fields);
            return made is null ? null : (made.Value.Id, made.Value.Uid);
        });
        madeConnections[e.Key] = new ConnectionMade(id, name, e);
        connections.Changed?.Invoke();
        return (id, name, false);
    }

    /// <summary>The settings of an email Connection as a save by hand checks them (only when no field was left open).</summary>
    private static void CheckMailboxFields(SetupEntry e)
    {
        string? V(string key) => e.Fields.FirstOrDefault(f => f.Key == key)?.Value;
        try
        {
            EmailConnection.Settings(V(EmailConnection.AddressKey), V(EmailConnection.ImapHostKey), EmailConnection.ParsePort(V(EmailConnection.ImapPortKey)),
                V(EmailConnection.SmtpHostKey), EmailConnection.ParsePort(V(EmailConnection.SmtpPortKey)), V(EmailConnection.UserKey));
        }
        catch (ArgumentException ex) { throw new CreateFailure(ex.Message); }
    }

    /// <summary>The checks of a save by hand for an API or website that need no row: an absolute http or https address with a host, and nothing more. Answers the sign-in text.</summary>
    private static string? CheckApi(SetupEntry e)
    {
        var website = e.Type == TeamLinks.Website;
        if (!IntegrationService.IsWebAddress(e.BaseUrl)) throw new CreateFailure(website ? "the site's address must be a full web address starting with http:// or https://" : "the service URL must be a full web address starting with http:// or https://");
        if (e.DocsUrl is { Length: > 0 } && !IntegrationService.IsWebAddress(e.DocsUrl)) throw new CreateFailure("the documentation link must be a full web address starting with http:// or https://");
        return AuthText(e.Auth);
    }

    private (long Id, string Name, bool Reused) CreateApi(LinkCreateRequest req, SetupEntry e, Dictionary<string, ConnectionMade> madeConnections, Dictionary<string, long> ids, List<LinkUnbound> unbound)
    {
        var website = e.Type == TeamLinks.Website;
        var auth = CheckApi(e);
        var connectionId = ConnectionOf(e, madeConnections, ids, unbound, k => ConnectionFits(e.Type, k));
        var kindText = website ? "website" : "http";
        var (id, name, _) = MakeEntry(req, e, SuffixForApi, [], (c, tx, n) =>
        {
            var now = Now();
            c.Exec(tx, "INSERT INTO apis (name, kind, base_url, docs_url, spec_url, title, connection_id, auth, created_at, updated_at) VALUES ($n, $k, $b, $d, $s, $t, $c, $a, $now, $now);",
                ("$n", n), ("$k", kindText), ("$b", e.BaseUrl), ("$d", e.DocsUrl), ("$s", e.SpecUrl), ("$t", e.Title), ("$c", connectionId), ("$a", auth), ("$now", now));
            var apiId = c.ScalarLong(tx, "SELECT last_insert_rowid();");
            foreach (var a in e.Actions)
                c.Exec(tx, """
                    INSERT OR IGNORE INTO api_commands (api_id, path, summary, method, route, tag, params, class, class_source, class_reason, origin, first_seen_at, last_seen_at, scopes)
                    VALUES ($i, $p, $s, $m, $r, $t, $x, $c, 'none', 'carried by a team move', 'discovered', $now, $now, $sc);
                    """, ("$i", apiId), ("$p", a.Path), ("$s", a.Summary), ("$m", a.Method), ("$r", a.Route), ("$t", a.Tag), ("$x", a.Params.ToJsonString()), ("$c", a.Class), ("$now", now),
                    ("$sc", a.Scopes.Length > 0 ? a.Scopes : null));
            c.Exec(tx, "INSERT OR IGNORE INTO api_teams (api_id, team_id) VALUES ($i, $t);", ("$i", apiId), ("$t", req.TeamId));
            return (apiId, null);
        });
        return (id, name, false);
    }

    private (long Id, string Name, bool Reused) CreateMailbox(LinkCreateRequest req, SetupEntry e, Dictionary<string, ConnectionMade> madeConnections, Dictionary<string, long> ids, List<LinkUnbound> unbound)
    {
        var connectionId = ConnectionOf(e, madeConnections, ids, unbound, k => ConnectionFits(e.Type, k));
        var (id, name, _) = MakeEntry(req, e, Suffix, [], (c, tx, n) =>
        {
            if (n.Length > 80) throw new CreateFailure("the name is at most 80 characters, without control characters");
            c.Exec(tx, "INSERT INTO email_integrations (name, connection_id, enabled_all, created_at, updated_at) VALUES ($n, $c, 0, $now, $now);", ("$n", n), ("$c", connectionId), ("$now", Now()));
            var emailId = c.ScalarLong(tx, "SELECT last_insert_rowid();");
            c.Exec(tx, "INSERT OR IGNORE INTO email_integration_teams (email_id, team_id) VALUES ($i, $t);", ("$i", emailId), ("$t", req.TeamId));
            return (emailId, null);
        });
        return (id, name, false);
    }

    private (long Id, string Name, bool Reused) CreateMcp(LinkCreateRequest req, SetupEntry e, Dictionary<string, ConnectionMade> madeConnections, Dictionary<string, long> ids, List<LinkUnbound> unbound)
    {
        var remote = e.Transport == "http";
        var (command, args, env, url, authText) = McpParts(e);
        var connectionId = ConnectionOf(e, madeConnections, ids, unbound, k => ConnectionFits(e.Type, k));
        // The name rule of a save by hand has no room for " (2)": a taken name gets "-2".
        var (id, name, _) = MakeEntry(req, e, McpSuffix, WithoutValue(e.Env), (c, tx, n) =>
        {
            c.Exec(tx, "INSERT INTO mcp_servers (name, command, args, transport, url, auth, env, connection_id, created_at, updated_at) VALUES ($n, $c, $a, $t, $u, $au, $e, $cid, $now, $now);",
                ("$n", n), ("$c", command), ("$a", args), ("$t", remote ? "http" : "stdio"), ("$u", url), ("$au", authText), ("$e", env), ("$cid", connectionId), ("$now", Now()));
            return (c.ScalarLong(tx, "SELECT last_insert_rowid();"), null);
        });
        return (id, name, false);
    }

    private static string McpSuffix(string n, int i) => n + "-" + i.ToString(CultureInfo.InvariantCulture);

    /// <summary>The checks of a save by hand for an MCP server that need no row, and the parts of its row.</summary>
    private static (string Command, string Args, string Env, string? Url, string? AuthText) McpParts(SetupEntry e)
    {
        var remote = e.Transport == "http";
        string command = "", args = "[]", env = "[]";
        string? url = null, authText = null;
        try
        {
            IntegrationService.CheckMcpName(e.Name);
            if (remote)
            {
                url = IntegrationService.CheckMcpAddress(e.Url);
                var (type, header) = IntegrationService.CheckMcpAuth(e.AuthType, e.AuthHeader);
                authText = IntegrationService.McpAuthText(type, header);
            }
            else
            {
                command = (e.Command ?? "").Trim();
                if (command.Length == 0) throw new ArgumentException("give the command that starts the server, e.g. npx");
                args = new JsonArray(e.Args.Select(a => (JsonNode?)a).ToArray()).ToJsonString();
                var vars = new List<(string Name, string? Value, bool Secret)>();
                foreach (var v in e.Env)
                {
                    if (!IntegrationService.IsEnvName(v.Key)) throw new ArgumentException($"'{v.Key}' is not an environment variable name");
                    if (vars.Any(x => string.Equals(x.Name, v.Key, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException($"{v.Key} is listed twice");
                    vars.Add((v.Key, v.Secret ? null : v.Open ? "" : v.Value ?? "", v.Secret));
                }
                env = IntegrationService.McpEnvText(vars);
            }
        }
        catch (ArgumentException ex) { throw new CreateFailure(ex.Message); }
        return (command, args, env, url, authText);
    }

    private (long Id, string Name, bool Reused) CreateCli(LinkCreateRequest req, SetupEntry e)
    {
        var name = CheckCliName(e);
        // A CLI is found by its command name: a row of that name is the same program, never a second one under another name.
        using (var c = Db.Open(connectionString))
            if (c.Query("SELECT id, name FROM integrations WHERE name = $n;", r => (Id: r.GetInt64(0), Name: r.GetString(1)), ("$n", name)).FirstOrDefault() is { Name: not null } have)
                return (have.Id, have.Name, true);
        // no path, not linked, not enabled: nothing is started or looked at
        var (id, made, _) = MakeEntry(req, e, (n, i) => throw new CreateFailure("a CLI of that name is already here"), [], (c, tx, n) =>
        {
            c.Exec(tx, "INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', $n, 0, $now, $now);", ("$n", n), ("$now", Now()));
            return (c.ScalarLong(tx, "SELECT last_insert_rowid();"), null);
        }, name);
        return (id, made, false);
    }

    // ------------------------------------------------------------------ naming and the one transaction

    private static string Suffix(string name, int n) => name + " (" + n.ToString(CultureInfo.InvariantCulture) + ")";

    /// <summary>
    /// An API's or website's tool name is made from its name with every character that is not a letter or digit turned into an underscore, and a save
    /// by hand refuses a name that gives two underscores in a row: "Twilio (2)" would be "twilio__2_". A taken name gets " 2", " 3" (tool "api_twilio_2").
    /// </summary>
    private static string SuffixForApi(string name, int n) => name + " " + n.ToString(CultureInfo.InvariantCulture);

    private string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>
    /// The fields or variables that are not secret and are made without a value: left open by the cleaning, or empty or only spaces in the package. The
    /// checklist asks the person to type them, so the record takes them by name only: a value typed later is not a change of the entry.
    /// </summary>
    private static List<string> WithoutValue(IEnumerable<SetupField> fields) =>
        [.. fields.Where(f => !f.Secret && (f.Open || string.IsNullOrWhiteSpace(f.Value))).Select(f => f.Key)];

    /// <summary>
    /// Makes the row and its <c>move_created</c> record in one transaction, under the first free name ("name", then "name (2)", "name (3)"...). The names of
    /// the integrations (APIs, websites, mailboxes, MCP servers, CLIs) share one list; a Connection's name is only checked against the Connections.
    /// An API or mailbox gets its alias rows for the moved team in the same transaction (<see cref="WriteAliases"/>).
    /// </summary>
    private (long Id, string Name, byte[]? Uid) MakeEntry(LinkCreateRequest req, SetupEntry e, Func<string, int, string> suffix, IReadOnlyCollection<string> open,
        Func<SqliteConnection, SqliteTransaction, string, (long Id, byte[]? Uid)?> insert, string? firstName = null)
    {
        for (var n = 1; n <= MaxNameTries; n++)
        {
            var name = n == 1 ? firstName ?? e.Name : suffix(firstName ?? e.Name, n);
            using var c = Db.Open(connectionString);
            using var tx = c.BeginTransaction();
            // The write lock first: the name is checked and used under it, so nobody can take it in between.
            c.Exec(tx, "UPDATE move_created SET id = id WHERE id = -1;");
            if (NameTaken(c, tx, e.Type, name, null)) continue;
            (long Id, byte[]? Uid)? row;
            try { row = insert(c, tx, name); }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19 && !NameFree(c, tx, e.Type, name)) { continue; }
            if (row is null) continue;
            var fingerprint = TeamMoveCreated.Fingerprint(c, tx, e.Type, row.Value.Id, open) ?? throw new InvalidOperationException("the entry is not there");
            TeamMoveCreated.Record(c, tx, req.MoveId, e.Type, row.Value.Id, row.Value.Uid, name, Now(), fingerprint, open);
            WriteAliases(c, tx, req, e, row.Value.Id, name);
            tx.Commit();
            return (row.Value.Id, name, row.Value.Uid);
        }
        throw new CreateFailure("no free name was found for it");
    }

    /// <summary>
    /// Whether <paramref name="name"/> is taken for an entry of this type (the next one is tried), and the refusals that no other name would cure
    /// (<see cref="CreateFailure"/>). The one rule of <see cref="Apply"/> and of <see cref="TeamLinkPreview"/>. <paramref name="reserved"/>: names that
    /// entries of the same package would take, which are not rows yet (null: none).
    /// </summary>
    internal static bool NameTaken(SqliteConnection c, SqliteTransaction? tx, string type, string name, IReadOnlyCollection<(string Type, string Name)>? reserved)
    {
        if (!NameFree(c, tx, type, name)) return true;
        if (reserved is not null && reserved.Any(r => (r.Type == TeamLinks.Connection) == (type == TeamLinks.Connection) && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase))) return true;
        if (type is TeamLinks.Api or TeamLinks.Website)
        {
            if (name.Length > 60) throw new CreateFailure("the name is too long (60 characters at most)");
            var prefix = type == TeamLinks.Website ? IntegrationService.WebsiteToolPrefix : IntegrationService.ApiToolPrefix;
            if ((prefix + IntegrationService.ToolName(name)).Contains("__", StringComparison.Ordinal))
                throw new CreateFailure($"'{name}' would give agents a tool name with two underscores in a row, which are kept for MCP servers' tools");
            if (ToolClash(c, tx, type, name)) return true;
            var tool = IntegrationService.ToolName(name);
            if (reserved is not null && reserved.Any(r => (r.Type == type && IntegrationService.ToolName(r.Name) == tool) || (r.Type == TeamLinks.Cli && IntegrationService.ToolName(r.Name) == prefix + tool))) return true;
        }
        if (type == TeamLinks.Email && name.Length > 80) throw new CreateFailure("the name is at most 80 characters, without control characters");
        return false;
    }

    private static bool NameFree(SqliteConnection c, SqliteTransaction? tx, string type, string name)
    {
        if (type == TeamLinks.Connection) return c.ScalarLong(tx, "SELECT count(*) FROM connections WHERE name = $n;", ("$n", name)) == 0;
        return c.ScalarLong(tx, """
            SELECT (SELECT count(*) FROM apis WHERE name = $n) + (SELECT count(*) FROM email_integrations WHERE name = $n)
                 + (SELECT count(*) FROM mcp_servers WHERE name = $n) + (SELECT count(*) FROM integrations WHERE name = $n);
            """, ("$n", name)) == 0;
    }

    /// <summary>Another API (or website) or a CLI that agents would already see under the same tool name.</summary>
    private static bool ToolClash(SqliteConnection c, SqliteTransaction? tx, string type, string name)
    {
        var website = type == TeamLinks.Website;
        var prefix = website ? IntegrationService.WebsiteToolPrefix : IntegrationService.ApiToolPrefix;
        var tool = IntegrationService.ToolName(name);
        foreach (var other in c.Query(tx, "SELECT name FROM apis WHERE kind = $k;", r => r.GetString(0), ("$k", website ? "website" : "http")))
            if (IntegrationService.ToolName(other) == tool) return true;
        foreach (var other in c.Query(tx, "SELECT name FROM integrations;", r => r.GetString(0)))
            if (IntegrationService.ToolName(other) == prefix + tool) return true;
        return false;
    }

    // ------------------------------------------------------------------ the Connection an integration gets, the sign-in it carries

    /// <summary>Whether a Connection of this kind is one an integration of this type accepts.</summary>
    internal static bool ConnectionFits(string type, string connectionKind) => type switch
    {
        TeamLinks.Website => connectionKind == "website",
        TeamLinks.Api => connectionKind is not ("website" or EmailConnection.Kind),
        TeamLinks.Email => connectionKind == EmailConnection.Kind,
        _ => connectionKind is not ("website" or EmailConnection.Kind),
    };

    /// <summary>The checks of a save by hand that need no row and no name, for any kind (the ones <see cref="Create"/> makes first).</summary>
    internal static void CheckEntry(SetupEntry e)
    {
        switch (e.Type)
        {
            case TeamLinks.Connection:
                if ((e.ConnectionKind ?? "secret") == EmailConnection.Kind && !e.Fields.Any(f => f.Open && !f.Secret)) CheckMailboxFields(e);
                break;
            case TeamLinks.Api or TeamLinks.Website: CheckApi(e); break;
            case TeamLinks.Email: break;
            case TeamLinks.Mcp: McpParts(e); break;
            case TeamLinks.Cli: CheckCliName(e); break;
            default: throw new CreateFailure("its kind is not known here");
        }
    }

    private static string CheckCliName(SetupEntry e)
    {
        try { return IntegrationService.CheckCliName(e.Name); }
        catch (ArgumentException ex) { throw new CreateFailure(ex.Message); }
    }

    /// <summary>
    /// The Connection an integration is given: only one this move made (never one that was here before), and of a kind the integration accepts. Else
    /// none, and the entry is listed as unbound.
    /// </summary>
    private long? ConnectionOf(SetupEntry e, Dictionary<string, ConnectionMade> madeConnections, Dictionary<string, long> ids, List<LinkUnbound> unbound, Func<string, bool> kindFits)
    {
        if (e.Connection is not { } key) return null;
        if (madeConnections.TryGetValue(key, out var made) && ids.TryGetValue(key, out var id) && kindFits(made.Entry.ConnectionKind ?? "secret")) return id;
        unbound.Add(new LinkUnbound(e.Key, e.Type, e.Name, key));
        return null;
    }

    private static string? AuthText(JsonObject? auth)
    {
        if (auth is null) return null;
        // An address in the sign-in description (an authorize or token address) is checked like any other address.
        foreach (var s in Strings(auth).Where(s => s.Contains("://", StringComparison.Ordinal)))
            if (!IntegrationService.IsWebAddress(s)) throw new CreateFailure("its sign-in names an address that is not a web address");
        var text = auth.ToJsonString();
        if (text.Length > 16 * 1024) throw new CreateFailure("its sign-in description is too long");
        return text;
    }

    /// <summary>The candidate that is <c>same</c>; with several, the one called what the package calls it comes first (the candidates are already in a fixed order).</summary>
    private static LinkCandidateMatch? SameOf(LinkMatchResult match, string name)
    {
        var sames = match.Candidates.Where(c => c.Match == TeamLinkMatch.Same).ToList();
        return sames.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)) ?? sames.FirstOrDefault();
    }

    /// <summary>
    /// Links a reused API, website or mailbox to the moved team, and gives the team the alias rows for the names its scripts call it by
    /// (<see cref="WriteAliases"/>), in one transaction. Returns the entry's name here, or null when it could not be written. A CLI and an MCP server are never linked by
    /// the move: they are not touched and keep their name.
    /// </summary>
    private string? LinkReused(LinkCreateRequest req, SetupEntry e, LinkCandidateMatch same)
    {
        var (table, link) = e.Type switch
        {
            TeamLinks.Api or TeamLinks.Website => ("apis", "INSERT OR IGNORE INTO api_teams (api_id, team_id) VALUES ($i, $t);"),
            TeamLinks.Email => ("email_integrations", "INSERT OR IGNORE INTO email_integration_teams (email_id, team_id) VALUES ($i, $t);"),
            _ => (null, null),   // a CLI and an MCP server are never linked by the move
        };
        if (table is null || link is null) return same.Name;
        try
        {
            using var c = Db.Open(connectionString);
            using var tx = c.BeginTransaction();
            var here = c.Query(tx, $"SELECT name FROM {table} WHERE id = $i;", r => r.GetString(0), ("$i", same.Id)).FirstOrDefault();
            if (here is null) return null;
            c.Exec(tx, link, ("$i", same.Id), ("$t", req.TeamId));
            WriteAliases(c, tx, req, e, same.Id, here);
            tx.Commit();
            return here;
        }
        catch (SqliteException) { return null; }
    }

    /// <summary>
    /// Gives the moved team an alias row for each name that led its scripts to this entry (<see cref="SetupEntry.Calls"/>) and would not lead here to it:
    /// a name that is not the entry's here, and its own name when a script that writes it without a kind would get an entry of the other kind. An entry
    /// that no name led to gets none, also under another name. A name that led to it only with its kind (<see cref="SetupEntry.KindCalls"/>) gets a row
    /// that is kind_only, and none when it is the entry's name here. A row of another entry is never changed.
    /// </summary>
    private void WriteAliases(SqliteConnection c, SqliteTransaction tx, LinkCreateRequest req, SetupEntry e, long id, string name)
    {
        if (TeamMoveCreated.AliasKind(e.Type) is not { } kind) return;
        foreach (var (call, kindOnly) in NamesOf(e))
        {
            if (TeamLinkSetup.NameKey(call) == TeamLinkSetup.NameKey(name) && (kindOnly || !OtherKindHas(c, tx, req, kind, call))) continue;
            c.Exec(tx, """
                INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, kind_only, created_at) VALUES ($t, $a, $k, $i, 0, $o, $now)
                ON CONFLICT (team_id, alias, kind) DO UPDATE SET target_id = excluded.target_id, removed = 0, kind_only = excluded.kind_only WHERE integration_aliases.removed = 1;
                """, ("$t", req.TeamId), ("$a", call), ("$k", kind), ("$i", id), ("$o", kindOnly ? 1 : 0), ("$now", Now()));
        }
    }

    /// <summary>Every name that led the team's scripts to the entry, and whether only when it was written with its kind.</summary>
    private static IEnumerable<(string Name, bool KindOnly)> NamesOf(SetupEntry e) => e.Calls.Select(n => (n, false)).Concat(e.KindCalls.Select(n => (n, true)));

    /// <summary>
    /// Whether a name without a kind can reach the other kind first: for a mailbox, an API of the package that has the name (it may get an alias, which
    /// comes before a mailbox's own name); for an API, a mailbox here of that name.
    /// </summary>
    private static bool OtherKindHas(SqliteConnection c, SqliteTransaction tx, LinkCreateRequest req, string kind, string name) => kind == "email"
        ? req.Setup.Entries.Any(o => TeamMoveCreated.AliasKind(o.Type) == "api" && o.Calls.Any(n => TeamLinkSetup.NameKey(n) == TeamLinkSetup.NameKey(name)))
        : c.ScalarLong(tx, "SELECT count(*) FROM email_integrations WHERE name = $n COLLATE NOCASE;", ("$n", name)) > 0;

    /// <summary>The names the team's scripts were refused by on the old computer are refused here too, and never read as another entry of that name.</summary>
    private void WriteRefused(LinkCreateRequest req)
    {
        if (req.Setup.Refused.Count == 0) return;
        using var c = Db.Open(connectionString);
        using var tx = c.BeginTransaction();
        foreach (var r in req.Setup.Refused)
            c.Exec(tx, "INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, kind_only, created_at) VALUES ($t, $a, $k, NULL, 1, $o, $now) ON CONFLICT (team_id, alias, kind) DO NOTHING;",
                ("$t", req.TeamId), ("$a", r.Name), ("$k", r.Kind), ("$o", r.KindOnly ? 1 : 0), ("$now", Now()));
        tx.Commit();
    }

    /// <summary>
    /// Refuses the moved team each name of an entry that was not created when another API, website or mailbox here has that name: the team's scripts
    /// would call that one instead. Both kinds count, because a name written without a kind can reach either; for a name that led to it only with its
    /// kind, the same kind alone counts and only that way of writing it is refused. A name that nothing here has gets no
    /// row, so the entry can be added by hand under it. <paramref name="here"/>: the entry's own row, which is not another entry. Answers the names, as they are refused.
    /// </summary>
    private List<string> RefuseTaken(LinkCreateRequest req, SetupEntry e, long? here)
    {
        var names = new List<string>();
        if (TeamMoveCreated.AliasKind(e.Type) is not { } kind || e.Calls.Count + e.KindCalls.Count == 0) return names;
        using var c = Db.Open(connectionString);
        using var tx = c.BeginTransaction();
        foreach (var (call, kindOnly) in NamesOf(e))
            if (c.Exec(tx, """
                INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, kind_only, created_at)
                SELECT $t, $a, $k, NULL, 1, $o, $now
                WHERE EXISTS (SELECT 1 FROM apis WHERE name = $a COLLATE NOCASE AND NOT ($k = 'api' AND id IS $h) AND ($o = 0 OR $k = 'api'))
                   OR EXISTS (SELECT 1 FROM email_integrations WHERE name = $a COLLATE NOCASE AND NOT ($k = 'email' AND id IS $h) AND ($o = 0 OR $k = 'email'))
                ON CONFLICT (team_id, alias, kind) DO NOTHING;
                """, ("$t", req.TeamId), ("$a", call), ("$k", kind), ("$h", here), ("$o", kindOnly ? 1 : 0), ("$now", Now())) > 0) names.Add(kindOnly ? kind + ":" + call : call);
        tx.Commit();
        return names;
    }

    // ------------------------------------------------------------------ the secrets

    private (List<LinkMissing> Missing, List<string> Dropped, List<string> NeedsReconnect, int Written) WriteSecrets(LinkCreateRequest req, Dictionary<string, ConnectionMade> madeConnections,
        List<McpMade> madeMcp, Action<string>? checkpoint)
    {
        var missing = new List<LinkMissing>();
        var reconnect = new List<string>();
        var written = 0;
        var used = new HashSet<SecretItem>();
        var items = req.Secrets ?? [];
        foreach (var (key, made) in madeConnections)
        {
            var e = made.Entry;
            if (e.ConnectionKind == "oauth") { reconnect.Add(made.Name); continue; }   // a sign-in is never copied: it is done again here
            var secretKeys = e.Fields.Where(f => f.Secret).Select(f => f.Key).ToList();
            var openKeys = e.Fields.Where(f => f.Open && !f.Secret).Select(f => f.Key).ToList();
            var mine = items.Where(i => i.Kind == SecretItem.ConnectionKind && string.Equals(i.Name, e.Name, StringComparison.OrdinalIgnoreCase) && i.Value.Length > 0).ToList();
            var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var i in mine)
            {
                if (secretKeys.Contains(i.Ref, StringComparer.Ordinal)) { secrets[i.Ref] = i.Value; used.Add(i); }
                else if (openKeys.Contains(i.Ref, StringComparer.Ordinal)) { values[i.Ref] = i.Value; used.Add(i); }   // a value the cleaning dropped
            }
            if (secrets.Count > 0 || values.Count > 0)
            {
                try
                {
                    var fields = e.Fields.Select(f => new ConnectionField(f.Key, f.Label.Length > 0 ? f.Label : f.Key, f.Secret, f.Secret ? null : values.TryGetValue(f.Key, out var v) ? v : f.Open ? "" : f.Value ?? "")).ToList();
                    connections.Save(made.Id, made.Name, fields, secrets);
                }
                catch (Exception ex) when (ex is ArgumentException or CredentialStoreException)
                {
                    secrets.Clear();
                    values.Clear();
                }
                checkpoint?.Invoke("secret:" + made.Name);
            }
            var stillSecret = secretKeys.Where(k => !secrets.ContainsKey(k)).ToList();
            var stillOpen = openKeys.Where(k => !values.ContainsKey(k)).ToList();
            if (stillSecret.Count > 0 || stillOpen.Count > 0) missing.Add(new LinkMissing(key, made.Name, stillSecret, stillOpen));
            written += secrets.Count + values.Count;
        }
        // The variables of the MCP servers this move made: a value the cleaning dropped is written into the row (never into a reused server); a variable
        // that still has no value, secret or not, is listed as missing.
        foreach (var made in madeMcp.Where(m => m.Entry.Transport != "http"))
        {
            var e = made.Entry;
            var mine = items.Where(i => i.Kind == SecretItem.McpEnvKind && string.Equals(i.Name, e.Name, StringComparison.OrdinalIgnoreCase) && i.Value.Length > 0).ToList();
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var i in mine.Where(i => e.Env.Any(v => v.Open && !v.Secret && v.Key == i.Ref))) { values[i.Ref] = i.Value; used.Add(i); }
            if (values.Count > 0)
            {
                try
                {
                    var env = IntegrationService.McpEnvText(e.Env.Select(v => (v.Key, v.Secret ? null : values.TryGetValue(v.Key, out var x) ? x : v.Open ? "" : v.Value ?? "", v.Secret)));
                    using var c = Db.Open(connectionString);
                    c.Exec("UPDATE mcp_servers SET env = $e WHERE id = $i;", ("$e", env), ("$i", made.Id));
                }
                catch (SqliteException) { values.Clear(); }
            }
            written += values.Count;
            // A secret variable's value is a field of the server's Connection (McpEnvFor reads it there): it is missing at the server only when
            // the move made no Connection for the server, or that Connection has no field of that name. A field the Connection has without a value is listed there.
            var connection = e.Connection is { } ck && madeConnections.TryGetValue(ck, out var own) ? own.Entry : null;
            var stillSecret = e.Env.Where(v => v.Secret && connection?.Fields.Any(f => string.Equals(f.Key, v.Key, StringComparison.Ordinal)) != true).Select(v => v.Key).ToList();
            var stillOpen = e.Env.Where(v => v.Open && !v.Secret && !values.ContainsKey(v.Key)).Select(v => v.Key).ToList();
            if (stillSecret.Count > 0 || stillOpen.Count > 0) missing.Add(new LinkMissing(e.Key, made.Name, stillSecret, stillOpen));
        }
        // A secret for a Connection that was neither made nor reused is dropped; so is one for a reused Connection (it is never written) or a sign-in.
        var dropped = items.Where(i => !used.Contains(i)).Select(i => i.Label).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (missing, dropped, reconnect, written);
    }
}
