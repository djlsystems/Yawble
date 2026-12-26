using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Concierge;

public sealed record ConciergeToolUse(string Name, string? Detail);

public sealed record ConversationRow(string Id, string Title, string Cli, long? TeamId, string CreatedAt, string UpdatedAt, int Unread = 0);

public sealed record ConciergeMessageRow(
    long Id, string ConversationId, string Role, string Text, string At, string? State, string? Error,
    IReadOnlyList<ConciergeToolUse> Tools, string? Cli, string? RunKey, string? Team = null, string? Kind = null, long? Seq = null);

/// <summary>The Concierge's notes now: the text, the version it is at (0: none kept yet) and when it was saved.</summary>
public sealed record ConciergeNotesState(string Text, int Version, string? UpdatedAt);

/// <summary>A kept write of the Concierge's notes (0078): who wrote it (concierge | person), when, and how long it is.</summary>
public sealed record ConciergeNotesVersion(int Version, string Writer, string At, int Chars);

/// <summary>A follow-up the Concierge keeps in a conversation: a deliverable it dispatched, or a whole team (0013).</summary>
public sealed record WatchRow(
    long Id, string ConversationId, string Team, long? Deliverable, string What, bool FollowUp, long SinceSeq,
    string CreatedAt, string ExpiresAt, string State, string? EndedAt);

/// <summary>The Concierge's conversations, their messages, its notes (0012_concierge.sql) and its watches (0013).</summary>
public sealed class ConciergeStore(string connectionString, TimeProvider? clock = null)
{
    public string ConnectionString => connectionString;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Now() => _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    public ConversationRow Create(string id, string title, string cli, long? teamId)
    {
        var now = Now();
        Exec("INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES ($id, $t, $c, $team, $now, $now);",
            ("$id", id), ("$t", title), ("$c", cli), ("$team", (object?)teamId ?? DBNull.Value), ("$now", now));
        return Get(id)!;
    }

    public IReadOnlyList<ConversationRow> List() => Conversations("ORDER BY updated_at DESC, rowid DESC");

    public ConversationRow? Get(string id) => Conversations("WHERE id = $id", ("$id", id)).SingleOrDefault();

    public void Rename(string id, string title) => Exec("UPDATE concierge_conversations SET title = $t WHERE id = $id;", ("$t", title), ("$id", id));

    public void SetTeam(string id, long? teamId) =>
        Exec("UPDATE concierge_conversations SET team_id = $team WHERE id = $id;", ("$team", (object?)teamId ?? DBNull.Value), ("$id", id));

    public void SetCli(string id, string cli) => Exec("UPDATE concierge_conversations SET cli = $c WHERE id = $id;", ("$c", cli), ("$id", id));

    /// <summary>Deletes a conversation with its messages, watches and plans: all of them, or none.</summary>
    public bool Delete(string id)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var deleted = 0;
        foreach (var sql in new[]
                 {
                     "DELETE FROM concierge_plan_steps WHERE plan_id IN (SELECT id FROM concierge_plans WHERE conversation_id = $id);",
                     "DELETE FROM concierge_plans WHERE conversation_id = $id;",
                     "DELETE FROM concierge_watches WHERE conversation_id = $id;",
                     "DELETE FROM concierge_messages WHERE conversation_id = $id;",
                     "DELETE FROM concierge_conversations WHERE id = $id;",
                 })
        {
            deleted = c.Exec(tx, sql, ("$id", id));
        }
        tx.Commit();
        return deleted > 0;
    }

    public long AddMessage(string conversationId, string role, string text, string? state = null, string? error = null,
        IReadOnlyList<ConciergeToolUse>? tools = null, string? cli = null, string? runKey = null)
    {
        // The message and its conversation's "last updated" time are written together: both, or neither.
        var now = Now();
        using var c = Open();
        using var tx = c.BeginTransaction();
        c.Exec(tx, "UPDATE concierge_conversations SET updated_at = $now WHERE id = $id;", ("$now", now), ("$id", conversationId));
        var id = c.ScalarLong(tx, """
            INSERT INTO concierge_messages (conversation_id, role, text, at, state, error, tools, cli, run_key)
            VALUES ($c, $r, $t, $at, $s, $e, $tools, $cli, $rk) RETURNING id;
            """,
            ("$c", conversationId), ("$r", role), ("$t", text), ("$at", now), ("$s", state), ("$e", error),
            ("$tools", JsonSerializer.Serialize(tools ?? [], Json)), ("$cli", cli), ("$rk", runKey));
        tx.Commit();
        return id;
    }

    public IReadOnlyList<ConciergeMessageRow> Messages(string conversationId)
    {
        using var c = Open();
        using var cmd = c.Command($"SELECT id, conversation_id, role, text, at, state, error, tools, cli, run_key, {TeamLink.NameOf("team_id", "team")}, kind, seq FROM concierge_messages WHERE conversation_id = $c ORDER BY id;",
            ("$c", conversationId));
        using var r = cmd.ExecuteReader();
        var list = new List<ConciergeMessageRow>();
        while (r.Read())
        {
            list.Add(new ConciergeMessageRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.StringOrNull(5), r.StringOrNull(6),
                JsonSerializer.Deserialize<List<ConciergeToolUse>>(r.GetString(7), Json) ?? [],
                r.StringOrNull(8), r.StringOrNull(9),
                r.StringOrNull(10), r.StringOrNull(11), r.LongOrNull(12)));
        }
        return list;
    }

    /// <summary>An update about a team, posted by the core (no agent ran): counts as unread until the person opens the chat.</summary>
    public long AddUpdate(string conversationId, string text, string team, string kind, long? seq)
    {
        using var c = Open();
        return c.InTransaction(tx => AddUpdate(c, tx, conversationId, text, team, kind, seq));
    }

    /// <summary>The same in the caller's transaction, so the update is kept with what it tells of or not at all.</summary>
    internal long AddUpdate(SqliteConnection c, SqliteTransaction tx, string conversationId, string text, string team, string kind, long? seq)
    {
        var now = Now();
        c.Exec(tx, "UPDATE concierge_conversations SET updated_at = $now, unread = unread + 1 WHERE id = $id;", ("$now", now), ("$id", conversationId));
        return c.ScalarLong(tx, $"""
            INSERT INTO concierge_messages (conversation_id, role, text, at, team, team_id, kind, seq)
            VALUES ($c, 'update', $t, $at, $team, {TeamLink.IdOf("$team")}, $kind, $seq) RETURNING id;
            """,
            ("$c", conversationId), ("$t", text), ("$at", now), ("$team", team), ("$kind", kind), ("$seq", (object?)seq ?? DBNull.Value));
    }

    public ConciergeMessageRow? Message(long id) =>
        Messages(Scalar<string>("SELECT conversation_id FROM concierge_messages WHERE id = $id;", ("$id", id)) ?? "").FirstOrDefault(m => m.Id == id);

    public void MarkRead(string id) => Exec("UPDATE concierge_conversations SET unread = 0 WHERE id = $id;", ("$id", id));

    // ---------------------------------------------------------------- watches

    public WatchRow AddWatch(string conversationId, string team, long? deliverable, string what, bool followUp, long sinceSeq, DateTimeOffset expires) =>
        Watches("WHERE id = $id", ("$id", Scalar($"""
            INSERT INTO concierge_watches (conversation_id, team, team_id, deliverable, what, follow_up, since_seq, created_at, expires_at, state)
            VALUES ($c, $team, {TeamLink.IdOf("$team")}, $wf, $what, $fu, $since, $now, $exp, 'active') RETURNING id;
            """,
            ("$c", conversationId), ("$team", team), ("$wf", (object?)deliverable ?? DBNull.Value), ("$what", what), ("$fu", followUp ? 1 : 0),
            ("$since", sinceSeq), ("$now", Now()), ("$exp", expires.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture))))).Single();

    public WatchRow? Watch(long id) => Watches("WHERE id = $id", ("$id", id)).SingleOrDefault();

    /// <summary>The active watches of one conversation, or of every conversation.</summary>
    public IReadOnlyList<WatchRow> ActiveWatches(string? conversationId = null) => conversationId is null
        ? Watches("WHERE state = 'active' ORDER BY id")
        : Watches("WHERE state = 'active' AND conversation_id = $c ORDER BY id", ("$c", conversationId));

    public bool EndWatch(long id, string state) =>
        Exec("UPDATE concierge_watches SET state = $s, ended_at = $now WHERE id = $id AND state = 'active';", ("$s", state), ("$now", Now()), ("$id", id)) > 0;

    public void SetWatchFollowUp(long id, bool followUp) =>
        Exec("UPDATE concierge_watches SET follow_up = $fu WHERE id = $id;", ("$fu", followUp ? 1 : 0), ("$id", id));

    /// <summary>Every active watch has seen the bus up to <paramref name="seq"/>.</summary>
    public void AdvanceWatches(long seq) =>
        Exec("UPDATE concierge_watches SET since_seq = $s WHERE state = 'active' AND since_seq < $s;", ("$s", seq));

    private IReadOnlyList<WatchRow> Watches(string where, params (string, object?)[] args)
    {
        using var c = Open();
        using var cmd = c.Command($"SELECT id, conversation_id, {TeamLink.NameOf("team_id", "team")}, deliverable, what, follow_up, since_seq, created_at, expires_at, state, ended_at FROM concierge_watches {where};",
            args);
        using var r = cmd.ExecuteReader();
        var list = new List<WatchRow>();
        while (r.Read())
        {
            list.Add(new WatchRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.LongOrNull(3), r.GetString(4),
                r.GetInt64(5) != 0, r.GetInt64(6), r.GetString(7), r.GetString(8), r.GetString(9), r.StringOrNull(10)));
        }
        return list;
    }

    public string Notes()
    {
        using var c = Open();
        return c.Scalar("SELECT text FROM concierge_notes WHERE id = 1;") as string ?? "";
    }

    /// <summary>The notes now and the version they are at (0: never written since versions were kept).</summary>
    public ConciergeNotesState NotesNow()
    {
        using var c = Open();
        var row = c.QueryFirst("SELECT text, updated_at FROM concierge_notes WHERE id = 1;", r => (Text: r.GetString(0), At: r.GetString(1)));
        var version = (int)c.ScalarLong("SELECT coalesce(max(version), 0) FROM concierge_notes_versions;");
        return new ConciergeNotesState(row.Text ?? "", version, row.At);
    }

    /// <summary>
    /// Saves the notes and keeps the write as a new version (the newest <see cref="NotesVersionsKept"/> are kept), in
    /// one transaction. <paramref name="writer"/>: <see cref="NotesWriterConcierge"/> or <see cref="NotesWriterPerson"/>.
    /// Returns the new version.
    /// </summary>
    public int SaveNotes(string text, string writer = NotesWriterConcierge)
    {
        using var c = Open();
        return c.InTransaction(tx =>
        {
            var now = Now();
            c.Exec(tx, "INSERT INTO concierge_notes (id, text, updated_at) VALUES (1, $t, $now) ON CONFLICT(id) DO UPDATE SET text = $t, updated_at = $now;",
                ("$t", text), ("$now", now));
            c.Exec(tx, "INSERT INTO concierge_notes_versions (text, writer, at) VALUES ($t, $w, $now);", ("$t", text), ("$w", writer), ("$now", now));
            var version = (int)c.ScalarLong(tx, "SELECT last_insert_rowid();");
            c.Exec(tx, "DELETE FROM concierge_notes_versions WHERE version <= $v - $keep;", ("$v", version), ("$keep", NotesVersionsKept));
            return version;
        });
    }

    /// <summary>The kept versions, newest first, without their text.</summary>
    public IReadOnlyList<ConciergeNotesVersion> NotesVersions()
    {
        using var c = Open();
        return c.Query("SELECT version, writer, at, length(text) FROM concierge_notes_versions ORDER BY version DESC;",
            r => new ConciergeNotesVersion((int)r.GetInt64(0), r.GetString(1), r.GetString(2), (int)r.GetInt64(3)));
    }

    /// <summary>One kept version's text, or null when it is not kept.</summary>
    public string? NotesVersionText(int version) =>
        Scalar<string>("SELECT text FROM concierge_notes_versions WHERE version = $v;", ("$v", version));

    public const int NotesVersionsKept = 50;
    public const string NotesWriterConcierge = "concierge", NotesWriterPerson = "person";

    /// <summary>The notes limits the person can pick (Settings > Concierge), in characters, and the default.</summary>
    public static readonly IReadOnlyList<int> NotesLimits = [16_000, 32_000, 64_000, 100_000];
    public const int DefaultNotesLimit = 32_000;
    private const string NotesLimitKey = "concierge.notesLimit";

    /// <summary>How long the Concierge's notes may be (Settings > Concierge); the whole notes go into every turn's prompt.</summary>
    public int NotesLimit() =>
        int.TryParse(Scalar<string>("SELECT value FROM app_meta WHERE key = $k;", ("$k", NotesLimitKey)), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && NotesLimits.Contains(n) ? n : DefaultNotesLimit;

    private const string LessonsLimitKey = "concierge.lessonsLimit";

    /// <summary>How long the Concierge's lessons (concierge_retros) may be (Settings > Concierge); they go into every turn's prompt.</summary>
    public int LessonsLimit() =>
        int.TryParse(Scalar<string>("SELECT value FROM app_meta WHERE key = $k;", ("$k", LessonsLimitKey)), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        && Skills.ConciergeRetros.Limits.Contains(n) ? n : Skills.ConciergeRetros.DefaultMaxChars;

    public int SetLessonsLimit(int limit)
    {
        if (!Skills.ConciergeRetros.Limits.Contains(limit)) throw new ArgumentException($"the lessons limit is one of {string.Join(", ", Skills.ConciergeRetros.Limits)} characters");
        Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v;",
            ("$k", LessonsLimitKey), ("$v", limit.ToString(CultureInfo.InvariantCulture)));
        return limit;
    }

    public int SetNotesLimit(int limit)
    {
        if (!NotesLimits.Contains(limit)) throw new ArgumentException($"the notes limit is one of {string.Join(", ", NotesLimits)} characters");
        Exec("INSERT INTO app_meta (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = $v;",
            ("$k", NotesLimitKey), ("$v", limit.ToString(CultureInfo.InvariantCulture)));
        return limit;
    }

    private IReadOnlyList<ConversationRow> Conversations(string where, params (string, object?)[] args)
    {
        using var c = Open();
        return c.Query($"SELECT id, title, cli, team_id, created_at, updated_at, unread FROM concierge_conversations {where};", r => new ConversationRow(r.GetString(0), r.GetString(1), r.GetString(2), r.LongOrNull(3), r.GetString(4), r.GetString(5), r.GetInt32(6)), args);
    }

    private SqliteConnection Open()
    {
        var c = Storage.Db.Open(connectionString);
        return c;
    }

    private int Exec(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        return c.Exec(sql, args);
    }

    private T? Scalar<T>(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        return c.Scalar(sql, args) is T t ? t : default;
    }

    private long Scalar(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        return c.ScalarLong(sql, args);
    }
}
