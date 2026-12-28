using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;

namespace Yawble.Core.Teams;

/// <summary>
/// The items a move that creates writes after <see cref="TeamLinkCreate.Apply"/>: something still to do on this computer for an entry the move made or
/// reused. Each is tied to the row's id (in the item's one named field), checked again on each read, and shows what the row says now: the address or
/// command is read from the row at each read, whole, and is never stored. No value of a secret or of a field is ever in an item.
/// </summary>
public sealed partial class TeamReadyChecklist
{
    /// <summary>
    /// Subjects of the items a move that creates writes, in the kinds there are: <c>secret</c> (a Connection made with fields that have no value, or an MCP
    /// server's own variables), <c>signIn</c> (a sign-in to do again) and <c>programWaiting</c> (a program that asks before each run). An MCP server or CLI
    /// that is off for the team is a <c>notLinked</c> item of its sort (<see cref="McpSort"/>, <see cref="CliSort"/>) marked with <see cref="MoveMark"/>.
    /// A mailbox that no Test has proved on this computer is a <c>notTested</c> item, tied to its email Connection.
    /// </summary>
    public const string MadeConnection = "madeConnection", MadeSignIn = "madeSignIn", MadeMcpEnv = "madeMcpEnv", AsksEachRun = "asksEachRun", MadeMailbox = "madeMailbox";

    /// <summary>The link entry of a notLinked item that a move that creates wrote: only it gets the command read from the row.</summary>
    internal const string MoveMark = "{\"move\":true}";

    /// <summary>
    /// The link entry of an item about fields or variables: <see cref="MoveMark"/> with the names of the plain ones the move left open. Another plain one
    /// without a value had none on the old computer either, so nothing waits for it.
    /// </summary>
    private static string OpenMark(IEnumerable<string> open) => new JsonObject { ["move"] = true, ["open"] = new JsonArray([.. open.Select(o => (JsonNode?)o)]) }.ToJsonString();

    /// <summary>Whether the item waits for a plain field that has no value. An item written before the open ones were kept with it cannot tell: it waits for each.</summary>
    private static Func<string, bool> WaitsFor(ReadyItem item)
    {
        JsonNode? mark = null;
        try { mark = item.LinkEntry.Length == 0 ? null : JsonNode.Parse(item.LinkEntry); }
        catch (JsonException) { /* as an item without the names */ }
        if (mark is not JsonObject o || o["open"] is not JsonArray list) return _ => true;
        var open = list.Select(TextOf).ToHashSet(StringComparer.Ordinal);
        return open.Contains;
    }

    private static bool IsMoveSubject(string subject) => subject is MadeConnection or MadeSignIn or MadeMcpEnv or AsksEachRun or MadeMailbox;

    /// <summary>
    /// Whether <paramref name="item"/> is the open item of a value that the Connection of <paramref name="mailbox"/> lacks. One that offers to keep the
    /// value that is here lacks none.
    /// </summary>
    private static bool LacksValueOf(ReadyItem item, ReadyItem mailbox) => item.Kind == Secret && (item.Subject == MadeConnection
        ? item.NamedFields.SequenceEqual(mailbox.NamedFields)
        : IsConnectionSubject(item.Subject) && item.Detail?.ContainsKey("keepable") != true && string.Equals(item.Name, mailbox.Name, StringComparison.OrdinalIgnoreCase));

    private static ReadyItem Mine(string kind, string name, string subject, long id, string linkEntry = "") =>
        new(kind, name, "", "", subject, [id.ToString(CultureInfo.InvariantCulture)], linkEntry);

    /// <summary>
    /// Adds items to the team's checklist (the ones already there stay), and takes off the name-based "set up Connection" item of each Connection in
    /// <paramref name="replacesConnections"/>: the move made that Connection, so its one thing to do is the item written here. The "choose what it is linked to" item
    /// of each entry key in <paramref name="replacesLinkKeys"/> goes too: the move made or reused that entry, so there is nothing left to choose.
    /// </summary>
    public void Add(long teamId, IEnumerable<ReadyItem> items, IEnumerable<string> replacesConnections, IEnumerable<string> replacesLinkKeys)
    {
        var replaced = new HashSet<string>(replacesConnections, StringComparer.OrdinalIgnoreCase);
        var now = _clock.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var keys = new HashSet<string>(replacesLinkKeys, StringComparer.Ordinal);
        var old = Stored(teamId).Where(i => (i.Kind == Secret && IsConnectionSubject(i.Subject) && replaced.Contains(i.Name))
            || (i.Kind == NotLinked && i.Subject == LinkSubject && keys.Contains(i.Name))).ToList();
        using var c = Db.Open(Cs);
        c.InTransaction(tx =>
        {
            foreach (var i in old)
                c.Exec(tx, "DELETE FROM team_ready_items WHERE team_id = $t AND kind = $k AND name = $n AND subject = $s;",
                    ("$t", teamId), ("$k", StoredKind(i)), ("$n", i.Name), ("$s", StoredSubject(i)));
            foreach (var i in items)
                c.Exec(tx, """
                    INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at, link_entry) VALUES ($t, $k, $n, $s, $f, $x, $at, $e)
                    ON CONFLICT (team_id, kind, name, subject) DO UPDATE SET fails = excluded.fails, fix = excluded.fix, link_entry = excluded.link_entry;
                    """, ("$t", teamId), ("$k", StoredKind(i)), ("$n", i.Name), ("$s", StoredSubject(i)), ("$f", i.Fails), ("$x", i.Fix), ("$at", now), ("$e", i.LinkEntry));
        });
    }

    /// <summary>
    /// What a move that made or reused these entries leaves to do, written to the team's checklist: a Connection with fields that have no value, an MCP
    /// server's variables, a sign-in to do again, an MCP server or CLI that is not on for the team, a mailbox that is not tested here (its Connection's
    /// status is only read: nothing is opened or called), and a program that asks before each run. An item that
    /// is not open now is not written. A part that fails is logged by the entry's name and left out; the move goes on. Answers the items written.
    /// </summary>
    internal IReadOnlyList<ReadyItem> WriteMoveItems(long teamId, SetupData setup, LinkCreateResult made, Action<string> log)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in setup.Entries) types.TryAdd(e.Key, e.Type);
        var items = new List<ReadyItem>();
        void Part(string name, Action work)
        {
            try { work(); }
            catch (Exception e) when (e is not OutOfMemoryException) { log($"the Ready data of '{name}' was not written ({e.GetType().Name})"); }
        }

        foreach (var m in made.Missing)
            Part(m.Name, () =>
            {
                if (!made.Ids.TryGetValue(m.Key, out var id) || !types.TryGetValue(m.Key, out var type)) return;
                if (type == TeamLinks.Connection) items.Add(Mine(Secret, m.Name, MadeConnection, id, OpenMark(m.OpenFields)));
                else if (type == TeamLinks.Mcp) items.Add(Mine(Secret, m.Name, MadeMcpEnv, id, OpenMark(m.OpenFields)));
            });
        foreach (var name in made.NeedsReconnect)
            Part(name, () =>
            {
                if (made.Created.FirstOrDefault(m => m.Type == TeamLinks.Connection && string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)) is { } own)
                    items.Add(Mine(SignIn, own.Name, MadeSignIn, own.Id));
            });
        foreach (var m in made.Created.Concat(made.Reused).Where(m => m.Type is TeamLinks.Mcp or TeamLinks.Cli))
            Part(m.Name, () => items.Add(Mine(NotLinked, m.Name, m.Type == TeamLinks.Mcp ? McpSort : CliSort, m.Id, MoveMark)));
        var mailboxConnections = new HashSet<long>();
        foreach (var m in made.Created.Concat(made.Reused).Where(m => m.Type == TeamLinks.Email))
            Part(m.Name, () =>
            {
                using var c = Db.Open(Cs);
                foreach (var (id, name) in c.Query("SELECT k.id, k.name FROM email_integrations e JOIN connections k ON k.id = e.connection_id WHERE e.id = $i;",
                             r => (r.GetInt64(0), r.GetString(1)), ("$i", m.Id)))
                    if (mailboxConnections.Add(id)) items.Add(Mine(NotTested, name, MadeMailbox, id));
            });
        Part("programs", () =>
        {
            using var c = Db.Open(Cs);
            foreach (var (id, name) in c.Query("""
                SELECT t.id, t.name FROM host_tasks t
                WHERE t.team_id = $t AND NOT EXISTS (SELECT 1 FROM host_task_approvals a WHERE a.task_id = t.id) ORDER BY t.name;
                """, r => (r.GetInt64(0), r.GetString(1)), ("$t", teamId)))
                items.Add(Mine(ProgramWaitingKind, name, AsksEachRun, id));
        });

        var open = new List<ReadyItem>();
        foreach (var i in items) Part(i.Name, () => { if (StillOpen(teamId, i, null, null) is not null) open.Add(i); });
        var replaces = made.Created.Where(m => m.Type == TeamLinks.Connection).Select(m => m.Name).ToList();
        Part("the checklist", () => Add(teamId, open, replaces, made.Ids.Keys));
        return open;
    }

    // ------------------------------------------------------------------ read again

    /// <summary>The item as the row says now; null when it is done or the row is gone. When its row or the credential store cannot be read it is <see cref="NotChecked"/>.</summary>
    private ReadyItem? MoveStillOpen(long teamId, ReadyItem item)
    {
        if (item.NamedFields.Count != 1 || !long.TryParse(item.NamedFields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return null;
        try
        {
            using var c = Db.Open(Cs);
            return item.Subject switch
            {
                MadeConnection => MadeConnectionNow(c, teamId, item, id),
                MadeSignIn => MadeSignInNow(c, teamId, item, id),
                MadeMcpEnv => MadeMcpEnvNow(c, teamId, item, id),
                MadeMailbox => MadeMailboxNow(c, item, id),
                _ => AsksEachRunNow(c, teamId, item, id),
            };
        }
        catch (Exception e) when (e is SqliteException or JsonException or InvalidOperationException || StoreFailed(e)) { return NotChecked(item); }
    }

    private ReadyItem? MadeConnectionNow(SqliteConnection c, long teamId, ReadyItem item, long id)
    {
        var row = c.Query("SELECT name, kind, fields FROM connections WHERE id = $i;", r => (Name: r.GetString(0), Kind: r.GetString(1), Fields: r.GetString(2)), ("$i", id)).FirstOrDefault();
        if (row.Name is null) return null;
        var fields = new JsonArray();
        var labels = new List<string>();
        var waitsFor = WaitsFor(item);
        foreach (var f in (JsonNode.Parse(row.Fields) as JsonArray ?? []).OfType<JsonObject>())
        {
            var key = TextOf(f["key"]);
            var label = TextOf(f["label"]) is { Length: > 0 } l ? l : key;
            var secret = f["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s;
            var missing = secret ? Probe.ConnectionStateOf(teamId, row.Name, [key]) != ConnectionState.Ready : TextOf(f["value"]).Trim().Length == 0 && waitsFor(key);
            if (!missing) continue;
            fields.Add(new JsonObject { ["key"] = key, ["label"] = label, ["secret"] = secret });
            labels.Add(label);
        }
        if (fields.Count == 0) return null;
        return item with
        {
            Name = row.Name,
            Fails = $"calls through the Connection {row.Name} fail",
            Fix = $"enter {string.Join(", ", labels)} of the Connection {row.Name} in Settings > Integrations > Connections",
            Detail = new JsonObject { ["what"] = "connection", ["id"] = id, ["connectionKind"] = row.Kind, ["fields"] = fields, ["usedBy"] = UsedBy(c, id) },
        };
    }

    private ReadyItem? MadeSignInNow(SqliteConnection c, long teamId, ReadyItem item, long id)
    {
        var row = c.Query("SELECT name, kind FROM connections WHERE id = $i;", r => (Name: r.GetString(0), Kind: r.GetString(1)), ("$i", id)).FirstOrDefault();
        if (row.Name is null || Probe.ConnectionStateOf(teamId, row.Name, []) == ConnectionState.Ready) return null;
        var text = ConnectionText(item with { Name = row.Name }, ConnectionState.SignedOut);
        return text with { Detail = new JsonObject { ["what"] = "signIn", ["id"] = id, ["connectionKind"] = row.Kind, ["usedBy"] = UsedBy(c, id) } };
    }

    /// <summary>
    /// A mailbox by its Connection's status now: done when the last Test worked or the Connection is gone. The name is the Connection's, which is what the
    /// Connections tab shows and where Test is; the mailbox itself may have another.
    /// </summary>
    private static ReadyItem? MadeMailboxNow(SqliteConnection c, ReadyItem item, long id)
    {
        var row = c.Query("SELECT name, status, status_reason FROM connections WHERE id = $i;",
            r => (Name: r.GetString(0), Status: r.GetString(1), Reason: r.IsDBNull(2) ? "" : r.GetString(2).Trim()), ("$i", id)).FirstOrDefault();
        if (row.Name is null || row.Status == "works") return null;
        const string where = "in Settings > Integrations > Connections";
        var failed = row.Status == "needs_reconnect";
        return item with
        {
            Name = row.Name,
            Fails = !failed ? $"the mailbox {row.Name} has not been tested on this computer: scripts that use it may fail"
                : $"the last test of the mailbox {row.Name} failed" + (row.Reason.Length > 0 ? $": {row.Reason}" : ""),
            Fix = failed ? $"correct {row.Name} {where}, then press Test on it again" : $"press Test on {row.Name} {where}",
            Detail = new JsonObject { ["what"] = "mailbox", ["id"] = id },
        };
    }

    private ReadyItem? MadeMcpEnvNow(SqliteConnection c, long teamId, ReadyItem item, long id)
    {
        var row = c.Query("SELECT name, command, args, transport, url, env, connection_id FROM mcp_servers WHERE id = $i;",
            r => (Name: r.GetString(0), Command: r.GetString(1), Args: r.GetString(2), Transport: r.GetString(3), Url: r.IsDBNull(4) ? null : r.GetString(4), Env: r.GetString(5), Connection: r.IsDBNull(6) ? (long?)null : r.GetInt64(6)),
            ("$i", id)).FirstOrDefault();
        if (row.Name is null) return null;
        // A variable is open in its own right when it is plain, empty and one the move left open, or secret with no secret field of its name in the server's Connection.
        // With none open in its own right there is no item: the Connection's own item asks. With one, the item also lists each secret variable
        // whose field is in the Connection but has no stored value, because saving the server is refused while any secret has none.
        var own = row.Connection is { } cid ? c.Query("SELECT name, fields FROM connections WHERE id = $i;", r => (Name: r.GetString(0), Fields: r.GetString(1)), ("$i", cid)).FirstOrDefault() : default;
        var ownSecrets = (own.Fields is null ? [] : (JsonNode.Parse(own.Fields) as JsonArray ?? []).OfType<JsonObject>()
            .Where(f => f["secret"] is JsonValue fv && fv.TryGetValue<bool>(out var fs) && fs).Select(f => TextOf(f["key"]))).ToList();
        var vars = (JsonNode.Parse(row.Env) as JsonArray ?? []).OfType<JsonObject>()
            .Select(v => (Name: TextOf(v["name"]), Secret: v["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s, Value: TextOf(v["value"]))).ToList();
        var waitsFor = WaitsFor(item);
        var openOwn = vars.Where(v => v.Secret ? !ownSecrets.Contains(v.Name, StringComparer.Ordinal) : v.Value.Trim().Length == 0 && waitsFor(v.Name)).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        if (openOwn.Count == 0) return null;
        var fields = new JsonArray();
        foreach (var v in vars)
        {
            var listed = openOwn.Contains(v.Name) || (v.Secret && Probe.ConnectionStateOf(teamId, own.Name, [v.Name]) != ConnectionState.Ready);
            if (listed) fields.Add(new JsonObject { ["key"] = v.Name, ["label"] = v.Name, ["secret"] = v.Secret });
        }
        var where = McpWhere(row.Transport, row.Command, row.Args, row.Url);
        return item with
        {
            Name = row.Name,
            Fails = $"the MCP server {row.Name} starts without a value for {string.Join(", ", fields.Select(f => f!["key"]!.GetValue<string>()))}",
            Fix = $"set the variables of the MCP server {row.Name} on the Integrations page",
            Detail = new JsonObject { ["what"] = "mcpEnv", ["id"] = id, ["fields"] = fields, ["where"] = where },
        };
    }

    private ReadyItem? AsksEachRunNow(SqliteConnection c, long teamId, ReadyItem item, long id)
    {
        var task = c.Query($"SELECT {HostTaskStore.TaskColumns} FROM host_tasks WHERE id = $i AND team_id = $t;", HostTaskStore.ReadTask, ("$i", id), ("$t", teamId)).FirstOrDefault();
        if (task is null || c.ScalarLong("SELECT count(*) FROM host_task_approvals WHERE task_id = $i;", ("$i", id)) > 0) return null;
        var def = task.Def.ForOs(HostOs.Current) ?? task.Def;
        var line = string.Join(' ', new[] { def.Program }.Concat(def.Args));
        return item with
        {
            Name = task.Def.Name,
            Fails = $"{task.Def.Name} asks before each run until you allow it always",
            Fix = $"read what {task.Def.Name} runs ({line}), then allow it always in Programs",
            Detail = new JsonObject
            {
                ["what"] = "program", ["id"] = id, ["program"] = def.Program, ["args"] = new JsonArray([.. def.Args.Select(a => (JsonNode?)a)]),
                ["command"] = line, ["workdir"] = def.Workdir,
            },
        };
    }

    /// <summary>The text of an MCP server or CLI that is off for the team: what it would start, read from its row now, and whether that command is found here (looked up only, never started).</summary>
    private ReadyItem OffIntegration(SqliteConnection c, ReadyItem text, long id, string team)
    {
        var name = text.Name;
        var forTeam = team.Length > 0 ? team : "this team";
        if (text.Subject == McpSort)
        {
            var row = c.Query("SELECT command, args, transport, url FROM mcp_servers WHERE id = $i;",
                r => (Command: r.GetString(0), Args: r.GetString(1), Transport: r.GetString(2), Url: r.IsDBNull(3) ? null : r.GetString(3)), ("$i", id)).First();
            var where = McpWhere(row.Transport, row.Command, row.Args, row.Url);
            var detail = new JsonObject { ["what"] = "integration", ["sort"] = McpSort, ["id"] = id, ["transport"] = row.Transport };
            string fails;
            if (row.Transport == "http")
            {
                detail["url"] = where;
                fails = $"The MCP server {name} is off for {forTeam}. It would connect to: {where}";
            }
            else
            {
                var found = Probe.ResolveProgram(row.Command) is not null;
                detail["command"] = row.Command;
                detail["args"] = new JsonArray([.. ArgsOf(row.Args).Select(a => (JsonNode?)a)]);
                detail["commandLine"] = where;
                detail["found"] = found;
                fails = $"The MCP server {name} is off for {forTeam}. It would start: {where}" + (found ? "" : " (that command is not found on this computer)");
            }
            return text with { Fails = fails, Fix = $"allow {name} for this team in Settings > Integrations > MCP servers", Detail = detail };
        }
        var path = c.Query("SELECT path FROM integrations WHERE id = $i;", r => r.IsDBNull(0) ? null : r.GetString(0), ("$i", id)).FirstOrDefault();
        var cliFound = Probe.ResolveProgram(string.IsNullOrWhiteSpace(path) ? name : path) is not null;
        var cli = new JsonObject { ["what"] = "integration", ["sort"] = CliSort, ["id"] = id, ["command"] = name, ["found"] = cliFound };
        if (!string.IsNullOrWhiteSpace(path)) cli["path"] = path;
        return text with
        {
            Fails = $"The CLI {name} is off for {forTeam}" + (cliFound ? "" : " and is not found on this computer"),
            Fix = $"allow {name} for this team in Settings > Integrations > CLIs",
            Detail = cli,
        };
    }

    // ------------------------------------------------------------------ what the rows say

    private static string TextOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static List<string> ArgsOf(string json)
    {
        try { return [.. (JsonNode.Parse(json) as JsonArray ?? []).Select(TextOf)]; }
        catch (JsonException) { return []; }
    }

    /// <summary>What an MCP server goes to: its address, or its command and arguments as one line. Whole, never cut.</summary>
    private static string McpWhere(string transport, string command, string args, string? url) =>
        transport == "http" ? url ?? "" : string.Join(' ', new[] { command }.Concat(ArgsOf(args)));

    /// <summary>The integrations here that use a Connection, each with the full address or command it goes to, read from its row.</summary>
    private static JsonArray UsedBy(SqliteConnection c, long connectionId)
    {
        var list = new JsonArray();
        foreach (var (id, name, kind, url) in c.Query("SELECT id, name, kind, base_url FROM apis WHERE connection_id = $c ORDER BY name;",
                     r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3)), ("$c", connectionId)))
            list.Add(new JsonObject { ["type"] = kind == "website" ? TeamLinks.Website : TeamLinks.Api, ["id"] = id, ["name"] = name, ["where"] = url });
        foreach (var (id, name, transport, command, args, url) in c.Query("SELECT id, name, transport, command, args, url FROM mcp_servers WHERE connection_id = $c ORDER BY name;",
                     r => (r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5)), ("$c", connectionId)))
            list.Add(new JsonObject { ["type"] = TeamLinks.Mcp, ["id"] = id, ["name"] = name, ["where"] = McpWhere(transport, command, args, url) });
        foreach (var (id, name) in c.Query("SELECT id, name FROM email_integrations WHERE connection_id = $c ORDER BY name;", r => (r.GetInt64(0), r.GetString(1)), ("$c", connectionId)))
            list.Add(new JsonObject { ["type"] = TeamLinks.Email, ["id"] = id, ["name"] = name, ["where"] = "" });
        return list;
    }
}
