using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Credentials;
using Yawble.Core.Storage;

namespace Yawble.Core.Connections;

/// <summary>One field of a Connection as the person defines it. <see cref="Value"/> is set only for non-secret fields.</summary>
public sealed record ConnectionField(string Key, string Label, bool Secret, string? Value);

/// <summary><see cref="Shown"/> is the masked value for a secret, the full value otherwise; <see cref="Set"/> says a value is stored.</summary>
public sealed record ConnectionFieldView(string Key, string Label, bool Secret, string? Shown, bool Set);

public sealed record ConnectionView(long Id, string Name, string Kind, IReadOnlyList<ConnectionFieldView> Fields, string Status,
    string? StatusReason, string? TestedAt, IReadOnlyList<string> UsedBy);

/// <summary>One line of <see cref="ConnectionService.Index"/>. The status is "untested", "works" or "needs_reconnect".</summary>
public sealed record ConnectionIndexEntry(long Id, string Name, string Kind, string Status, string StoreKey);

/// <summary>A Connection's name and status only, read without touching the credential store.</summary>
/// <summary>A Connection's secret field keys: <paramref name="Set"/> exist in the store; for <paramref name="Unknown"/> the store could not say without reading.</summary>
public sealed record ConnectionSecretKeys(long Id, string Name, string Kind, IReadOnlyList<string> Set, IReadOnlyList<string> Unknown)
{
    /// <summary>The keys of every secret field the Connection has, set or not.</summary>
    public IReadOnlyList<string> SecretFields { get; init; } = [];

    /// <summary>
    /// The keys among <see cref="Unknown"/> whose existence check failed with a <see cref="Credentials.CredentialStoreException"/> (a locked store): they may or may
    /// not be stored. A store with no existence check leaves its keys in Unknown only.
    /// </summary>
    public IReadOnlyList<string> Failed { get; init; } = [];
}

public sealed record ConnectionBrief(long Id, string Name, string Status, string? StatusReason);

/// <summary>A host task that takes an environment variable from a Connection (the Connections list's usedByTasks: teamId, taskName).</summary>
public sealed record ConnectionTaskUse(long TeamId, string TaskName);

/// <summary>
/// Shared sign-ins (API keys and tokens). Rows are in SQLite; secret values live only in the credential store under
/// "connection/{storeKey}/{fieldKey}", where storeKey is the row's random GUID: ids restart at 1 in every data dir, and the OS
/// store is shared by all of them on one computer. Views are masked; <see cref="Secrets"/> is for the host and never reaches RPC.
/// </summary>
public sealed class ConnectionService
{
    private readonly ICredentialStore _store;
    private readonly IIssuedKeyLedger? _ledger;
    private readonly string _cs;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Action<string> _log;

    /// <summary>
    /// Connections that could not be loaded at start (a store error, unreadable fields): never sent until saved again. Fields that become
    /// unreadable later are not listed here: <see cref="Save"/> and <see cref="Secrets"/> notice them when they read them.
    /// </summary>
    private readonly HashSet<long> _broken = [];

    private const string BrokenReason = "its key could not be read on this computer; edit it and enter the key again";

    /// <summary>Called after a Connection is saved or removed, or its status is set (the host publishes an event so open screens refresh).</summary>
    public Action? Changed { get; set; }

    public const string ChangedEvent = "connections.changed";

    /// <param name="log">Where a connection that fails to load is reported, never with a value. Default: stderr.</param>
    /// <param name="ledger">Records every store key this service creates, so cleanup can tell this data folder's secrets from another's.</param>
    public ConnectionService(ICredentialStore store, string connectionString, TimeProvider? clock = null, Action<string>? log = null,
        IIssuedKeyLedger? ledger = null)
    {
        _store = store;
        _ledger = ledger;
        _cs = connectionString;
        _clock = clock ?? TimeProvider.System;
        log ??= line => Console.Error.WriteLine(line);
        _log = log;
        foreach (var r in Rows())
        {
            // One connection that cannot be loaded is skipped (it has no scrubber entry, so it is never sent): the core still starts.
            try
            {
                var fields = Fields(r.FieldsJson);
                SecretScrubber.Set(this, r.Id, ScrubValues(fields, fields.Where(f => f.Secret).Select(f => _store.Get(Key(r.StoreKey, f.Key))).OfType<string>().ToList()));
            }
            catch (Exception e) when (IsLoadFailure(e))
            {
                lock (_gate) _broken.Add(r.Id);
                log($"connections: connection {r.Id} could not be loaded ({e.GetType().Name}); it is not used until it is saved again");
            }
        }
    }

    private static bool IsLoadFailure(Exception e) => e is CredentialStoreException or JsonException or InvalidOperationException or KeyNotFoundException;

    /// <summary>
    /// What the scrubber removes for a Connection: each secret, and the basic sign-in it makes with each non-secret field (a user name),
    /// base64("user:secret"), as an Authorization: Basic header carries it.
    /// </summary>
    private static IEnumerable<string> ScrubValues(IReadOnlyList<ConnectionField> fields, IEnumerable<string> secrets)
    {
        var users = fields.Where(f => !f.Secret).Select(f => f.Value ?? "").Append("").Distinct(StringComparer.Ordinal).ToList();
        foreach (var s in secrets)
        {
            yield return s;
            foreach (var u in users) yield return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(u + ":" + s));
        }
    }

    public static string Key(string storeKey, string fieldKey) => $"connection/{storeKey}/{fieldKey}";

    public static string Mask(string value) =>
        value.Length >= 16 ? value[..4] + "••••••" + value[^4..]
        : value.Length >= 8 ? "••••••" + value[^2..]
        : "••••••";

    /// <param name="kind">'secret' (the default for a new one), 'oauth' (a browser sign-in), 'website' (a login kept in the app window's own session; no secret here)
    /// or 'email' (a mailbox over IMAP and SMTP, Email/EmailConnection.cs); null on an edit keeps the kind it has.</param>
    /// <param name="keepStatus">New secret values normally reset the status to untested; a refreshed sign-in keeps it.</param>
    /// <param name="takeOver">
    /// True only for the person's own save and a completed sign-in: the move's mark on the row is cleared in the same transaction. Every other
    /// save (a token refresh, the move's own secret write, a restore) keeps it, so a caller that forgets this stays on the safe side.
    /// </param>
    /// <param name="atWindow">
    /// Whether the save (or the sign-in that started it) came from this computer's own window; null reads the current actor. Only a person's save
    /// (<paramref name="takeOver"/>) or a new Connection counts: at the window it confirms the Connection (<see cref="IsConfirmed"/>); anywhere else
    /// a save that changes where the Connection leads clears the confirmation, and one that changes nothing, or only a secret, leaves it as it is.
    /// </param>
    public ConnectionView Save(long? id, string name, IReadOnlyList<ConnectionField> fields, IReadOnlyDictionary<string, string> secrets,
        string? kind = null, bool keepStatus = false, bool takeOver = false, bool? atWindow = null)
    {
        var window = (takeOver || id is null) && (atWindow ?? AtWindow);
        if (kind is not (null or "secret" or "oauth" or "website" or "email")) throw new ArgumentException($"unknown connection kind '{kind}'");
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("a connection needs a name");
        if (fields.Select(f => f.Key).Distinct(StringComparer.Ordinal).Count() != fields.Count)
            throw new ArgumentException("field keys must be unique");
        long cid;
        lock (_gate)
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            var now = _clock.GetUtcNow().ToString("O");
            if (c.Scalar(tx, "SELECT id FROM connections WHERE name = $n AND id IS NOT $i;", ("$n", name), ("$i", id)) is not null)
                throw new ArgumentException($"a connection named '{name}' already exists");

            // Non-secret values are kept in the row; a secret field carries no value there.
            var stored = new JsonArray();
            foreach (var f in fields)
            {
                var o = new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret };
                if (!f.Secret) o["value"] = f.Value ?? "";
                stored.Add(o);
            }
            var storedJson = stored.ToJsonString();

            var newSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var f in fields.Where(f => f.Secret))
                if (secrets.TryGetValue(f.Key, out var v) && v.Length > 0) newSecrets[f.Key] = v;

            var oldSecretKeys = new List<string>();
            if (id is null)
            {
                foreach (var f in fields.Where(f => f.Secret))
                    if (!newSecrets.ContainsKey(f.Key)) throw new ArgumentException($"'{f.Label}' is required");
                c.Exec(tx, "INSERT INTO connections (name, store_key, kind, fields, status, created_at, updated_at, uid, confirmed_at) VALUES ($n, $k, $kind, $f, 'untested', $t, $t, $u, $cf);",
                    ("$n", name), ("$kind", kind ?? "secret"), ("$k", Guid.NewGuid().ToString("N")), ("$f", storedJson), ("$t", now),
                    ("$u", ConnectionUids.Bytes(ConnectionUids.New(_clock.GetUtcNow()))), ("$cf", window ? now : null));
                id = c.ScalarLong(tx, "SELECT last_insert_rowid();");
            }
            else
            {
                var oldRow = c.Query(tx, "SELECT fields, name, kind FROM connections WHERE id = $i;", r => (Fields: r.GetString(0), Name: r.GetString(1), Kind: r.GetString(2)), ("$i", id))
                    .Cast<(string Fields, string Name, string Kind)?>().FirstOrDefault() ?? throw new ArgumentException("no such connection");
                var old = oldRow.Fields;
                var newKind = kind ?? oldRow.Kind;
                // Stored fields that cannot be read say nothing about where the Connection led, so they count as a change.
                var oldLead = TryLeadSignature(oldRow.Kind, old);
                var leadsChanged = oldRow.Name != name || oldRow.Kind != newKind || oldLead is null || oldLead != LeadSignature(newKind, storedJson);
                // A connection that could not be loaded at start, or whose stored fields cannot be read now, is saved as a new one: every secret
                // comes with its value again.
                if (!_broken.Contains(id.Value) && TryFields(old) is { } oldFields) oldSecretKeys = oldFields.Where(f => f.Secret).Select(f => f.Key).ToList();
                // A secret field added by an edit has nothing stored yet, so it must come with a value.
                foreach (var f in fields.Where(f => f.Secret && !oldSecretKeys.Contains(f.Key)))
                    if (!newSecrets.ContainsKey(f.Key)) throw new ArgumentException($"'{f.Label}' is required");
                c.Exec(tx, "UPDATE connections SET name = $n, fields = $f, kind = coalesce($kind, kind), updated_at = $t WHERE id = $i;",
                    ("$n", name), ("$f", storedJson), ("$kind", kind), ("$t", now), ("$i", id));
                // The Ready entries of the old name follow in this same transaction: a save that fails leaves them as they were.
                Teams.TeamReadyChecklist.FollowRename(c, tx, oldRow.Name, name);
                if (takeOver) c.Exec(tx, "UPDATE connections SET made_by_move = NULL WHERE id = $i;", ("$i", id));
                if (window) c.Exec(tx, "UPDATE connections SET confirmed_at = $t WHERE id = $i;", ("$t", now), ("$i", id));
                else if (takeOver && leadsChanged) c.Exec(tx, "UPDATE connections SET confirmed_at = NULL WHERE id = $i;", ("$i", id));
                if (newSecrets.Count > 0 && !keepStatus)
                    c.Exec(tx, "UPDATE connections SET status = 'untested', status_reason = NULL, tested_at = NULL WHERE id = $i;", ("$i", id));
            }

            // Store first, then commit: a store failure rolls the row back, so no row exists without its secrets.
            cid = id.Value;
            var storeKey = (string)c.Scalar(tx, "SELECT store_key FROM connections WHERE id = $i;", ("$i", cid))!;
            foreach (var (k, v) in newSecrets)
            {
                _ledger?.Record(Key(storeKey, k)); // before the store write: a crash between leaves a record for nothing, never a secret without one
                _store.Set(Key(storeKey, k), v);
            }
            tx.Commit();

            var keep = fields.Where(f => f.Secret).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var k in oldSecretKeys.Where(k => !keep.Contains(k)))
            {
                _store.Delete(Key(storeKey, k));
                _ledger?.Forget(Key(storeKey, k));
            }
            SecretScrubber.Set(this, cid, ScrubValues(fields, keep.Select(k => _store.Get(Key(storeKey, k))).OfType<string>().ToList()));
            _broken.Remove(cid);
        }
        Changed?.Invoke();
        return Get(cid)!;
    }

    /// <summary>
    /// Inserts a Connection row for a team move inside the caller's transaction: its secret fields are listed in <paramref name="fields"/> and have
    /// no stored value, the status is "untested" ("needs_reconnect" for kind "oauth": the sign-in is done again on this computer), and it gets a new
    /// store key and uid. It does not take the service's lock: <see cref="Save"/> takes that lock first and the database's write lock second, so
    /// taking them the other way round would block both. The secret is written afterwards by <see cref="Save"/> on the row's id, once the
    /// caller's transaction has committed; the caller raises <see cref="Changed"/> after its commit.
    /// </summary>
    /// <returns>The new row's id and uid, or null when a Connection of that name is already here (the unique name refused the insert).</returns>
    public (long Id, byte[] Uid)? CreateForMove(SqliteTransaction tx, string moveId, string name, string kind, IReadOnlyList<ConnectionField> fields)
    {
        if (string.IsNullOrWhiteSpace(moveId)) throw new ArgumentException("a move id is needed", nameof(moveId));
        if (kind is not ("secret" or "oauth" or "website" or "email")) throw new ArgumentException($"unknown connection kind '{kind}'");
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("a connection needs a name");
        if (fields.Select(f => f.Key).Distinct(StringComparer.Ordinal).Count() != fields.Count) throw new ArgumentException("field keys must be unique");
        var c = tx.Connection ?? throw new ArgumentException("the transaction has no connection");
        var stored = new JsonArray();
        foreach (var f in fields)
        {
            var o = new JsonObject { ["key"] = f.Key, ["label"] = f.Label, ["secret"] = f.Secret };
            if (!f.Secret) o["value"] = f.Value ?? "";
            stored.Add(o);
        }
        var now = _clock.GetUtcNow();
        var uid = ConnectionUids.Bytes(ConnectionUids.New(now));
        try
        {
            c.Exec(tx, "INSERT INTO connections (name, store_key, kind, fields, status, status_reason, created_at, updated_at, uid, made_by_move) VALUES ($n, $k, $kind, $f, $s, $r, $t, $t, $u, $m);",
                ("$n", name), ("$kind", kind), ("$m", moveId), ("$k", Guid.NewGuid().ToString("N")), ("$f", stored.ToJsonString()),
                ("$s", kind == "oauth" ? "needs_reconnect" : "untested"), ("$r", kind == "oauth" ? "sign in again on this computer" : null),
                ("$t", now.ToString("O")), ("$u", uid));
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 19 && c.Scalar(tx, "SELECT id FROM connections WHERE name = $n;", ("$n", name)) is not null)
        {
            return null;
        }
        return (c.ScalarLong(tx, "SELECT last_insert_rowid();"), uid);
    }

    /// <summary>
    /// Deletes a Connection only when <paramref name="check"/> says yes, and does the check and the delete in one transaction. The first statement
    /// writes to the row itself, so the database's write lock is held before anything is checked (a transaction that reads first and writes later
    /// can fail when another write comes between). <paramref name="check"/> runs in that transaction: the use guard, and whatever else the caller
    /// must change with the row (the record of what a move made). The stored secrets, the ledger entries and the scrubber entry are removed only
    /// after the commit, as <see cref="Remove"/> does.
    /// </summary>
    /// <returns>True when the row was deleted; false when it is not here (nothing is checked) or the check said no (nothing is changed).</returns>
    public bool RemoveIf(long id, Func<SqliteTransaction, bool> check)
    {
        lock (_gate)
        {
            string storeKey, fieldsJson, name;
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                if (c.Exec(tx, "UPDATE connections SET id = id WHERE id = $i;", ("$i", id)) == 0) return false;
                if (!check(tx)) return false;
                var row = c.Query(tx, "SELECT store_key, fields, name FROM connections WHERE id = $i;", r => (r.GetString(0), r.GetString(1), r.GetString(2)), ("$i", id));
                if (row.Count == 0) return false;
                (storeKey, fieldsJson, name) = row[0];
                Teams.TeamReadyChecklist.FollowDelete(c, tx, id, name);
                c.Exec(tx, "DELETE FROM connections WHERE id = $i;", ("$i", id));
                tx.Commit();
            }
            List<ConnectionField> fields;
            try { fields = Fields(fieldsJson); }
            catch (Exception e) when (IsLoadFailure(e)) { fields = []; }
            DeleteSecrets(name, storeKey, fields);
            SecretScrubber.Forget(this, id);
            _broken.Remove(id);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// True when a team move made this Connection and the person has not taken it over (their own save or a completed sign-in). Read from the
    /// row, never from the record of what a move made. It is not part of <see cref="ConnectionView"/>: it never reaches the page or a package.
    /// </summary>
    public bool MadeByMove(long id)
    {
        using var c = Open();
        return c.Scalar("SELECT made_by_move FROM connections WHERE id = $i;", ("$i", id)) is string { Length: > 0 };
    }

    /// <summary>True when the current actor is this computer's own window (not the cloud viewer, the Concierge, an agent, a trigger, or nobody).</summary>
    public static bool AtWindow => Provenance.Actor.Current?.Via == Provenance.Actor.App;

    /// <summary>
    /// True when the Connection was confirmed at this computer's own window and nothing since has changed where it leads. A team move writes a
    /// secret by name only into such a Connection. Read from the row; never part of <see cref="ConnectionView"/>, a package or an RPC result.
    /// </summary>
    public bool IsConfirmed(long id)
    {
        using var c = Open();
        return c.Scalar("SELECT confirmed_at FROM connections WHERE id = $i;", ("$i", id)) is string { Length: > 0 };
    }

    /// <summary>
    /// Clears the confirmation of a Connection an entry (an API, an MCP server, a mailbox, a website, a host task) was saved to use, when that
    /// entry was made or changed anywhere but this computer's window. Called BEFORE the entry is written, so a stop in between leaves the
    /// Connection unconfirmed, never the entry pointing elsewhere with the confirmation intact.
    /// </summary>
    /// <param name="atWindow">Null reads the current actor.</param>
    public void EntryChanged(long? connectionId, bool? atWindow = null)
    {
        if (connectionId is not { } id || (atWindow ?? AtWindow)) return;
        using var c = Open();
        c.Exec("UPDATE connections SET confirmed_at = NULL WHERE id = $i AND confirmed_at IS NOT NULL;", ("$i", id));
    }

    /// <summary>Same as <see cref="EntryChanged(long?, bool?)"/>, inside the caller's transaction (a team move's own writes).</summary>
    public static void EntryChanged(SqliteConnection c, SqliteTransaction tx, long? connectionId, bool atWindow)
    {
        if (connectionId is not { } id || atWindow) return;
        c.Exec(tx, "UPDATE connections SET confirmed_at = NULL WHERE id = $i AND confirmed_at IS NOT NULL;", ("$i", id));
    }

    /// <summary>
    /// What says where a Connection leads: each field's key and secret flag, and the value of each plain one, in key order. A sign-in's tokens,
    /// their expiry and the granted scopes come and go with every sign-in and are left out.
    /// </summary>
    private static string? TryLeadSignature(string kind, string fieldsJson)
    {
        try { return LeadSignature(kind, fieldsJson); }
        catch (Exception e) when (IsLoadFailure(e)) { return null; }
    }

    private static string LeadSignature(string kind, string fieldsJson)
    {
        var parts = new List<string>();
        foreach (var f in Fields(fieldsJson))
        {
            if (kind == "oauth" && f.Key is "access_token" or "refresh_token" or "expires_at" or "granted_scopes") continue;
            parts.Add(f.Key + (f.Secret ? "\u0001S" : "\u0001P" + f.Value));
        }
        parts.Sort(StringComparer.Ordinal);
        return string.Join('\u0002', parts);
    }

    public IReadOnlyList<ConnectionView> List() => Rows().Select(View).ToList();

    public ConnectionView? Get(long id) => Rows(id).Select(View).FirstOrDefault();

    /// <summary>One Connection's name and status, without reading its secrets (null: no such connection).</summary>
    public ConnectionBrief? Brief(long id) => Rows(id).Select(BriefOf).FirstOrDefault();

    /// <summary>The Connections that need the person: marked "needs reconnect", or not loadable at start. No secret is read.</summary>
    public IReadOnlyList<ConnectionBrief> NeedingReconnect() => Rows().Select(BriefOf).Where(b => b.Status == "needs_reconnect").ToList();

    /// <summary>
    /// Every Connection as the doctor needs it: id, name, kind, status and store key. Read-only: it never touches the credential
    /// store. It waits for a save in progress, so a Connection whose secrets are being written is not missed.
    /// </summary>
    public IReadOnlyList<ConnectionIndexEntry> Index()
    {
        lock (_gate)
            return Rows().Select(r => new ConnectionIndexEntry(r.Id, r.Name, r.Kind, BriefOf(r).Status, r.StoreKey)).ToList();
    }

    /// <summary>
    /// Every Connection with the keys of its secret fields, for a backup's sidecar. It never reads a value: whether a secret is
    /// set comes from the store's existence check (<see cref="Ops.ICredentialIndex.Has"/>). A store without one, or one that
    /// fails the check, gets those keys in <see cref="ConnectionSecretKeys.Unknown"/> instead.
    /// </summary>
    public IReadOnlyList<ConnectionSecretKeys> SecretKeys()
    {
        var index = _store as Ops.ICredentialIndex;
        lock (_gate)
            return Rows().Select(r =>
            {
                List<ConnectionField> fields;
                try { fields = Fields(r.FieldsJson); }
                catch (Exception e) when (IsLoadFailure(e)) { fields = []; }
                var set = new List<string>();
                var unknown = new List<string>();
                var failed = new List<string>();
                foreach (var f in fields.Where(f => f.Secret))
                {
                    bool? has;
                    try { has = index?.Has(Key(r.StoreKey, f.Key)); }
                    catch (CredentialStoreException) { has = null; failed.Add(f.Key); }
                    catch (NotSupportedException) { has = null; }
                    if (has is null) unknown.Add(f.Key);
                    else if (has.Value) set.Add(f.Key);
                }
                return new ConnectionSecretKeys(r.Id, r.Name, r.Kind, set, unknown) { SecretFields = [.. fields.Where(f => f.Secret).Select(f => f.Key)], Failed = failed };
            }).ToList();
    }

    private bool IsBroken(long id)
    {
        lock (_gate) return _broken.Contains(id);
    }

    /// <summary>Whether the Connection's stored fields cannot be read (it could not be loaded at start, or they broke since). No secret is read.</summary>
    public bool FieldsUnreadable(long id)
    {
        if (IsBroken(id)) return true;
        return Rows(id).Cast<Row?>().FirstOrDefault() is { } r && TryFields(r.FieldsJson) is null;
    }

    /// <summary>Whether an MCP server uses this Connection for its sign-in (read from the server's row, never from the text of <see cref="ConnectionView.UsedBy"/>).</summary>
    public bool UsedByMcpServer(long id)
    {
        using var c = Open();
        return c.ScalarLong("SELECT count(*) FROM mcp_servers WHERE connection_id = $i;", ("$i", id)) > 0;
    }

    // Fields that cannot be read count as broken here too, so every reader agrees with the Connections list without a restart.
    private ConnectionBrief BriefOf(Row r) =>
        IsBroken(r.Id) || TryFields(r.FieldsJson) is null ? new ConnectionBrief(r.Id, r.Name, "needs_reconnect", BrokenReason) : new ConnectionBrief(r.Id, r.Name, r.Status, r.StatusReason);

    /// <summary>
    /// The row's random store key (null: no such connection). A website login's browser session is kept under the partition
    /// "persist:website-" + this key, for the same reason secrets are: ids restart at 1 in every data dir.
    /// </summary>
    internal string? StoreKeyOf(long id) => Rows(id).Cast<Row?>().FirstOrDefault()?.StoreKey;

    public bool Remove(long id)
    {
        lock (_gate)
        {
            var row = Rows(id).Cast<Row?>().FirstOrDefault();
            if (row is null) return false;
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                Teams.TeamReadyChecklist.FollowDelete(c, tx, id, row.Value.Name);
                c.Exec(tx, "DELETE FROM connections WHERE id = $i;", ("$i", id));
                tx.Commit();
            }
            List<ConnectionField> fields;
            try { fields = Fields(row.Value.FieldsJson); }
            catch (Exception e) when (IsLoadFailure(e)) { fields = []; } // unreadable fields: nothing to find in the store by them
            DeleteSecrets(row.Value.Name, row.Value.StoreKey, fields);
            SecretScrubber.Forget(this, id);
            _broken.Remove(id);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Deletes each secret field of a removed Connection on its own: a store that fails on one field is logged by the Connection's name and the field's
    /// name (never a value or the exception's message) and the other fields are still deleted.
    /// </summary>
    private void DeleteSecrets(string connectionName, string storeKey, IEnumerable<ConnectionField> fields)
    {
        foreach (var f in fields.Where(f => f.Secret))
        {
            try
            {
                _store.Delete(Key(storeKey, f.Key));
                // Only a delete that succeeded is forgotten: a key left in the store stays in the ledger, so Health still finds it.
                try { _ledger?.Forget(Key(storeKey, f.Key)); } catch (Exception) { }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                try { _log($"connections: the stored value of field '{f.Key}' of connection '{connectionName}' could not be deleted ({e.GetType().Name})"); } catch (Exception) { }
            }
        }
    }

    /// <summary>
    /// The secret values by field key. Host only: never put this in an RPC result, a log or an agent's output. A connection that could
    /// not be loaded at start has none (its values are not in the scrubber, so they are never sent), and neither has one whose stored fields
    /// cannot be read now. A failing credential store still throws <see cref="CredentialStoreException"/>.
    /// </summary>
    public IReadOnlyDictionary<string, string> Secrets(long id)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (IsBroken(id)) return map;
        foreach (var r in Rows(id))
            foreach (var f in (TryFields(r.FieldsJson) ?? []).Where(f => f.Secret))
                if (_store.Get(Key(r.StoreKey, f.Key)) is { Length: > 0 } v) map[f.Key] = v;
        return map;
    }

    public void MarkStatus(long id, string status, string? reason)
    {
        if (status is not ("untested" or "works" or "needs_reconnect")) throw new ArgumentException($"unknown status '{status}'");
        using (var c = Open())
        {
            var now = _clock.GetUtcNow().ToString("O");
            c.Exec("UPDATE connections SET status = $s, status_reason = $r, tested_at = $t, updated_at = $t WHERE id = $i;",
                ("$s", status), ("$r", reason is null ? null : SecretScrubber.Scrub(reason)), ("$t", now), ("$i", id));
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// The id of an existing connection holding exactly the same secret values, compared as a multiset whatever their field keys (a key
    /// pasted for an API's "X-API-Key" matches a connection that keeps it as "token"). Never one with no secrets. When
    /// <paramref name="plain"/> is given, the non-secret values (a user name) must match too, so bob's password never reuses alice's sign-in.
    /// </summary>
    public long? FindIdentical(IReadOnlyDictionary<string, string> secrets, IEnumerable<string?>? plain = null)
    {
        if (secrets.Count == 0) return null;
        var wanted = secrets.Values.Order(StringComparer.Ordinal).ToList();
        var wantedPlain = plain?.Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Order(StringComparer.Ordinal).ToList();
        foreach (var r in Rows())
        {
            if (wantedPlain is not null)
            {
                List<ConnectionField> stored;
                try { stored = Fields(r.FieldsJson); }
                catch (Exception e) when (IsLoadFailure(e)) { continue; }
                var mine0 = stored.Where(f => !f.Secret && !string.IsNullOrEmpty(f.Value)).Select(f => f.Value!).Order(StringComparer.Ordinal);
                if (!mine0.SequenceEqual(wantedPlain, StringComparer.Ordinal)) continue;
            }
            IReadOnlyDictionary<string, string> mine;
            try { mine = Secrets(r.Id); }
            catch (Exception e) when (IsLoadFailure(e)) { continue; }
            if (mine.Count == wanted.Count && mine.Values.Order(StringComparer.Ordinal).SequenceEqual(wanted, StringComparer.Ordinal)) return r.Id;
        }
        return null;
    }

    private ConnectionView View(Row r)
    {
        var broken = IsBroken(r.Id);
        List<ConnectionField> stored;
        try { stored = Fields(r.FieldsJson); }
        catch (Exception e) when (IsLoadFailure(e)) { stored = []; broken = true; }
        IReadOnlyDictionary<string, string> secrets = new Dictionary<string, string>();
        if (!broken)
        {
            try { secrets = Secrets(r.Id); }
            catch (CredentialStoreException) { /* shown as not set */ }
        }
        if (broken)
            return new ConnectionView(r.Id, r.Name, r.Kind,
                stored.Select(f => new ConnectionFieldView(f.Key, f.Label, f.Secret, f.Secret ? null : f.Value, !f.Secret && f.Value is { Length: > 0 })).ToList(),
                "needs_reconnect", BrokenReason, r.TestedAt, UsedBy(r.Id));
        var fields = stored.Select(f => f.Secret
            ? new ConnectionFieldView(f.Key, f.Label, true, secrets.TryGetValue(f.Key, out var s) ? Mask(s) : null, secrets.ContainsKey(f.Key))
            : new ConnectionFieldView(f.Key, f.Label, false, f.Value, f.Value is { Length: > 0 })).ToList();
        return new ConnectionView(r.Id, r.Name, r.Kind, fields, r.Status, r.StatusReason, r.TestedAt, UsedBy(r.Id));
    }

    private List<string> UsedBy(long id)
    {
        using var c = Open();
        return c.Query("SELECT name FROM apis WHERE connection_id = $i UNION ALL SELECT 'MCP: ' || name FROM mcp_servers WHERE connection_id = $i UNION ALL SELECT 'Email: ' || name FROM email_integrations WHERE connection_id = $i ORDER BY 1 COLLATE NOCASE;",
            r => r.GetString(0),
            ("$i", id));
    }

    /// <summary>
    /// The host tasks that take an environment variable from this Connection (host_tasks.env_from_connections), by team and task
    /// name, sorted. Removing the Connection stays allowed: those tasks then refuse to start until it is back or the task changes.
    /// </summary>
    public IReadOnlyList<ConnectionTaskUse> UsedByTasks(long id)
    {
        using var c = Open();
        return c.Query("""
            SELECT DISTINCT t.team_id, t.name FROM host_tasks t, json_each(t.env_from_connections) b
            WHERE CAST(json_extract(b.value, '$.connectionId') AS TEXT) = $i ORDER BY t.team_id, t.name;
            """,
            r => new ConnectionTaskUse(r.GetInt64(0), r.GetString(1)),
            ("$i", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    private readonly record struct Row(long Id, string Name, string StoreKey, string Kind, string FieldsJson, string Status, string? StatusReason, string? TestedAt);

    private List<Row> Rows(long? id = null)
    {
        using var c = Open();
        using var cmd = c.Command("SELECT id, name, store_key, kind, fields, status, status_reason, tested_at FROM connections WHERE ($i IS NULL OR id = $i) ORDER BY name COLLATE NOCASE;",
            ("$i", id));
        using var r = cmd.ExecuteReader();
        var list = new List<Row>();
        while (r.Read())
            list.Add(new Row(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                r.StringOrNull(6), r.StringOrNull(7)));
        return list;
    }

    /// <summary>The stored fields, or null when they cannot be read.</summary>
    private static List<ConnectionField>? TryFields(string json)
    {
        try { return Fields(json); }
        catch (Exception e) when (IsLoadFailure(e)) { return null; }
    }

    private static List<ConnectionField> Fields(string json)
    {
        var list = new List<ConnectionField>();
        foreach (var e in JsonDocument.Parse(json).RootElement.EnumerateArray())
            list.Add(new ConnectionField(e.GetProperty("key").GetString()!, e.GetProperty("label").GetString()!, e.GetProperty("secret").GetBoolean(),
                e.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null));
        return list;
    }

    private SqliteConnection Open()
    {
        var c = Storage.Db.Open(_cs);
        return c;
    }
}
