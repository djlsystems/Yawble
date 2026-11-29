using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Yawble.Core.Scripts;

/// <summary>A script as the database lists it: an index of its folder (<see cref="ScriptFolders"/> holds the files).</summary>
public sealed record ScriptRow(long Id, long TeamId, string Team, string Key, string Name, string Description, long MemberId, string Member,
    string? SavedCommit, int? TimeoutMin, int MaxTells, string CreatedAt, string UpdatedAt);

/// <summary>One run of a script.</summary>
/// <param name="StartedBy">"trigger:&lt;id&gt;", "tell", "agent:&lt;member&gt;", "person", "concierge", "program:&lt;name&gt;", or for a Test run "test:concierge" or "test:program:&lt;name&gt;" ("test": one whose starter is not known).</param>
/// <param name="Commit">The saved version it ran; null with <paramref name="Working"/> (the working files).</param>
public sealed record ScriptRunRow(long Id, long ScriptId, string StartedBy, JsonNode? Input, string Status, int? ExitCode, string? Reason,
    JsonNode? Result, string? Commit, bool Test, bool Working, int Restarts, string StartedAt, string? EndedAt, string Log, bool Debug = false);

/// <summary>A breakpoint: a line (counted from 1) of a file of a script (its path inside the script's folder, forward slashes).</summary>
public sealed record ScriptBreakpoint(string Path, int Line);

/// <summary>A waiting tell a run sent: its place in the run, what it asked (the fingerprint) and the deliverable it opened.</summary>
public sealed record ScriptTellRow(long RunId, int Ordinal, string Fingerprint, long Deliverable, string Team, string Member);

public static class ScriptRunStatus
{
    public const string Running = "running", Succeeded = "succeeded", Failed = "failed", Stopped = "stopped",
        TimedOut = "timed_out", Interrupted = "interrupted", Skipped = "skipped";
}

/// <summary>The scripts, their runs, their saved values and their runs' waiting tells (migration 0065), and their breakpoints (0069).</summary>
public sealed class ScriptStore(string connectionString, TimeProvider? clock = null)
{
    /// <summary>A run's log keeps its last part: this many characters.</summary>
    public const int LogLimit = 256 * 1024;

    /// <summary>The largest result (<c>output()</c>) or saved value a run may store, as JSON text.</summary>
    public const int ValueLimit = 64 * 1024;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private const string ScriptColumns =
        "s.id, s.team_id, t.name, s.key, s.name, s.description, s.member_id, m.name, s.saved_commit, s.timeout_min, s.max_tells, s.created_at, s.updated_at";
    private const string ScriptFrom = "FROM scripts s JOIN teams t ON t.id = s.team_id JOIN members m ON m.id = s.member_id";
    private const string RunColumns =
        "id, script_id, started_by, input, status, exit_code, reason, result, commit_sha, test, working, restarts, started_at, ended_at, log, debug";

    // ------------------------------------------------------------------ scripts

    public ScriptRow Add(long teamId, string key, string name, string description, long memberId)
    {
        var now = Now();
        var id = Scalar<long>("""
            INSERT INTO scripts (team_id, key, name, description, member_id, created_at, updated_at)
            VALUES ($t, $k, $n, $d, $m, $now, $now) RETURNING id;
            """, ("$t", teamId), ("$k", key), ("$n", name), ("$d", description), ("$m", memberId), ("$now", now));
        Execute("UPDATE members SET kind = 'script' WHERE id = $m;", ("$m", memberId));
        return Get(id)!;
    }

    public ScriptRow? Get(long id) => Scripts("WHERE s.id = $a", ("$a", id)).SingleOrDefault();

    public ScriptRow? Find(long teamId, string key) => Scripts("WHERE s.team_id = $a AND s.key = $b", ("$a", teamId), ("$b", key)).SingleOrDefault();

    public ScriptRow? OfMember(long memberId) => Scripts("WHERE s.member_id = $a", ("$a", memberId)).SingleOrDefault();

    /// <summary>The script whose member is "Team/Member" (any case); null when that is no script's member.</summary>
    public ScriptRow? OfQualifiedMember(string qualified) =>
        Scripts("WHERE t.name || '/' || m.name = $a COLLATE NOCASE", ("$a", qualified)).FirstOrDefault();

    public IReadOnlyList<ScriptRow> List(long? teamId = null) =>
        teamId is { } t ? Scripts("WHERE s.team_id = $a ORDER BY s.name COLLATE NOCASE", ("$a", t)) : Scripts("ORDER BY t.name COLLATE NOCASE, s.name COLLATE NOCASE");

    public bool IsScriptMember(long memberId) => Scalar<long>("SELECT COUNT(*) FROM scripts WHERE member_id = $m;", ("$m", memberId)) > 0;

    public void Describe(long id, string name, string description) =>
        Execute("UPDATE scripts SET name = $n, description = $d, updated_at = $now WHERE id = $i;", ("$n", name), ("$d", description), ("$now", Now()), ("$i", id));

    public void Saved(long id, string commit) =>
        Execute("UPDATE scripts SET saved_commit = $c, updated_at = $now WHERE id = $i;", ("$c", commit), ("$now", Now()), ("$i", id));

    public void Limits(long id, int? timeoutMin, int maxTells) =>
        Execute("UPDATE scripts SET timeout_min = $t, max_tells = $m, updated_at = $now WHERE id = $i;",
            ("$t", (object?)timeoutMin ?? DBNull.Value), ("$m", maxTells), ("$now", Now()), ("$i", id));

    /// <summary>Deletes the script's rows (runs, saved values). Its member row is the caller's to delete.</summary>
    public void Delete(long id) => Execute("DELETE FROM scripts WHERE id = $i;", ("$i", id));

    /// <summary>The script member's setting values (members.settings, a JSON object); empty when none are set.</summary>
    public JsonObject Settings(long memberId)
    {
        var text = Scalar<string?>("SELECT settings FROM members WHERE id = $m;", ("$m", memberId));
        return text is { Length: > 0 } && JsonNode.Parse(text) is JsonObject o ? o : [];
    }

    public void SetSettings(long memberId, JsonObject values) =>
        Execute("UPDATE members SET settings = $s WHERE id = $m;", ("$s", values.ToJsonString()), ("$m", memberId));

    // ------------------------------------------------------------------ runs

    public long StartRun(long scriptId, string startedBy, JsonNode? input, string? commit, bool test, bool working, int restarts = 0,
        string status = ScriptRunStatus.Running, string? reason = null, bool debug = false)
    {
        var ended = status == ScriptRunStatus.Running ? null : Now();
        return Scalar<long>("""
            INSERT INTO script_runs (script_id, started_by, input, status, reason, commit_sha, test, working, restarts, started_at, ended_at, debug)
            VALUES ($s, $by, $in, $st, $r, $c, $t, $w, $n, $now, $end, $d) RETURNING id;
            """, ("$s", scriptId), ("$by", startedBy), ("$in", (object?)input?.ToJsonString() ?? DBNull.Value), ("$st", status),
            ("$r", (object?)reason ?? DBNull.Value), ("$c", (object?)commit ?? DBNull.Value), ("$t", test ? 1 : 0), ("$w", working ? 1 : 0),
            ("$n", restarts), ("$now", Now()), ("$end", (object?)ended ?? DBNull.Value), ("$d", debug ? 1 : 0));
    }

    /// <summary>Adds to the run's log, keeping its last <see cref="LogLimit"/> characters.</summary>
    public void AppendLog(long runId, string text)
    {
        if (text.Length == 0) return;
        Execute("UPDATE script_runs SET log = substr(log || $t, -$n) WHERE id = $i;", ("$t", text), ("$n", LogLimit), ("$i", runId));
    }

    /// <summary>The run's result (<c>output()</c>); throws <see cref="ArgumentException"/> over <see cref="ValueLimit"/>.</summary>
    public void SetResult(long runId, JsonNode? result)
    {
        var text = result?.ToJsonString();
        if (text is { Length: > ValueLimit }) throw new ArgumentException($"the result is larger than {ValueLimit / 1024} KB");
        Execute("UPDATE script_runs SET result = $r WHERE id = $i;", ("$r", (object?)text ?? DBNull.Value), ("$i", runId));
    }

    public void EndRun(long runId, string status, int? exitCode, string? reason) =>
        Execute("UPDATE script_runs SET status = $s, exit_code = $e, reason = $r, ended_at = $now WHERE id = $i;",
            ("$s", status), ("$e", (object?)exitCode ?? DBNull.Value), ("$r", (object?)reason ?? DBNull.Value), ("$now", Now()), ("$i", runId));

    public ScriptRunRow? Run(long runId) => Runs($"SELECT {RunColumns} FROM script_runs WHERE id = $a", ("$a", runId)).SingleOrDefault();

    /// <summary>An ended run is deleted once it is older than this many days (the Script runs log's retention, unless the person set another).</summary>
    public const int RunRetentionDays = 30;

    /// <summary>Each script's newest ended runs, this many, are kept however old.</summary>
    public const int RunsAlwaysKept = 20;

    /// <summary>Whether a run had this id and its row is gone: pruned as old, or deleted with its script.</summary>
    public bool RunIsGone(long runId) =>
        runId > 0 && Scalar<long>("SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'script_runs'), 0);") >= runId && Run(runId) is null;

    /// <summary>What to say of a run id that has no row: there was never one, or it is no longer kept.</summary>
    public string NoRunText(long runId) => RunIsGone(runId)
        ? $"there is no script run {runId} any more: an ended run is deleted once it is older than the Script runs retention ({RunRetentionDays} days unless changed in Logs), " +
          $"apart from each script's newest {RunsAlwaysKept}, and a deleted script's runs go with it"
        : $"there is no script run {runId}";

    /// <summary>The latest runs, newest first: of one script, or of all.</summary>
    public IReadOnlyList<ScriptRunRow> Runs(long? scriptId, int limit) => scriptId is { } s
        ? Runs($"SELECT {RunColumns} FROM script_runs WHERE script_id = $a ORDER BY id DESC LIMIT $b", ("$a", s), ("$b", limit))
        : Runs($"SELECT {RunColumns} FROM script_runs ORDER BY id DESC LIMIT $a", ("$a", limit));

    /// <summary>Whether the script ever ran for real: a run that was not a Test run and was not skipped, whoever started it.</summary>
    public bool HasLiveRun(long scriptId) =>
        Scalar<long>("SELECT COUNT(*) FROM script_runs WHERE script_id = $a AND test = 0 AND status <> 'skipped';", ("$a", scriptId)) > 0;

    public IReadOnlyList<ScriptRunRow> RunningRuns() => Runs($"SELECT {RunColumns} FROM script_runs WHERE status = 'running' ORDER BY id");

    /// <summary>How many of the script's latest runs failed or timed out in a row. Test runs, skipped and stopped runs do not count either way.</summary>
    public int FailuresInARow(long scriptId)
    {
        var count = 0;
        foreach (var run in Runs($"SELECT {RunColumns} FROM script_runs WHERE script_id = $a AND test = 0 AND working = 0 ORDER BY id DESC LIMIT 20", ("$a", scriptId)))
        {
            if (run.Status is ScriptRunStatus.Failed or ScriptRunStatus.TimedOut) count++;
            else if (run.Status == ScriptRunStatus.Succeeded) break;
        }
        return count;
    }

    public long? FailureDecision(long scriptId) => Scalar<long?>("SELECT failure_decision_seq FROM scripts WHERE id = $i;", ("$i", scriptId));

    public void SetFailureDecision(long scriptId, long? seq) =>
        Execute("UPDATE scripts SET failure_decision_seq = $s WHERE id = $i;", ("$s", (object?)seq ?? DBNull.Value), ("$i", scriptId));

    // ------------------------------------------------------------------ saved values

    public IReadOnlyDictionary<string, JsonNode?> SavedAll(long scriptId, bool test)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name, value FROM script_saved WHERE script_id = $s AND test = $t ORDER BY name;";
        cmd.Parameters.AddWithValue("$s", scriptId);
        cmd.Parameters.AddWithValue("$t", test ? 1 : 0);
        using var r = cmd.ExecuteReader();
        var all = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        while (r.Read()) all[r.GetString(0)] = JsonNode.Parse(r.GetString(1));
        return all;
    }

    /// <summary>Stores a saved value (null removes it); throws <see cref="ArgumentException"/> for a bad name or over <see cref="ValueLimit"/>.</summary>
    public void SavedSet(long scriptId, string name, JsonNode? value, bool test)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200) throw new ArgumentException("a saved value needs a name of at most 200 characters");
        if (value is null)
        {
            Execute("DELETE FROM script_saved WHERE script_id = $s AND test = $t AND name = $n;", ("$s", scriptId), ("$t", test ? 1 : 0), ("$n", name));
            return;
        }
        var text = value.ToJsonString();
        if (text.Length > ValueLimit) throw new ArgumentException($"the saved value '{name}' is larger than {ValueLimit / 1024} KB");
        Execute("""
            INSERT INTO script_saved (script_id, test, name, value) VALUES ($s, $t, $n, $v)
            ON CONFLICT (script_id, test, name) DO UPDATE SET value = excluded.value;
            """, ("$s", scriptId), ("$t", test ? 1 : 0), ("$n", name), ("$v", text));
    }

    /// <summary>Forgets a Test run's own saved values (each Test run starts from none).</summary>
    public void SavedClearTest(long scriptId) => Execute("DELETE FROM script_saved WHERE script_id = $s AND test = 1;", ("$s", scriptId));

    // ------------------------------------------------------------------ breakpoints (migration 0069)

    /// <summary>The most breakpoints one script keeps.</summary>
    public const int MaxBreakpoints = 200;

    /// <summary>The script's breakpoints, by file and line.</summary>
    public IReadOnlyList<ScriptBreakpoint> Breakpoints(long scriptId)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, line FROM script_breakpoints WHERE script_id = $s ORDER BY path, line;";
        cmd.Parameters.AddWithValue("$s", scriptId);
        using var r = cmd.ExecuteReader();
        var list = new List<ScriptBreakpoint>();
        while (r.Read()) list.Add(new ScriptBreakpoint(r.GetString(0), r.GetInt32(1)));
        return list;
    }

    /// <summary>
    /// Sets the breakpoints of one file of the script: these lines and no others. Throws <see cref="ArgumentException"/>
    /// for a line below 1 or when the script would keep more than <see cref="MaxBreakpoints"/>.
    /// </summary>
    public void SetBreakpoints(long scriptId, string path, IEnumerable<int> lines)
    {
        var wanted = lines.Distinct().Order().ToList();
        if (string.IsNullOrWhiteSpace(path) || path.Length > 400) throw new ArgumentException("a breakpoint needs its file");
        if (wanted.Any(l => l < 1)) throw new ArgumentException("a breakpoint's line is 1 or more");
        using var c = Storage.Db.Open(connectionString);
        using var tx = c.BeginTransaction();
        long Run(string sql, params (string, object)[] args)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
            return cmd.ExecuteScalar() is long n1 ? n1 : 0;
        }
        Run("DELETE FROM script_breakpoints WHERE script_id = $s AND path = $p;", ("$s", scriptId), ("$p", path));
        foreach (var line in wanted)
            Run("INSERT INTO script_breakpoints (script_id, path, line) VALUES ($s, $p, $l);", ("$s", scriptId), ("$p", path), ("$l", line));
        if (Run("SELECT COUNT(*) FROM script_breakpoints WHERE script_id = $s;", ("$s", scriptId)) > MaxBreakpoints)
            throw new ArgumentException($"a script keeps at most {MaxBreakpoints} breakpoints");
        tx.Commit();
    }

    /// <summary>A breakpoint the run found on a line that cannot hold one is kept on the line it moved to. False: it is no longer there to move.</summary>
    public bool MoveBreakpoint(long scriptId, string path, int from, int to)
    {
        if (to < 1 || from == to) return false;
        return Scalar<long>("""
            UPDATE OR REPLACE script_breakpoints SET line = $to WHERE script_id = $s AND path = $p AND line = $from;
            SELECT changes();
            """, ("$s", scriptId), ("$p", path), ("$from", from), ("$to", to)) > 0;
    }

    /// <summary>A file of the script was renamed (a folder: every file under it): its breakpoints go with it.</summary>
    public void RenameBreakpoints(long scriptId, string from, string to) =>
        Execute("""
            UPDATE OR REPLACE script_breakpoints SET path = CASE WHEN path = $f THEN $t ELSE $t || substr(path, length($f) + 1) END
            WHERE script_id = $s AND (path = $f OR substr(path, 1, length($f) + 1) = $f || '/');
            """, ("$s", scriptId), ("$f", from), ("$t", to));

    /// <summary>A file of the script was deleted (a folder: every file under it): its breakpoints go.</summary>
    public void DeleteBreakpoints(long scriptId, string path) =>
        Execute("DELETE FROM script_breakpoints WHERE script_id = $s AND (path = $p OR substr(path, 1, length($p) + 1) = $p || '/');", ("$s", scriptId), ("$p", path));

    // ------------------------------------------------------------------ waiting tells

    public void TellSent(long runId, int ordinal, string fingerprint, long deliverable, string team, string member) =>
        Execute("INSERT INTO script_tells (run_id, ordinal, fingerprint, deliverable, team, member) VALUES ($r, $o, $f, $d, $t, $m);",
            ("$r", runId), ("$o", ordinal), ("$f", fingerprint), ("$d", deliverable), ("$t", team), ("$m", member));

    public IReadOnlyList<ScriptTellRow> TellsOf(long runId)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_id, ordinal, fingerprint, deliverable, team, member FROM script_tells WHERE run_id = $r ORDER BY ordinal;";
        cmd.Parameters.AddWithValue("$r", runId);
        using var r = cmd.ExecuteReader();
        var list = new List<ScriptTellRow>();
        while (r.Read()) list.Add(new ScriptTellRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5)));
        return list;
    }

    // ------------------------------------------------------------------ the app's script settings (app_defaults)

    public const string TellOtherTeamsKey = "scripts.tellOtherTeams";

    /// <summary>Settings > Scripts: whether a script's tell may go to another team (on unless the person turned it off).</summary>
    public bool TellOtherTeams() =>
        Scalar<string?>("SELECT value FROM app_defaults WHERE key = $k;", ("$k", TellOtherTeamsKey)) is not { } v
        || !string.Equals(v.Trim(), "false", StringComparison.OrdinalIgnoreCase);

    public void SetTellOtherTeams(bool on) =>
        Execute("""
            INSERT INTO app_defaults (key, value, updated_at) VALUES ($k, $v, $t)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """, ("$k", TellOtherTeamsKey), ("$v", on ? "true" : "false"), ("$t", Now()));

    public const string RunLimitKey = "scripts.runLimit";
    public const int DefaultRunLimit = 4, MinRunLimit = 1, MaxRunLimit = 16;

    /// <summary>Settings > Scripts: how many script runs go at once (4 unless the person set another number from 1 to 16).</summary>
    public int RunLimit() =>
        int.TryParse(Scalar<string?>("SELECT value FROM app_defaults WHERE key = $k;", ("$k", RunLimitKey)), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, MinRunLimit, MaxRunLimit) : DefaultRunLimit;

    /// <summary>Throws <see cref="ArgumentException"/> outside 1 to 16.</summary>
    public void SetRunLimit(int limit)
    {
        if (limit is < MinRunLimit or > MaxRunLimit) throw new ArgumentException($"the number of script runs at once is between {MinRunLimit} and {MaxRunLimit}");
        Execute("""
            INSERT INTO app_defaults (key, value, updated_at) VALUES ($k, $v, $t)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """, ("$k", RunLimitKey), ("$v", limit.ToString(CultureInfo.InvariantCulture)), ("$t", Now()));
    }

    // ------------------------------------------------------------------ folder fires that wait for a run to end (app_defaults)

    /// <summary>A script's waiting folder fires are kept under this key and the script's id, so they outlive the app closing.</summary>
    public const string FolderQueueKeyPrefix = "scripts.folderQueue.";

    /// <summary>The script's waiting folder fires as JSON (Scripts.ScriptFolderQueue); null when none wait.</summary>
    public string? FolderQueue(long scriptId) =>
        Scalar<string?>("SELECT value FROM app_defaults WHERE key = $k;", ("$k", FolderQueueKeyPrefix + scriptId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Keeps the script's waiting folder fires; null forgets them.</summary>
    public void SetFolderQueue(long scriptId, string? json)
    {
        var key = FolderQueueKeyPrefix + scriptId.ToString(CultureInfo.InvariantCulture);
        if (json is null) Execute("DELETE FROM app_defaults WHERE key = $k;", ("$k", key));
        else Execute("""
            INSERT INTO app_defaults (key, value, updated_at) VALUES ($k, $v, $t)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """, ("$k", key), ("$v", json), ("$t", Now()));
    }

    /// <summary>The scripts that have folder fires waiting.</summary>
    public IReadOnlyList<long> ScriptsWithFolderQueue()
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT key FROM app_defaults WHERE key LIKE $p ORDER BY key;";
        cmd.Parameters.AddWithValue("$p", FolderQueueKeyPrefix + "%");
        using var r = cmd.ExecuteReader();
        var ids = new List<long>();
        while (r.Read())
            if (long.TryParse(r.GetString(0)[FolderQueueKeyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
        return ids;
    }

    // ------------------------------------------------------------------ plumbing

    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private List<ScriptRow> Scripts(string tail, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {ScriptColumns} {ScriptFrom} {tail};";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<ScriptRow>();
        while (r.Read())
            list.Add(new ScriptRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetString(7),
                r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetInt32(9), r.GetInt32(10), r.GetString(11), r.GetString(12)));
        return list;
    }

    private List<ScriptRunRow> Runs(string sql, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql + ";";
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        using var r = cmd.ExecuteReader();
        var list = new List<ScriptRunRow>();
        while (r.Read())
            list.Add(new ScriptRunRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : JsonNode.Parse(r.GetString(3)), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt32(5), r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : JsonNode.Parse(r.GetString(7)),
                r.IsDBNull(8) ? null : r.GetString(8), r.GetInt64(9) != 0, r.GetInt64(10) != 0, r.GetInt32(11), r.GetString(12),
                r.IsDBNull(13) ? null : r.GetString(13), r.GetString(14), r.GetInt64(15) != 0));
        return list;
    }

    private void Execute(string sql, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    private T? Scalar<T>(string sql, params (string, object)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        var value = cmd.ExecuteScalar();
        if (value is null or DBNull) return default;
        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }
}
