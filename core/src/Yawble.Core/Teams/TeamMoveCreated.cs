using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Connections;
using Yawble.Core.Storage;

namespace Yawble.Core.Teams;

/// <summary>A row of <c>move_created</c>: one entry a team move made on this computer.</summary>
/// <param name="RowUid">The Connection's uid; null for every other kind.</param>
/// <param name="OpenFields">The names of the non-secret fields the move made without a value (the fingerprint takes them by name only).</param>
public sealed record MoveCreatedRow(long Id, string MoveId, string Type, long RowId, byte[]? RowUid, string Name, string MadeAt, string Fingerprint, IReadOnlyList<string> OpenFields);

/// <summary>An entry the rollback did not remove, by name and reason.</summary>
public sealed record MoveKept(string Type, string Name, string Why);

/// <summary>An entry that was removed.</summary>
public sealed record MoveRemoved(string Type, string Name);

/// <summary>What <see cref="TeamMoveCreated.Rollback"/> did, by name only.</summary>
public sealed record MoveRollback(IReadOnlyList<string> Removed, IReadOnlyList<MoveKept> Kept);

/// <summary>What the guarded Remove did: the entries it removed, and those it kept with <see cref="TeamMoveCreated.KeptChanged"/> or <see cref="TeamMoveCreated.KeptUsed"/>.</summary>
public sealed record MoveRemoveResult(IReadOnlyList<string> Removed, IReadOnlyList<MoveKept> Kept)
{
    /// <summary><see cref="Removed"/> with the kind of each: an API and an MCP server may share a name.</summary>
    public IReadOnlyList<MoveRemoved> Entries { get; init; } = [];

    /// <summary>As <c>teams.moveRemoveCreated</c> answers it.</summary>
    public JsonObject ToJson() => new()
    {
        ["removed"] = new JsonArray([.. Entries.Select(e => (JsonNode?)new JsonObject { ["kind"] = e.Type, ["name"] = e.Name })]),
        ["kept"] = new JsonArray([.. Kept.Select(k => (JsonNode?)new JsonObject { ["kind"] = k.Type, ["name"] = k.Name, ["why"] = k.Why })]),
    };
}

/// <summary>One entry of the confirmation for Remove: what it is, whether it holds a secret, what of this team names it, and whether it would be kept and why.</summary>
/// <param name="Keep">Null: removed. <see cref="TeamMoveCreated.KeptChanged"/> or <see cref="TeamMoveCreated.KeptUsed"/>: kept. <see cref="TeamMoveCreated.KeptGone"/>: not here any more.</param>
public sealed record MoveRemoveItem(string Type, string Name, bool HoldsSecret, IReadOnlyList<string> Scripts, IReadOnlyList<string> Watches, IReadOnlyList<string> Programs, string? Keep);

/// <summary>A refused Remove, with the code the window gets (<c>remove_expired</c>).</summary>
public sealed class MoveRemoveRefused(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// What the guarded Remove does besides the delete, as a person's removal of the same entry does it. <see cref="Deleting"/> runs in the deleting
/// transaction (waiting asks recorded as cancelled and deleted); <see cref="Deleted"/> runs after the commit (script waiters answered, a running
/// MCP client stopped, a website's session and pages forgotten). A kept entry gets neither.
/// </summary>
public interface IMoveRemovalCleanup
{
    /// <returns>What <see cref="Deleted"/> needs, or null.</returns>
    object? Deleting(SqliteConnection c, SqliteTransaction tx, string type, long id);

    void Deleted(object? state);
}

/// <summary>
/// What a move made, and how to take it back. Each Connection, API, website, mailbox, MCP server and CLI entry a move creates has a
/// <c>move_created</c> row, written in the same transaction as the entry. Rollback removes the entries in reverse, each only when no other team
/// (and nothing of this computer's other settings) uses it; the check and the delete are one transaction. Nothing here starts, probes or calls
/// anything, and no secret value is read or written outside <see cref="ConnectionService"/>. Names only in every result.
/// </summary>
public sealed class TeamMoveCreated(string connectionString, ConnectionService connections, TimeProvider? clock = null, IMoveRemovalCleanup? cleanup = null, Action<string>? log = null)
{
    public const string UsedByOtherTeam = "used by another team: kept";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // ------------------------------------------------------------------ the record

    /// <summary>Writes the record of an entry, in the transaction that made it.</summary>
    public static void Record(SqliteConnection c, SqliteTransaction tx, string moveId, string type, long rowId, byte[]? rowUid, string name, string madeAt, string fingerprint, IReadOnlyCollection<string> openFields) =>
        c.Exec(tx, "INSERT INTO move_created (move_id, type, row_id, row_uid, name, made_at, fingerprint, open_fields) VALUES ($m, $t, $r, $u, $n, $a, $f, $o);",
            ("$m", moveId), ("$t", type), ("$r", rowId), ("$u", rowUid), ("$n", name), ("$a", madeAt), ("$f", fingerprint),
            ("$o", new JsonArray(openFields.Select(o => (JsonNode?)o).ToArray()).ToJsonString()));

    /// <summary>The records of a move, oldest first.</summary>
    public IReadOnlyList<MoveCreatedRow> Rows(string moveId)
    {
        using var c = Db.Open(connectionString);
        return ReadRows(c, null, moveId);
    }

    private static List<MoveCreatedRow> ReadRows(SqliteConnection c, SqliteTransaction? tx, string moveId) =>
        c.Query(tx, "SELECT id, move_id, type, row_id, row_uid, name, made_at, fingerprint, open_fields FROM move_created WHERE move_id = $m ORDER BY id;",
            r => new MoveCreatedRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.IsDBNull(4) ? null : (byte[])r[4], r.GetString(5), r.GetString(6), r.GetString(7), OpenOf(r.GetString(8))),
            ("$m", moveId));

    private static List<string> OpenOf(string json)
    {
        try { return (JsonNode.Parse(json) as JsonArray ?? []).Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList(); }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return []; }
    }

    // ------------------------------------------------------------------ the fingerprint

    /// <summary>
    /// The SHA-256 (lowercase hex) of the UTF-8 JSON array <c>[table, value1, value2, ...]</c>: null as null, a JSON node as it is. A pure function of its
    /// arguments; the columns that belong in it are chosen by <see cref="Fingerprint"/>.
    /// </summary>
    public static string FingerprintOf(string table, params object?[] values)
    {
        var array = new JsonArray { table };
        foreach (var v in values)
            array.Add(v switch { null => null, JsonNode n => n.DeepClone(), string s => JsonValue.Create(s), bool b => JsonValue.Create(b), long l => JsonValue.Create(l), int i => JsonValue.Create((long)i), _ => JsonValue.Create(Convert.ToString(v, CultureInfo.InvariantCulture)) });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(array.ToJsonString()))).ToLowerInvariant();
    }

    /// <summary>
    /// The fingerprint of an entry as it is in the database now: the columns the entry's kind keeps (nothing a test, a refresh, a discovery or a
    /// sign-in writes, and no secret). <paramref name="openFields"/>: a non-secret field or variable that was made without a value is taken by
    /// name only, so typing it in afterwards does not change the fingerprint. Null when the row is not there.
    /// <para>An API or website is taken with the Connection it uses, but not with one that is a sign-in through a provider: signing in, which the checklist asks
    /// for, can put a new one in its place. For the same reason an MCP server is taken without its Connection (typing its secret makes one). A CLI's path is
    /// left out: only looking for the program writes it, and that is what Allow does first.</para>
    /// <para>A sign-in through a provider is taken with its client ID and addresses only: its other fields are rewritten by every refresh.</para>
    /// </summary>
    public static string? Fingerprint(SqliteConnection c, SqliteTransaction? tx, string type, long id, IReadOnlyCollection<string> openFields) =>
        Fingerprint(c, tx, type, id, openFields, oldForm: false);

    /// <summary>
    /// Whether the entry is still as the move made it. A record written before an API's Connection, or a provider sign-in's client ID and addresses, were part
    /// of the fingerprint holds the form without them: it is compared in that form, and what it cannot show is not taken for an edit. The two forms never give
    /// the same hash.
    /// </summary>
    private static bool Unchanged(SqliteConnection c, SqliteTransaction? tx, MoveCreatedRow row) =>
        Fingerprint(c, tx, row.Type, row.RowId, row.OpenFields) == row.Fingerprint
        || (row.Type is TeamLinks.Api or TeamLinks.Website or TeamLinks.Connection && Fingerprint(c, tx, row.Type, row.RowId, row.OpenFields, oldForm: true) == row.Fingerprint);

    /// <summary>The fields that say which app a provider sign-in is for and where it goes. A refresh keeps them as they are.</summary>
    private static readonly string[] SignInIdentity = ["client_id", "authorize_endpoint", "token_endpoint", "resource"];

    /// <summary>
    /// The values of <see cref="SignInIdentity"/>, in that order; null for one that is missing or empty. Open fields too, by their value: the cleaning drops
    /// a token address because of its name, the move never writes a dropped value of a sign-in, and so a value there is one that was put in later.
    /// </summary>
    private static JsonArray SignInIdentityOf(string json)
    {
        var fields = FieldsOf(json, "key", "secret", "value", []).OfType<JsonArray>().ToList();
        return [.. SignInIdentity.Select(key => (JsonNode?)(fields.FirstOrDefault(f => f[0]!.GetValue<string>() == key)?[2]?.GetValue<string>() is { Length: > 0 } v ? JsonValue.Create(v) : null))];
    }

    private static string? Fingerprint(SqliteConnection c, SqliteTransaction? tx, string type, long id, IReadOnlyCollection<string> openFields, bool oldForm)
    {
        switch (type)
        {
            case TeamLinks.Connection:
            {
                var row = c.Query(tx, "SELECT name, kind, fields FROM connections WHERE id = $i;", r => (Name: r.GetString(0), Kind: r.GetString(1), Fields: r.GetString(2)), ("$i", id));
                if (row.Count == 0) return null;
                // the refresh a test runs rewrites the other fields of an oauth Connection
                if (row[0].Kind == "oauth")
                    return oldForm ? FingerprintOf("connections", row[0].Name, row[0].Kind) : FingerprintOf("connections", row[0].Name, row[0].Kind, SignInIdentityOf(row[0].Fields));
                return FingerprintOf("connections", row[0].Name, row[0].Kind, FieldsOf(row[0].Fields, "key", "secret", "value", openFields));
            }
            case TeamLinks.Api or TeamLinks.Website:
            {
                var row = c.Query(tx, "SELECT name, kind, base_url, docs_url, auth, (SELECT k.id FROM connections k WHERE k.id = apis.connection_id AND k.kind <> 'oauth') FROM apis WHERE id = $i;",
                    r => (Name: r.GetString(0), Kind: r.GetString(1), Base: r.GetString(2), Docs: r.StringOrNull(3), Auth: r.StringOrNull(4), Conn: r.LongOrNull(5)), ("$i", id));
                if (row.Count == 0) return null;
                var actions = new JsonArray();
                foreach (var a in c.Query(tx, "SELECT path, method, route, class, params, scopes FROM api_commands WHERE api_id = $i AND gone = 0 ORDER BY path;",
                    r => (Path: r.GetString(0), Method: r.GetString(1), Route: r.GetString(2), Class: r.GetString(3), Params: r.GetString(4), Scopes: r.StringOrNull(5)), ("$i", id)))
                    actions.Add(new JsonArray(a.Path, a.Method, a.Route, a.Class, Canonical(a.Params), a.Scopes));
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actions.ToJsonString()))).ToLowerInvariant();
                return oldForm
                    ? FingerprintOf("apis", row[0].Name, row[0].Kind, row[0].Base, row[0].Docs, Canonical(row[0].Auth), hash)
                    : FingerprintOf("apis", row[0].Name, row[0].Kind, row[0].Base, row[0].Docs, Canonical(row[0].Auth), hash, row[0].Conn);
            }
            case TeamLinks.Email:
            {
                var row = c.Query(tx, "SELECT name, connection_id FROM email_integrations WHERE id = $i;", r => (Name: r.GetString(0), Conn: r.LongOrNull(1)), ("$i", id));
                return row.Count == 0 ? null : FingerprintOf("email_integrations", row[0].Name, row[0].Conn);
            }
            case TeamLinks.Mcp:
            {
                var row = c.Query(tx, "SELECT name, transport, command, args, url, env FROM mcp_servers WHERE id = $i;",
                    r => (Name: r.GetString(0), Transport: r.GetString(1), Command: r.GetString(2), Args: r.GetString(3), Url: r.StringOrNull(4), Env: r.GetString(5)), ("$i", id));
                if (row.Count == 0) return null;
                return FingerprintOf("mcp_servers", row[0].Name, row[0].Transport, row[0].Command, Canonical(row[0].Args), row[0].Url, FieldsOf(row[0].Env, "name", "secret", "value", openFields));
            }
            case TeamLinks.Cli:
            {
                var row = c.Query(tx, "SELECT name, kind FROM integrations WHERE id = $i;", r => (Name: r.GetString(0), Kind: r.GetString(1)), ("$i", id));
                return row.Count == 0 ? null : FingerprintOf("integrations", row[0].Name, row[0].Kind);
            }
            default:
                throw new ArgumentException($"'{type}' has no fingerprint");
        }
    }

    /// <summary>The parsed list of (key, secret flag, non-secret value), never the stored text; a secret and an open field carry no value.</summary>
    private static JsonArray FieldsOf(string json, string keyName, string secretName, string valueName, IReadOnlyCollection<string> open)
    {
        var list = new JsonArray();
        try
        {
            foreach (var f in (JsonNode.Parse(json) as JsonArray ?? []).OfType<JsonObject>())
            {
                var key = f[keyName] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : "";
                var secret = f[secretName] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
                var value = !secret && !open.Contains(key, StringComparer.Ordinal) && f[valueName] is JsonValue vv && vv.TryGetValue<string>(out var v) ? v : null;
                list.Add(new JsonArray(key, secret, value));
            }
        }
        catch (JsonException) { /* an unreadable list is the empty list: it will not match what was saved */ }
        return list;
    }

    private static JsonNode? Canonical(string? json)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return JsonValue.Create(json); }
    }

    // ------------------------------------------------------------------ rollback

    /// <summary>
    /// Removes what the move made, in reverse order, without the fingerprint: the entries were made moments ago, so only the use check applies. An
    /// entry another team uses (or that is on for every team, or that a Connection-bound host task or another entry uses) is kept and its record
    /// dropped; so is an entry that is not here any more. Safe to run again: it finds no record the second time. A Connection's stored secret is
    /// deleted only after its delete is committed, by <see cref="ConnectionService.RemoveIf"/>.
    /// </summary>
    /// <param name="ownTeamId">The moved team when it is still here: its own link is not "another team", and the aliases made for it go with the entries. Null when the team is already deleted.</param>
    /// <param name="keepChanged">
    /// For a try that comes after time has passed, when a person may have edited what the move left: an entry that is not as the move made it is kept too, by the
    /// checks of <see cref="Remove"/>, and so is a Connection the person has taken over, with its stored secret, and an entry that uses one (<see cref="TakenOver"/>).
    /// Each kept one says <see cref="KeptChanged"/> or <see cref="KeptUsed"/>. Its record is dropped all the same: it is the person's now.
    /// </param>
    public MoveRollback Rollback(string moveId, long? ownTeamId = null, bool keepChanged = false)
    {
        var removed = new List<string>();
        var kept = new List<MoveKept>();
        IReadOnlyList<MoveCreatedRow> rows;
        using (var c = Db.Open(connectionString)) rows = ReadRows(c, null, moveId);
        foreach (var row in rows.Reverse())
        {
            string? Keep(SqliteConnection c, SqliteTransaction tx) =>
                keepChanged ? TakenOver(c, tx, row) ? KeptChanged : Verdict(c, tx, row, ownTeamId) : Used(c, tx, row, ownTeamId) ? UsedByOtherTeam : null;
            var why = row.Type == TeamLinks.Connection ? RollbackConnection(row, Keep) : RollbackEntry(row, ownTeamId, Keep);
            if (why is null) removed.Add(row.Name);
            else if (why != KeptGone) kept.Add(new MoveKept(row.Type, row.Name, why));
        }
        return new MoveRollback(removed, kept);
    }

    // ------------------------------------------------------------------ the guarded Remove, after the move is Active

    /// <summary>How long after a move reached Active the person may still remove what it made.</summary>
    public static readonly TimeSpan RemoveWindow = TimeSpan.FromDays(14);

    /// <summary>Kept because the entry is not what the move made any more (its row, fingerprint or an all-teams rule differs).</summary>
    public const string KeptChanged = "changed";

    /// <summary>Kept because another team, or every team, or another entry uses it.</summary>
    public const string KeptUsed = "used";

    /// <summary>Whether what a move that became active at <paramref name="activeAt"/> made can still be removed.</summary>
    public bool CanRemove(DateTimeOffset activeAt) => !Expired(activeAt);

    private bool Expired(DateTimeOffset activeAt) => _clock.GetUtcNow() - activeAt > RemoveWindow;

    /// <summary>
    /// Removes what a move made, after it is Active: each recorded entry, in reverse order (so an API that is kept keeps its Connection too), only when
    /// ALL of these hold, checked in the transaction that deletes it, whose first statement writes: its row is the one the move made (a Connection's
    /// uid; the id of the other kinds, which is never given again); its fingerprint is unchanged, and it is not a provider sign-in the person has taken over; no
    /// all-teams rule or choice was added to it; no other team, no all-teams switch and no other entry uses it. A secret typed into a Connection of another kind
    /// does not keep it: the person asks for the removal here. A Connection goes through <see cref="ConnectionService.RemoveIf"/>, which deletes its stored
    /// secrets after the commit. Unlike <see cref="Rollback"/> it leaves the alias rows alone: the triggers of the alias table set an alias whose entry
    /// went to removed, so a script never falls to another entry of the old name. The record of each entry it removed, and of each that is gone, is dropped in the transaction of the delete; the record of an entry it kept stays, so the preview and a later Remove still list it until it is removed, the notes are dismissed or the 14 days are over.
    /// </summary>
    /// <exception cref="MoveRemoveRefused">Code <c>remove_expired</c>: more than 14 days after <paramref name="activeAt"/>.</exception>
    public MoveRemoveResult Remove(string moveId, long teamId, DateTimeOffset activeAt)
    {
        if (Expired(activeAt)) throw new MoveRemoveRefused("remove_expired", "what the move made can only be removed within 14 days of the move");
        var removed = new List<MoveRemoved>();
        var kept = new List<MoveKept>();
        IReadOnlyList<MoveCreatedRow> rows;
        using (var c = Db.Open(connectionString)) rows = ReadRows(c, null, moveId);
        foreach (var row in rows.Reverse())
        {
            string? why = null;
            var done = false;
            object? state = null;
            if (row.Type == TeamLinks.Connection)
                done = connections.RemoveIf(row.RowId, tx =>
                {
                    why = Verdict(tx.Connection!, tx, row, teamId);
                    if (why is null) { state = cleanup?.Deleting(tx.Connection!, tx, row.Type, row.RowId); DropRecord(tx.Connection!, tx, row); }
                    return why is null;
                });
            else
            {
                using var c = Db.Open(connectionString);
                done = c.InTransaction(tx =>
                {
                    // The write lock first: nothing can start using the row between the checks and the delete.
                    if (c.Exec(tx, $"UPDATE {TableOf(row.Type)} SET id = id WHERE id = $i;", ("$i", row.RowId)) == 0) return false;
                    why = Verdict(c, tx, row, teamId);
                    if (why is not null) return false;
                    state = cleanup?.Deleting(c, tx, row.Type, row.RowId);
                    c.Exec(tx, $"DELETE FROM {TableOf(row.Type)} WHERE id = $i;", ("$i", row.RowId));
                    DropRecord(c, tx, row);
                    return true;
                });
            }
            if (done)
            {
                // The entry is gone and counts as removed, whatever the cleanup after the commit does.
                try { cleanup?.Deleted(state); }
                catch (Exception e) { log?.Invoke($"remove {row.Type} {row.Name}: the cleanup after the delete failed ({e.GetType().Name})"); }
                removed.Add(new MoveRemoved(row.Type, row.Name));
            }
            else if (why is not null) kept.Add(new MoveKept(row.Type, row.Name, why));
            else
            {
                // The entry is not here any more: its record goes, nothing is left to remove.
                using var c = Db.Open(connectionString);
                c.InTransaction(tx => DropRecord(c, tx, row));
            }
        }
        return new MoveRemoveResult([.. removed.Select(r => r.Name)], kept) { Entries = removed };
    }

    /// <summary>The first of the four conditions that does not hold for the row, as <see cref="KeptChanged"/> or <see cref="KeptUsed"/>; null when all hold.</summary>
    private static string? Verdict(SqliteConnection c, SqliteTransaction tx, MoveCreatedRow row, long? team)
    {
        if (row.Type == TeamLinks.Connection && row.RowUid is { } uid)
        {
            var now = c.Query(tx, "SELECT uid FROM connections WHERE id = $i;", r => r.IsDBNull(0) ? null : (byte[])r[0], ("$i", row.RowId)).FirstOrDefault();
            if (now is null || !now.AsSpan().SequenceEqual(uid)) return KeptChanged;
        }
        if (!Unchanged(c, tx, row)) return KeptChanged;
        // The fingerprint does not show a sign-in, so for a provider sign-in the mark is asked as well.
        if (row.Type == TeamLinks.Connection && TakenOver(c, tx, row) && c.ScalarLong(tx, "SELECT count(*) FROM connections WHERE id = $i AND kind = 'oauth';", ("$i", row.RowId)) > 0) return KeptChanged;
        foreach (var (table, column) in RuleTables(row.Type).Where(t => t.Table != "email_send_policies"))
            if (c.ScalarLong(tx, $"SELECT count(*) FROM {table} WHERE {column} = $i AND team_id IS NULL;", ("$i", row.RowId)) > 0) return KeptChanged;
        return Used(c, tx, row, team) ? KeptUsed : null;
    }

    /// <summary>
    /// Whether the person has made the entry's Connection theirs. For a Connection: the row the move made no longer has the move's mark, so the person saved it or
    /// signed in to it. For an entry that uses a Connection: the one it uses now does not have this move's mark, because the person took it over or put
    /// another in its place (a move gives an entry only Connections it made itself). Asked of the entry too, because it is looked at before its Connection.
    /// </summary>
    private static bool TakenOver(SqliteConnection c, SqliteTransaction tx, MoveCreatedRow row) => row.Type switch
    {
        TeamLinks.Connection => c.ScalarLong(tx, "SELECT count(*) FROM connections WHERE id = $i AND uid IS $u AND made_by_move IS NULL;", ("$i", row.RowId), ("$u", row.RowUid)) > 0,
        TeamLinks.Cli => false,
        _ => c.ScalarLong(tx, $"SELECT count(*) FROM {TableOf(row.Type)} e JOIN connections k ON k.id = e.connection_id WHERE e.id = $i AND k.made_by_move IS NOT $m;",
            ("$i", row.RowId), ("$m", row.MoveId)) > 0,
    };

    /// <summary>The entry is not here any more; nothing to remove.</summary>
    public const string KeptGone = "gone";

    /// <summary>
    /// What <see cref="Remove"/> would do, for the confirmation, and nothing changed: each entry (newest first, as Remove goes), whether it holds a secret,
    /// which scripts, watches and programs of the team name it, and whether it would be kept and why. Runs the same checks and the same order in a
    /// transaction that is rolled back, so a Connection an API keeps is shown as kept. <paramref name="scriptTexts"/>: the team's scripts by name with
    /// their code, to find those that name an entry (null: scripts are not listed).
    /// </summary>
    public IReadOnlyList<MoveRemoveItem> Preview(string moveId, long teamId, Func<long, IEnumerable<(string Script, string Code)>>? scriptTexts = null)
    {
        IReadOnlyList<MoveCreatedRow> rows;
        using (var c = Db.Open(connectionString)) rows = ReadRows(c, null, moveId);
        var scripts = scriptTexts?.Invoke(teamId).ToList() ?? [];
        var items = new List<MoveRemoveItem>();
        using (var c = Db.Open(connectionString))
        using (var tx = c.BeginTransaction())
        {
            foreach (var row in rows.Reverse())
            {
                string? keep;
                // A renamed entry is called by its old name in scripts and watches: read the alias before the trial delete (its trigger clears target_id).
                // One that is kind_only is looked for with its kind: without it the name means another entry.
                var names = new List<string> { row.Name };
                if (AliasKind(row.Type) is { } aliasKind)
                    names.AddRange(c.Query(tx, "SELECT CASE WHEN kind_only = 1 THEN kind || ':' || alias ELSE alias END FROM integration_aliases WHERE team_id = $t AND kind = $k AND target_id = $i ORDER BY alias;", r => r.GetString(0),
                        ("$t", teamId), ("$k", aliasKind), ("$i", row.RowId)));
                if (c.Exec(tx, $"UPDATE {TableOf(row.Type)} SET id = id WHERE id = $i;", ("$i", row.RowId)) == 0) keep = KeptGone;
                else
                {
                    keep = Verdict(c, tx, row, teamId);
                    if (keep is null) c.Exec(tx, $"DELETE FROM {TableOf(row.Type)} WHERE id = $i;", ("$i", row.RowId));
                }
                var watches = names.SelectMany(n => c.Query(tx, "SELECT name FROM watches WHERE team_id = $t AND integration = $n COLLATE NOCASE ORDER BY name;", r => r.GetString(0), ("$t", teamId), ("$n", n)))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
                var programs = row.Type == TeamLinks.Connection
                    ? c.Query(tx, """
                        SELECT DISTINCT t.name FROM host_tasks t, json_each(t.env_from_connections) b
                        WHERE t.team_id = $t AND CAST(json_extract(b.value, '$.connectionId') AS TEXT) = $i ORDER BY t.name;
                        """, r => r.GetString(0), ("$t", teamId), ("$i", row.RowId.ToString(CultureInfo.InvariantCulture)))
                    : [];
                var named = scripts.Where(s => names.Any(n => Names(s.Code, n))).Select(s => s.Script).Order(StringComparer.OrdinalIgnoreCase).ToList();
                items.Add(new MoveRemoveItem(row.Type, row.Name, false, named, watches, programs, keep));
            }
            // nothing was changed: the transaction is never committed
        }
        // whether a Connection holds a secret is read from the credential store, outside the transaction
        return [.. items.Select(i => i.Type == TeamLinks.Connection && rows.FirstOrDefault(r => r.Type == i.Type && r.Name == i.Name) is { } r && HoldsSecret(r.RowId) ? i with { HoldsSecret = true } : i)];
    }

    private bool HoldsSecret(long connectionId) => connections.Get(connectionId) is { } v && v.Fields.Any(f => f.Secret && f.Set);

    /// <summary>Whether script code names the entry: its name in quotes, plain or after an <c>api:</c> or <c>email:</c> prefix, any case.</summary>
    private static bool Names(string code, string name) =>
        new[] { "\"", "'", "`" }.Any(q => code.Contains(q + name + q, StringComparison.OrdinalIgnoreCase)
            || code.Contains(q + "api:" + name + q, StringComparison.OrdinalIgnoreCase) || code.Contains(q + "email:" + name + q, StringComparison.OrdinalIgnoreCase));

    /// <summary>Drops the record rows of a move (its notes were dismissed, or the 14 days are over; Remove drops only the records of what it removed). Answers how many rows went.</summary>
    public int Drop(string moveId)
    {
        using var c = Db.Open(connectionString);
        return c.Exec("DELETE FROM move_created WHERE move_id = $m;", ("$m", moveId));
    }

    /// <summary>Drops the record rows of a move that reached Active more than 14 days before <paramref name="activeAt"/> says; true when it did.</summary>
    public bool DropIfExpired(string moveId, DateTimeOffset activeAt)
    {
        if (!Expired(activeAt)) return false;
        Drop(moveId);
        return true;
    }

    /// <returns>Null when it was removed; else why not, <see cref="KeptGone"/> when it is not here any more.</returns>
    private string? RollbackConnection(MoveCreatedRow row, Func<SqliteConnection, SqliteTransaction, string?> keep)
    {
        string? why = null;
        var removed = connections.RemoveIf(row.RowId, tx =>
        {
            why = keep(tx.Connection!, tx);
            if (why is null) DropRecord(tx.Connection!, tx, row);
            return why is null;
        });
        if (removed) return null;
        using var c = Db.Open(connectionString);
        c.InTransaction(tx => DropRecord(c, tx, row));
        return why ?? KeptGone;
    }

    /// <returns>As <see cref="RollbackConnection"/>.</returns>
    private string? RollbackEntry(MoveCreatedRow row, long? own, Func<SqliteConnection, SqliteTransaction, string?> keep)
    {
        var table = TableOf(row.Type);
        using var c = Db.Open(connectionString);
        return c.InTransaction(tx =>
        {
            // The write lock first: nothing can start using the row between the check and the delete.
            if (c.Exec(tx, $"UPDATE {table} SET id = id WHERE id = $i;", ("$i", row.RowId)) == 0)
            {
                DropRecord(c, tx, row);
                return KeptGone;
            }
            var why = keep(c, tx);
            var kept = why is not null;
            if (own is { } team)
            {
                var kind = AliasKind(row.Type);
                if (kind is not null) c.Exec(tx, "DELETE FROM integration_aliases WHERE team_id = $t AND kind = $k AND target_id = $i;", ("$t", team), ("$k", kind), ("$i", row.RowId));
                if (kept && LinkTable(row.Type) is { } link) c.Exec(tx, $"DELETE FROM {link.Table} WHERE {link.Column} = $i AND team_id = $t;", ("$i", row.RowId), ("$t", team));
                // An entry that stays keeps none of the rules or the policy the move wrote for the moved team.
                if (kept)
                    foreach (var (ruleTable, column) in RuleTables(row.Type))
                        c.Exec(tx, $"DELETE FROM {ruleTable} WHERE {column} = $i AND team_id = $t;", ("$i", row.RowId), ("$t", team));
            }
            if (!kept) c.Exec(tx, $"DELETE FROM {table} WHERE id = $i;", ("$i", row.RowId));
            DropRecord(c, tx, row);
            return why;
        });
    }

    /// <summary>The tables that hold a team's rules, choices and send policy for an entry of this type.</summary>
    private static (string Table, string Column)[] RuleTables(string type) => type switch
    {
        TeamLinks.Api or TeamLinks.Website => [("api_choices", "api_id"), ("api_rules", "api_id")],
        TeamLinks.Email => [("email_send_policies", "email_id")],
        TeamLinks.Mcp => [("mcp_choices", "server_id"), ("mcp_rules", "server_id")],
        TeamLinks.Cli => [("integration_choices", "integration_id"), ("integration_rules", "integration_id")],
        _ => [],
    };

    private static void DropRecord(SqliteConnection c, SqliteTransaction tx, MoveCreatedRow row) =>
        c.Exec(tx, "DELETE FROM move_created WHERE id = $i;", ("$i", row.Id));

    /// <summary>
    /// Whether anything other than the moved team uses the entry, or waits for it: the one check of <see cref="Rollback"/>, <see cref="Remove"/> and
    /// <see cref="Preview"/>. A Connection is used by each entry that has it, so the one behind an entry that is kept is kept too.
    /// </summary>
    internal static bool Used(SqliteConnection c, SqliteTransaction tx, MoveCreatedRow row, long? own)
    {
        if (row.Type == TeamLinks.Connection)
        {
            var id = row.RowId;
            if (c.ScalarLong(tx, "SELECT (SELECT count(*) FROM apis WHERE connection_id = $i) + (SELECT count(*) FROM mcp_servers WHERE connection_id = $i) + (SELECT count(*) FROM email_integrations WHERE connection_id = $i);", ("$i", id)) > 0) return true;
            return c.ScalarLong(tx, """
                SELECT count(*) FROM host_tasks t, json_each(t.env_from_connections) b
                WHERE CAST(json_extract(b.value, '$.connectionId') AS TEXT) = $i AND ($own IS NULL OR t.team_id <> $own);
                """, ("$i", id.ToString(CultureInfo.InvariantCulture)), ("$own", own)) > 0;
        }
        var table = TableOf(row.Type);
        if (c.ScalarLong(tx, $"SELECT count(*) FROM {table} WHERE id = $i AND enabled_all = 1;", ("$i", row.RowId)) > 0) return true;
        // Another team's link, rule, choice or send policy. An MCP server or CLI that another move reused has no link until the person allows it: that
        // team's rules, or its open Ready item, are all that says it waits for the entry.
        foreach (var (of, column) in RuleTables(row.Type).Append(LinkTable(row.Type)!.Value))
            if (c.ScalarLong(tx, $"SELECT count(*) FROM {of} WHERE {column} = $i AND team_id IS NOT NULL AND ($own IS NULL OR team_id <> $own);", ("$i", row.RowId), ("$own", own)) > 0) return true;
        // Such an item is done only by a link or the all-teams switch, which count above, so a stored one is an open one.
        return c.ScalarLong(tx, "SELECT count(*) FROM team_ready_items WHERE kind = $k AND subject = $s AND ($own IS NULL OR team_id <> $own);",
            ("$k", TeamReadyChecklist.NotLinked), ("$s", TeamReadyChecklist.NotLinkedSubject(row.Type, row.RowId)), ("$own", own)) > 0;
    }

    internal static string TableOf(string type) => type switch
    {
        TeamLinks.Connection => "connections",
        TeamLinks.Api or TeamLinks.Website => "apis",
        TeamLinks.Email => "email_integrations",
        TeamLinks.Mcp => "mcp_servers",
        TeamLinks.Cli => "integrations",
        _ => throw new ArgumentException($"'{type}' is not a kind a move creates"),
    };

    private static (string Table, string Column)? LinkTable(string type) => type switch
    {
        TeamLinks.Api or TeamLinks.Website => ("api_teams", "api_id"),
        TeamLinks.Email => ("email_integration_teams", "email_id"),
        TeamLinks.Mcp => ("mcp_server_teams", "server_id"),
        TeamLinks.Cli => ("integration_teams", "integration_id"),
        _ => null,
    };

    internal static string? AliasKind(string type) => type switch { TeamLinks.Api or TeamLinks.Website => "api", TeamLinks.Email => "email", _ => null };

    /// <summary>The time a record is made, as the table keeps it.</summary>
    internal string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
}
