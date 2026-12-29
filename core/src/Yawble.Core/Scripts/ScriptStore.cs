using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Scripts;

/// <summary>
/// A script as the database lists it: an index of its folder (<see cref="ScriptFolders"/> holds the files). A script
/// belongs to no team; the teams that use it are its <see cref="ScriptUse"/>s.
/// </summary>
/// <param name="Folder">Where its files still are, relative to the scripts' folder, when that is not its key (a folder the app could not move at its start); null otherwise.</param>
public sealed record ScriptRow(long Id, string Key, string Name, string Description, string? SavedCommit, string CreatedAt, string UpdatedAt, string? Folder = null);

/// <summary>
/// A team's use of a script ("the script is enabled on the team"): the team's member of kind script that stands for it,
/// and what is the team's own (the timeout and tell limit here; the setting values, triggers and data folder are the
/// member's; the runs and saved values are kept by the use's id). It carries its script's key, name and saved version.
/// </summary>
/// <param name="Id">The use's id: what runs, saved values and waiting folder fires are kept by.</param>
public sealed record ScriptUse(long Id, long ScriptId, long TeamId, string Team, long MemberId, string Member, int? TimeoutMin, int MaxTells,
    string Key, string Name, string Description, string? SavedCommit);

/// <summary>One run of a script.</summary>
/// <param name="StartedBy">"trigger:&lt;id&gt;", "tell", "agent:&lt;member&gt;", "person", "concierge", "program:&lt;name&gt;", or for a Test run "test:concierge", "test:script-concierge" (the script's own Concierge) or "test:program:&lt;name&gt;" ("test": one whose starter is not known).</param>
/// <param name="Commit">The saved version it ran; null with <paramref name="Working"/> (the working files).</param>
/// <param name="UseId">The team's use of the script that ran (<see cref="ScriptUse"/>).</param>
public sealed record ScriptRunRow(long Id, long UseId, string StartedBy, JsonNode? Input, string Status, int? ExitCode, string? Reason,
    JsonNode? Result, string? Commit, bool Test, bool Working, int Restarts, string StartedAt, string? EndedAt, string Log, bool Debug = false,
    long ScriptId = 0, long TeamId = 0, string Team = "");

/// <summary>One line a run reported (<c>report()</c>), kept for the team's use: what the script did, shown on its member's pane.</summary>
public sealed record ScriptReport(long Id, long UseId, long RunId, string Text, bool Test, string At);

/// <summary>A breakpoint: a line (counted from 1) of a file of a script (its path inside the script's folder, forward slashes).</summary>
public sealed record ScriptBreakpoint(string Path, int Line);

/// <summary>A waiting tell a run sent: its place in the run, what it asked (the fingerprint) and the deliverable it opened.</summary>
public sealed record ScriptTellRow(long RunId, int Ordinal, string Fingerprint, long Deliverable, string Team, string Member);

public static class ScriptRunStatus
{
    public const string Running = "running", Succeeded = "succeeded", Failed = "failed", Stopped = "stopped",
        TimedOut = "timed_out", Interrupted = "interrupted", Skipped = "skipped";
}

/// <summary>
/// The scripts and the teams' uses of them (migration 0071), the uses' runs, saved values and their runs' waiting tells
/// (0065), and the scripts' breakpoints (0069).
/// </summary>
public sealed class ScriptStore(string connectionString, TimeProvider? clock = null)
{
    /// <summary>A run's log keeps its last part: this many characters.</summary>
    public const int LogLimit = 256 * 1024;

    /// <summary>The largest result (<c>output()</c>) or saved value a run may store, as JSON text.</summary>
    public const int ValueLimit = 64 * 1024;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private const string ScriptColumns = "s.id, s.key, s.name, s.description, s.saved_commit, s.created_at, s.updated_at, s.folder";
    private const string UseColumns =
        "u.id, u.script_id, u.team_id, t.name, u.member_id, m.name, u.timeout_min, u.max_tells, s.key, s.name, s.description, s.saved_commit";
    private const string UseFrom = "FROM script_uses u JOIN scripts s ON s.id = u.script_id JOIN teams t ON t.id = u.team_id JOIN members m ON m.id = u.member_id";
    private const string RunColumns =
        "r.id, r.use_id, r.started_by, r.input, r.status, r.exit_code, r.reason, r.result, r.commit_sha, r.test, r.working, r.restarts, r.started_at, r.ended_at, r.log, r.debug, " +
        "u.script_id, u.team_id, t.name";
    private const string RunFrom = "FROM script_runs r JOIN script_uses u ON u.id = r.use_id JOIN teams t ON t.id = u.team_id";

    // ------------------------------------------------------------------ scripts

    /// <summary>Adds a script that no team uses yet. Its key is unique in the app.</summary>
    public ScriptRow Add(string key, string name, string description)
    {
        var now = Now();
        return Get(Scalar<long>("""
            INSERT INTO scripts (key, name, description, created_at, updated_at) VALUES ($k, $n, $d, $now, $now) RETURNING id;
            """, ("$k", key), ("$n", name), ("$d", description), ("$now", now)))!;
    }

    public ScriptRow? Get(long id) => Scripts("WHERE s.id = $a", ("$a", id)).SingleOrDefault();

    public ScriptRow? Find(string key) => Scripts("WHERE s.key = $a", ("$a", key)).SingleOrDefault();

    /// <summary>Every script, by name.</summary>
    public IReadOnlyList<ScriptRow> List() => Scripts("ORDER BY s.name COLLATE NOCASE, s.id");

    public void Describe(long id, string name, string description) =>
        Execute("UPDATE scripts SET name = $n, description = $d, updated_at = $now WHERE id = $i;", ("$n", name), ("$d", description), ("$now", Now()), ("$i", id));

    public void Saved(long id, string commit) =>
        Execute("UPDATE scripts SET saved_commit = $c, updated_at = $now WHERE id = $i;", ("$c", commit), ("$now", Now()), ("$i", id));

    /// <summary>
    /// Deletes the script's rows: its chat, its breakpoints, and every team's use of it with the use's runs and saved
    /// values. The uses' member rows are the caller's to delete.
    /// </summary>
    public void Delete(long id) => Execute("DELETE FROM scripts WHERE id = $i;", ("$i", id));

    /// <summary>
    /// Deletes the script's rows as <see cref="Delete"/> does, but only while no team uses it: the check and the delete are one
    /// statement, so a team that enables the script meanwhile keeps it. False: a team uses it, or it is gone; nothing was changed.
    /// </summary>
    public bool DeleteUnused(long id)
    {
        using var c = Storage.Db.Open(connectionString);
        return c.Exec("DELETE FROM scripts WHERE id = $i AND NOT EXISTS (SELECT 1 FROM script_uses u WHERE u.script_id = $i);", ("$i", id)) > 0;
    }

    // ------------------------------------------------------------------ a team's use of a script

    /// <summary>
    /// Records that a team uses a script, with the member that stands for it in the team (made by the caller; its kind
    /// becomes script).
    /// </summary>
    public ScriptUse Enable(long scriptId, long teamId, long memberId)
    {
        var id = Scalar<long>("""
            INSERT INTO script_uses (script_id, team_id, member_id, created_at) VALUES ($s, $t, $m, $now) RETURNING id;
            """, ("$s", scriptId), ("$t", teamId), ("$m", memberId), ("$now", Now()));
        Execute("UPDATE members SET kind = 'script' WHERE id = $m;", ("$m", memberId));
        return Use(id)!;
    }

    public ScriptUse? Use(long useId) => Uses("WHERE u.id = $a", ("$a", useId)).SingleOrDefault();

    /// <summary>A team's use of a script; null when the script is not enabled on the team.</summary>
    public ScriptUse? UseOf(long scriptId, long teamId) => Uses("WHERE u.script_id = $a AND u.team_id = $b", ("$a", scriptId), ("$b", teamId)).SingleOrDefault();

    /// <summary>The teams' uses of a script, by team name.</summary>
    public IReadOnlyList<ScriptUse> UsesOf(long scriptId) => Uses("WHERE u.script_id = $a ORDER BY t.name COLLATE NOCASE", ("$a", scriptId));

    /// <summary>The scripts a team uses, by script name.</summary>
    public IReadOnlyList<ScriptUse> UsesOfTeam(long teamId) => Uses("WHERE u.team_id = $a ORDER BY s.name COLLATE NOCASE", ("$a", teamId));

    /// <summary>Every use, by team then script name.</summary>
    public IReadOnlyList<ScriptUse> AllUses() => Uses("ORDER BY t.name COLLATE NOCASE, s.name COLLATE NOCASE");

    /// <summary>The use a member stands for; null when the member is no script's member.</summary>
    public ScriptUse? OfMember(long memberId) => Uses("WHERE u.member_id = $a", ("$a", memberId)).SingleOrDefault();

    /// <summary>The use whose member is "Team/Member" (any case); null when that is no script's member.</summary>
    public ScriptUse? OfQualifiedMember(string qualified) =>
        Uses("WHERE t.name || '/' || m.name = $a COLLATE NOCASE", ("$a", qualified)).FirstOrDefault();

    public bool IsScriptMember(long memberId) => Scalar<long>("SELECT COUNT(*) FROM script_uses WHERE member_id = $m;", ("$m", memberId)) > 0;

    public void Limits(long useId, int? timeoutMin, int maxTells) =>
        Execute("UPDATE script_uses SET timeout_min = $t, max_tells = $m WHERE id = $i;",
            ("$t", (object?)timeoutMin ?? DBNull.Value), ("$m", maxTells), ("$i", useId));

    /// <summary>The script member's setting values (members.settings, a JSON object); empty when none are set.</summary>
    public JsonObject Settings(long memberId)
    {
        var text = Scalar<string?>("SELECT settings FROM members WHERE id = $m;", ("$m", memberId));
        return text is { Length: > 0 } && JsonNode.Parse(text) is JsonObject o ? o : [];
    }

    public void SetSettings(long memberId, JsonObject values) =>
        Execute("UPDATE members SET settings = $s WHERE id = $m;", ("$s", values.ToJsonString()), ("$m", memberId));

    // ------------------------------------------------------------------ what migration 0071 left for the app's start

    /// <summary>The key migration 0071 gave the later of two scripts that had the same key in two teams, until <see cref="FinishKeys"/> names it.</summary>
    public const string UnfinishedKeyPrefix = "~";

    /// <summary>
    /// Gives each script that migration 0071 marked (two teams had a script of the same key; the one made first kept it)
    /// its key: <c>&lt;key&gt;-&lt;team slug&gt;</c>, with a number after it when that is taken too. Returns the scripts renamed,
    /// each with the key it had in its team.
    /// </summary>
    public IReadOnlyList<(ScriptRow Script, string OldKey)> FinishKeys()
    {
        var renamed = new List<(ScriptRow, string)>();
        foreach (var script in Scripts("WHERE s.key LIKE '~%' ORDER BY s.id"))
        {
            var old = script.Folder is { } folder ? folder[(folder.LastIndexOf('/') + 1)..] : "script";
            var slug = UsesOf(script.Id).FirstOrDefault() is { } use ? ScriptFolders.KeyFrom(use.Team) : "copy";
            if (slug.Length > 30) slug = slug[..30].Trim('-');
            string Key(string tail) => old.Length + tail.Length > 63 ? old[..(63 - tail.Length)] + tail : old + tail;
            var key = Key("-" + slug);
            for (var n = 2; !ScriptFolders.IsKey(key) || Find(key) is not null; n++) key = Key($"-{slug}-{n}");
            Execute("UPDATE scripts SET key = $k WHERE id = $i;", ("$k", key), ("$i", script.Id));
            renamed.Add((Get(script.Id)!, old));
        }
        return renamed;
    }

    /// <summary>The scripts whose files are not yet in the folder of their key (<see cref="ScriptRow.Folder"/>).</summary>
    public IReadOnlyList<ScriptRow> NotYetMoved() => Scripts("WHERE s.folder IS NOT NULL ORDER BY s.id");

    /// <summary>The script's files are in the folder of its key now.</summary>
    public void FolderMoved(long id) => Execute("UPDATE scripts SET folder = NULL WHERE id = $i;", ("$i", id));

    // ------------------------------------------------------------------ runs

    public long StartRun(long useId, string startedBy, JsonNode? input, string? commit, bool test, bool working, int restarts = 0,
        string status = ScriptRunStatus.Running, string? reason = null, bool debug = false)
    {
        var ended = status == ScriptRunStatus.Running ? null : Now();
        return Scalar<long>("""
            INSERT INTO script_runs (use_id, started_by, input, status, reason, commit_sha, test, working, restarts, started_at, ended_at, debug)
            VALUES ($s, $by, $in, $st, $r, $c, $t, $w, $n, $now, $end, $d) RETURNING id;
            """, ("$s", useId), ("$by", startedBy), ("$in", (object?)input?.ToJsonString() ?? DBNull.Value), ("$st", status),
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

    public ScriptRunRow? Run(long runId) => Runs($"SELECT {RunColumns} {RunFrom} WHERE r.id = $a", ("$a", runId)).SingleOrDefault();

    /// <summary>An ended run is deleted once it is older than this many days (the Script runs log's retention, unless the person set another).</summary>
    public const int RunRetentionDays = 30;

    /// <summary>Each team's newest ended runs of a script, this many, are kept however old.</summary>
    public const int RunsAlwaysKept = 20;

    /// <summary>Whether a run had this id and its row is gone: pruned as old, or deleted with its script or when the script was disabled on its team.</summary>
    public bool RunIsGone(long runId) =>
        runId > 0 && Scalar<long>("SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'script_runs'), 0);") >= runId && Run(runId) is null;

    /// <summary>What to say of a run id that has no row: there was never one, or it is no longer kept.</summary>
    public string NoRunText(long runId) => RunIsGone(runId)
        ? $"there is no script run {runId} any more: an ended run is deleted once it is older than the Script runs retention ({RunRetentionDays} days unless changed in Logs), " +
          $"apart from each script's newest {RunsAlwaysKept} in a team, and the runs of a deleted script, or of one disabled on its team, go with it"
        : $"there is no script run {runId}";

    /// <summary>The latest runs, newest first: of one team's use of a script, or of all.</summary>
    public IReadOnlyList<ScriptRunRow> Runs(long? useId, int limit) => useId is { } u
        ? Runs($"SELECT {RunColumns} {RunFrom} WHERE r.use_id = $a ORDER BY r.id DESC LIMIT $b", ("$a", u), ("$b", limit))
        : Runs($"SELECT {RunColumns} {RunFrom} ORDER BY r.id DESC LIMIT $a", ("$a", limit));

    /// <summary>The latest runs of a script in every team that uses it, newest first.</summary>
    public IReadOnlyList<ScriptRunRow> RunsOfScript(long scriptId, int limit) =>
        Runs($"SELECT {RunColumns} {RunFrom} WHERE u.script_id = $a ORDER BY r.id DESC LIMIT $b", ("$a", scriptId), ("$b", limit));

    /// <summary>Whether the use ever ran for real: a run that was not a Test run and was not skipped, whoever started it.</summary>
    public bool HasLiveRun(long useId) =>
        Scalar<long>("SELECT COUNT(*) FROM script_runs WHERE use_id = $a AND test = 0 AND status <> 'skipped';", ("$a", useId)) > 0;

    public IReadOnlyList<ScriptRunRow> RunningRuns() => Runs($"SELECT {RunColumns} {RunFrom} WHERE r.status = 'running' ORDER BY r.id");

    /// <summary>How many of the use's latest runs failed or timed out in a row. Test runs, skipped and stopped runs do not count either way.</summary>
    public int FailuresInARow(long useId)
    {
        var count = 0;
        foreach (var run in Runs($"SELECT {RunColumns} {RunFrom} WHERE r.use_id = $a AND r.test = 0 AND r.working = 0 ORDER BY r.id DESC LIMIT 20", ("$a", useId)))
        {
            if (run.Status is ScriptRunStatus.Failed or ScriptRunStatus.TimedOut) count++;
            else if (run.Status == ScriptRunStatus.Succeeded) break;
        }
        return count;
    }

    public long? FailureDecision(long useId) => Scalar<long?>("SELECT failure_decision_seq FROM script_uses WHERE id = $i;", ("$i", useId));

    public void SetFailureDecision(long useId, long? seq) =>
        Execute("UPDATE script_uses SET failure_decision_seq = $s WHERE id = $i;", ("$s", (object?)seq ?? DBNull.Value), ("$i", useId));

    // ------------------------------------------------------------------ saved values (a use's: each team has its own)

    // ------------------------------------------------------------------ reports

    /// <summary>A report's text is cut to this many characters.</summary>
    public const int ReportLimit = 500;

    /// <summary>Each team's use keeps its newest reports, this many.</summary>
    public const int ReportsKept = 50;

    /// <summary>
    /// Keeps one line a run reported (<c>report()</c>) for the team's use: line breaks become spaces, the ends are
    /// trimmed, it is cut to <see cref="ReportLimit"/> characters, and only the use's newest <see cref="ReportsKept"/>
    /// stay. Throws <see cref="ArgumentException"/> for blank text.
    /// </summary>
    public ScriptReport AddReport(long useId, long runId, string? text, bool test)
    {
        var line = string.Join(' ', (text ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();
        if (line.Length == 0) throw new ArgumentException("report needs a line of text");
        if (line.Length > ReportLimit) line = line[..ReportLimit];
        var at = Now();
        var id = Scalar<long>("INSERT INTO script_reports (use_id, run_id, text, test, at) VALUES ($u, $r, $x, $t, $at) RETURNING id;",
            ("$u", useId), ("$r", runId), ("$x", line), ("$t", test ? 1 : 0), ("$at", at));
        Execute("DELETE FROM script_reports WHERE use_id = $u AND id NOT IN (SELECT id FROM script_reports WHERE use_id = $u ORDER BY id DESC LIMIT $n);",
            ("$u", useId), ("$n", ReportsKept));
        return new ScriptReport(id, useId, runId, line, test, at);
    }

    /// <summary>A team's use's newest reports, newest first.</summary>
    public IReadOnlyList<ScriptReport> Reports(long useId, int limit)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.Command("SELECT id, use_id, run_id, text, test, at FROM script_reports WHERE use_id = $u ORDER BY id DESC LIMIT $n;", ("$u", useId), ("$n", limit));
        using var r = cmd.ExecuteReader();
        var all = new List<ScriptReport>();
        while (r.Read()) all.Add(new ScriptReport(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt64(4) != 0, r.GetString(5)));
        return all;
    }

    public IReadOnlyDictionary<string, JsonNode?> SavedAll(long useId, bool test)
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.Command("SELECT name, value FROM script_saved WHERE use_id = $s AND test = $t ORDER BY name;", ("$s", useId), ("$t", test ? 1 : 0));
        using var r = cmd.ExecuteReader();
        var all = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        while (r.Read()) all[r.GetString(0)] = JsonNode.Parse(r.GetString(1));
        return all;
    }

    /// <summary>Stores a saved value (null removes it); throws <see cref="ArgumentException"/> for a bad name or over <see cref="ValueLimit"/>.</summary>
    public void SavedSet(long useId, string name, JsonNode? value, bool test)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200) throw new ArgumentException("a saved value needs a name of at most 200 characters");
        if (value is null)
        {
            Execute("DELETE FROM script_saved WHERE use_id = $s AND test = $t AND name = $n;", ("$s", useId), ("$t", test ? 1 : 0), ("$n", name));
            return;
        }
        var text = value.ToJsonString();
        if (text.Length > ValueLimit) throw new ArgumentException($"the saved value '{name}' is larger than {ValueLimit / 1024} KB");
        Execute("""
            INSERT INTO script_saved (use_id, test, name, value) VALUES ($s, $t, $n, $v)
            ON CONFLICT (use_id, test, name) DO UPDATE SET value = excluded.value;
            """, ("$s", useId), ("$t", test ? 1 : 0), ("$n", name), ("$v", text));
    }

    /// <summary>Forgets a Test run's own saved values (each Test run starts from none).</summary>
    public void SavedClearTest(long useId) => Execute("DELETE FROM script_saved WHERE use_id = $s AND test = 1;", ("$s", useId));

    // ------------------------------------------------------------------ breakpoints (migration 0069)

    /// <summary>The most breakpoints one script keeps.</summary>
    public const int MaxBreakpoints = 200;

    /// <summary>The script's breakpoints, by file and line.</summary>
    public IReadOnlyList<ScriptBreakpoint> Breakpoints(long scriptId)
    {
        using var c = Storage.Db.Open(connectionString);
        return c.Query("SELECT path, line FROM script_breakpoints WHERE script_id = $s ORDER BY path, line;",
            r => new ScriptBreakpoint(r.GetString(0), r.GetInt32(1)),
                ("$s", scriptId));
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
        c.InTransaction(tx =>
        {
            c.Exec(tx, "DELETE FROM script_breakpoints WHERE script_id = $s AND path = $p;", ("$s", scriptId), ("$p", path));
            foreach (var line in wanted)
                c.Exec(tx, "INSERT INTO script_breakpoints (script_id, path, line) VALUES ($s, $p, $l);", ("$s", scriptId), ("$p", path), ("$l", line));
            if (c.ScalarLong(tx, "SELECT COUNT(*) FROM script_breakpoints WHERE script_id = $s;", ("$s", scriptId)) > MaxBreakpoints)
                throw new ArgumentException($"a script keeps at most {MaxBreakpoints} breakpoints");
        });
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
        Execute($"INSERT INTO script_tells (run_id, ordinal, fingerprint, deliverable, team, team_id, member) VALUES ($r, $o, $f, $d, $t, {TeamLink.IdOf("$t")}, $m);",
            ("$r", runId), ("$o", ordinal), ("$f", fingerprint), ("$d", deliverable), ("$t", team), ("$m", member));

    public IReadOnlyList<ScriptTellRow> TellsOf(long runId)
    {
        using var c = Storage.Db.Open(connectionString);
        return c.Query($"SELECT run_id, ordinal, fingerprint, deliverable, {TeamLink.NameOf("team_id", "team")}, member FROM script_tells WHERE run_id = $r ORDER BY ordinal;",
            r => new ScriptTellRow(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5)),
                ("$r", runId));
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
    public const int DefaultRunLimit = 8, MinRunLimit = 1, MaxRunLimit = 32;

    /// <summary>Settings > Scripts: how many script runs go at once (8 unless the person set another number from 1 to 32).</summary>
    public int RunLimit() =>
        int.TryParse(Scalar<string?>("SELECT value FROM app_defaults WHERE key = $k;", ("$k", RunLimitKey)), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, MinRunLimit, MaxRunLimit) : DefaultRunLimit;

    /// <summary>Throws <see cref="ArgumentException"/> outside 1 to 32.</summary>
    public void SetRunLimit(int limit)
    {
        if (limit is < MinRunLimit or > MaxRunLimit) throw new ArgumentException($"the number of script runs at once is between {MinRunLimit} and {MaxRunLimit}");
        Execute("""
            INSERT INTO app_defaults (key, value, updated_at) VALUES ($k, $v, $t)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """, ("$k", RunLimitKey), ("$v", limit.ToString(CultureInfo.InvariantCulture)), ("$t", Now()));
    }

    // ------------------------------------------------------------------ folder fires that wait for a run to end (app_defaults)

    /// <summary>A use's waiting folder fires are kept under this key and the use's id, so they outlive the app closing.</summary>
    public const string FolderQueueKeyPrefix = "scripts.folderQueue.";

    /// <summary>The use's waiting folder fires as JSON (Scripts.ScriptFolderQueue); null when none wait.</summary>
    public string? FolderQueue(long useId) =>
        Scalar<string?>("SELECT value FROM app_defaults WHERE key = $k;", ("$k", FolderQueueKeyPrefix + useId.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Keeps the use's waiting folder fires; null forgets them.</summary>
    public void SetFolderQueue(long useId, string? json)
    {
        var key = FolderQueueKeyPrefix + useId.ToString(CultureInfo.InvariantCulture);
        if (json is null) Execute("DELETE FROM app_defaults WHERE key = $k;", ("$k", key));
        else Execute("""
            INSERT INTO app_defaults (key, value, updated_at) VALUES ($k, $v, $t)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
            """, ("$k", key), ("$v", json), ("$t", Now()));
    }

    /// <summary>The uses that have folder fires waiting.</summary>
    public IReadOnlyList<long> UsesWithFolderQueue()
    {
        using var c = Storage.Db.Open(connectionString);
        using var cmd = c.Command("SELECT key FROM app_defaults WHERE key LIKE $p ORDER BY key;", ("$p", FolderQueueKeyPrefix + "%"));
        using var r = cmd.ExecuteReader();
        var ids = new List<long>();
        while (r.Read())
            if (long.TryParse(r.GetString(0)[FolderQueueKeyPrefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
        return ids;
    }

    // ------------------------------------------------------------------ plumbing

    private string Now() => _clock.GetUtcNow().UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private List<ScriptRow> Scripts(string tail, params (string, object?)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        return c.Query($"SELECT {ScriptColumns} FROM scripts s {tail};",
            r => new ScriptRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.StringOrNull(4),
                r.GetString(5), r.GetString(6), r.StringOrNull(7)), args);
    }

    private List<ScriptUse> Uses(string tail, params (string, object?)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        return c.Query($"SELECT {UseColumns} {UseFrom} {tail};",
            r => new ScriptUse(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt64(4), r.GetString(5),
                r.IsDBNull(6) ? null : r.GetInt32(6), r.GetInt32(7), r.GetString(8), r.GetString(9), r.GetString(10), r.StringOrNull(11)), args);
    }

    private List<ScriptRunRow> Runs(string sql, params (string, object?)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        return c.Query(sql + ";",
            r => new ScriptRunRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.IsDBNull(3) ? null : JsonNode.Parse(r.GetString(3)), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetInt32(5), r.StringOrNull(6), r.IsDBNull(7) ? null : JsonNode.Parse(r.GetString(7)),
                r.StringOrNull(8), r.GetInt64(9) != 0, r.GetInt64(10) != 0, r.GetInt32(11), r.GetString(12),
                r.StringOrNull(13), r.GetString(14), r.GetInt64(15) != 0, r.GetInt64(16), r.GetInt64(17), r.GetString(18)), args);
    }

    private void Execute(string sql, params (string, object?)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        c.Exec(sql, args);
    }

    private T? Scalar<T>(string sql, params (string, object?)[] args)
    {
        using var c = Storage.Db.Open(connectionString);
        var value = c.Scalar(sql, args);
        if (value is null or DBNull) return default;
        var type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        return (T)Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }
}
