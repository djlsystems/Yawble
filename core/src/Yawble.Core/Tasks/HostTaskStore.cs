using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tasks;

/// <summary>A task ask as stored in integration_asks (integration = 'task:&lt;name&gt;'), with what the person was shown.</summary>
public sealed record TaskAskRow(long Id, long TeamId, string TaskName, long TaskId, string Member, string Reason, long Deliverable, long CausationSeq,
    string State, string? Note, string At, string? CommitSha, string? DefinitionHash, string? FilesHash, string? DetailJson);

/// <summary>The database side of host tasks: definitions, the one standing approval per task, asks, calls and run records.</summary>
public sealed class HostTaskStore(string connectionString, TimeProvider clock, string? appDataRoot = null)
{
    /// <summary>A run's team folder, where its repo_path and log_path are kept relative to (null: kept as given).</summary>
    private string? TeamRootOf(long teamId)
    {
        if (appDataRoot is null) return null;
        using var c = Open();
        return Teams.StoredPaths.TeamRoot(c, appDataRoot, teamId);
    }

    private string? Stored(long teamId, string? path) => path is null || appDataRoot is null ? path : Teams.StoredPaths.Store(TeamRootOf(teamId), path);

    private TaskRunRow Whole(TaskRunRow r) =>
        r.LogPath is { } log && appDataRoot is not null ? r with { LogPath = Teams.StoredPaths.Whole(TeamRootOf(r.TeamId), log) } : r;

    public string Now() => clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ definitions

    internal const string TaskColumns = "id, team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, updated_at, updated_by, env_from_connections, description, check_after, folder, origin, asked_by, reason, allowed, confirmed, params, runs_at_once, os_commands, inputs, reuse_passed_of, max_runs_per_deliverable, usual_duration_sec, results_file, prints_progress, exit_codes";

    internal static HostTask ReadTask(SqliteDataReader r) => new(r.GetInt64(0), r.GetInt64(1),
        new HostTaskDef(r.GetString(2), r.GetString(3), r.GetString(4), JsonSerializer.Deserialize<string[]>(r.GetString(5)) ?? [], r.GetString(6), r.GetInt32(7),
            JsonSerializer.Deserialize<string[]>(r.GetString(8)) ?? [], JsonSerializer.Deserialize<string[]>(r.GetString(9)) ?? [], r.GetString(10), r.GetInt64(11) == 1)
        {
            EnvFromConnections = JsonSerializer.Deserialize<EnvBinding[]>(r.GetString(14), BindingJson) ?? [],
            Description = r.StringOrNull(15), CheckAfter = r.StringOrNull(16), Folder = r.StringOrNull(17),
            Params = TaskParams.Parse(System.Text.Json.Nodes.JsonNode.Parse(r.GetString(23))),
            RunsAtOnce = r.GetInt32(24),
            OsCommands = ReadOsCommands(r.GetString(25)),
            Inputs = JsonSerializer.Deserialize<string[]>(r.GetString(26)) ?? [],
            ReusePassedOf = JsonSerializer.Deserialize<string[]>(r.GetString(27)) ?? [],
            MaxRunsPerDeliverable = r.IsDBNull(28) ? null : r.GetInt32(28),
            UsualDurationSec = r.IsDBNull(29) ? null : r.GetInt32(29),
            ResultsFile = r.StringOrNull(30),
            PrintsProgress = r.IsDBNull(31) ? null : r.GetInt64(31) == 1,
            ExitCodes = r.StringOrNull(32),
        },
        r.GetString(12), r.StringOrNull(13))
    {
        Origin = r.GetString(18), AskedBy = r.StringOrNull(19), Reason = r.StringOrNull(20), Allowed = r.GetInt64(21) == 1, Confirmed = r.GetInt64(22) == 1,
    };

    private static Dictionary<string, OsCommand> ReadOsCommands(string json)
    {
        var map = new Dictionary<string, OsCommand>();
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject o)
            foreach (var (os, n) in o)
                if (n is System.Text.Json.Nodes.JsonObject c)
                    map[os] = new OsCommand(c["program"]?.GetValue<string>() ?? "",
                        (c["args"] as System.Text.Json.Nodes.JsonArray)?.Select(a => a?.GetValue<string>() ?? "").ToArray() ?? []);
        return map;
    }

    /// <summary>os_commands as stored: {os: {program, args}}, systems in a fixed order.</summary>
    public static string OsCommandsJson(HostTaskDef d) =>
        new System.Text.Json.Nodes.JsonObject(d.OsCommands.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create<string, System.Text.Json.Nodes.JsonNode?>(kv.Key,
            new System.Text.Json.Nodes.JsonObject
            {
                ["program"] = kv.Value.Program,
                ["args"] = new System.Text.Json.Nodes.JsonArray(kv.Value.Args.Select(a => (System.Text.Json.Nodes.JsonNode?)a).ToArray()),
            }))).ToJsonString();

    /// <summary>env_from_connections: [{name, connectionId, field, connectionName}], never a value.</summary>
    private static readonly JsonSerializerOptions BindingJson = new(JsonSerializerDefaults.Web);

    public IReadOnlyList<HostTask> Tasks(long teamId) =>
        Query($"SELECT {TaskColumns} FROM host_tasks WHERE team_id = $t ORDER BY name;", ReadTask, ("$t", teamId));

    public HostTask? Task(long teamId, string name) =>
        Query($"SELECT {TaskColumns} FROM host_tasks WHERE team_id = $t AND name = $n;", ReadTask, ("$t", teamId), ("$n", name)).FirstOrDefault();

    public HostTask? TaskById(long id) => Query($"SELECT {TaskColumns} FROM host_tasks WHERE id = $i;", ReadTask, ("$i", id)).FirstOrDefault();

    /// <summary>
    /// Inserts, or replaces the same name's definition. Editing deletes the approval. Returns the task.
    /// <paramref name="request"/>: the entry is made by a request (who asked and why) and nothing is allowed until the
    /// person answers; null: the person's own entry (an entry a request made keeps who asked and why, and counts as
    /// allowed and set up on this computer from then on).
    /// </summary>
    public HostTask Save(long teamId, HostTaskDef d, string? by, (string AskedBy, string Reason)? request = null)
    {
        var existing = Task(teamId, d.Name);
        var args = JsonSerializer.Serialize(d.Args);
        var env = JsonSerializer.Serialize(d.EnvNames);
        var watch = JsonSerializer.Serialize(d.Watch);
        var bindings = JsonSerializer.Serialize(d.EnvFromConnections, BindingJson);
        var parameters = TaskParams.Json(d.Params).ToJsonString();
        var inputs = JsonSerializer.Serialize(d.Inputs);
        var reuse = JsonSerializer.Serialize(d.ReusePassedOf);
        // From anywhere but the window, a program that starts to read a Connection, or runs something else with it, takes that Connection's
        // confirmation away first (before the write: a stop in between leaves it unconfirmed).
        if (!Connections.ConnectionService.AtWindow && (existing is null || !existing.Def.SameApartFromRunsAtOnce(d)))
            foreach (var b in d.EnvFromConnections)
                if (long.TryParse(b.ConnectionId, NumberStyles.None, CultureInfo.InvariantCulture, out var bound))
                    Exec("UPDATE connections SET confirmed_at = NULL WHERE id = $i AND confirmed_at IS NOT NULL;", ("$i", bound));
        if (existing is null)
        {
            Exec("""
                INSERT INTO host_tasks (team_id, name, repo, program, args, workdir, timeout_s, env_names, watch, pin_mode, command_line_only, env_from_connections, description, check_after, created_at, updated_at, updated_by,
                    folder, origin, asked_by, reason, allowed, confirmed, params, runs_at_once, os_commands, inputs, reuse_passed_of, max_runs_per_deliverable, usual_duration_sec, results_file, prints_progress, exit_codes)
                VALUES ($t, $n, $repo, $p, $a, $w, $s, $e, $wa, $m, $c, $ef, $desc, $chk, $now, $now, $by, $folder, $origin, $asked, $reason, $allowed, $allowed, $params, $rao, $os, $in, $reuse, $cap, $dur, $rf, $pp, $ec);
                """, ("$t", teamId), ("$n", d.Name), ("$repo", d.Repo), ("$p", d.Program), ("$a", args), ("$w", d.Workdir), ("$s", d.TimeoutSeconds), ("$e", env),
                ("$wa", watch), ("$m", d.PinMode), ("$c", d.CommandLineOnly ? 1 : 0), ("$ef", bindings), ("$desc", HostTaskRules.Text(d.Description)),
                ("$chk", HostTaskRules.Text(d.CheckAfter)), ("$now", Now()), ("$by", by), ("$folder", d.Folder),
                ("$origin", request is null ? TaskOrigins.Person : TaskOrigins.Request), ("$asked", request?.AskedBy), ("$reason", request is null ? null : Clip(request.Value.Reason, 500)),
                ("$allowed", request is null ? 1 : 0), ("$params", parameters), ("$rao", d.RunsAtOnce), ("$os", OsCommandsJson(d)), ("$in", inputs), ("$reuse", reuse), ("$cap", d.MaxRunsPerDeliverable),
                ("$dur", d.UsualDurationSec), ("$rf", d.ResultsFile), ("$pp", d.PrintsProgress is { } pp ? (pp ? 1 : 0) : null), ("$ec", d.ExitCodes));
        }
        else
        {
            Exec("""
                UPDATE host_tasks SET repo = $repo, program = $p, args = $a, workdir = $w, timeout_s = $s, env_names = $e, watch = $wa, pin_mode = $m,
                    command_line_only = $c, env_from_connections = $ef, description = $desc, check_after = $chk, updated_at = $now, updated_by = $by, folder = $folder,
                    allowed = 1, confirmed = 1, params = $params, runs_at_once = $rao, os_commands = $os, inputs = $in, reuse_passed_of = $reuse, max_runs_per_deliverable = $cap,
                    usual_duration_sec = $dur, results_file = $rf, prints_progress = $pp, exit_codes = $ec WHERE id = $id;
                """, ("$id", existing.Id), ("$repo", d.Repo), ("$p", d.Program), ("$a", args), ("$w", d.Workdir), ("$s", d.TimeoutSeconds), ("$e", env), ("$wa", watch),
                ("$m", d.PinMode), ("$c", d.CommandLineOnly ? 1 : 0), ("$ef", bindings), ("$desc", HostTaskRules.Text(d.Description)),
                ("$chk", HostTaskRules.Text(d.CheckAfter)), ("$now", Now()), ("$by", by), ("$folder", d.Folder), ("$params", parameters), ("$rao", d.RunsAtOnce), ("$os", OsCommandsJson(d)), ("$in", inputs), ("$reuse", reuse), ("$cap", d.MaxRunsPerDeliverable),
                ("$dur", d.UsualDurationSec), ("$rf", d.ResultsFile), ("$pp", d.PrintsProgress is { } pp ? (pp ? 1 : 0) : null), ("$ec", d.ExitCodes));
            // Changing only how many runs start together, or only the description (text shown to people), changes nothing that runs: the standing approval stays.
            if (!(existing.Allowed && (existing.Def with { Description = null }).SameApartFromRunsAtOnce(d with { Description = null, CheckAfter = HostTaskRules.Text(d.CheckAfter) })))
                RevokeApproval(existing.Id);
        }
        return Task(teamId, d.Name)!;
    }

    public void Delete(long taskId) => Exec("DELETE FROM host_tasks WHERE id = $i;", ("$i", taskId));

    /// <summary>The person allowed the entry (once or always); <paramref name="here"/>: on this computer itself, not over the Cloud Link.</summary>
    public void MarkAllowed(long taskId, bool here) =>
        Exec("UPDATE host_tasks SET allowed = 1, confirmed = max(confirmed, $h) WHERE id = $i;", ("$i", taskId), ("$h", here ? 1 : 0));

    /// <summary>
    /// Removes every entry a request made that the person never allowed and that no request waits for (the app closed
    /// between the request and its answer being recorded). Returns how many went.
    /// </summary>
    public int DeleteUnansweredLeftOver() => Count("""
        DELETE FROM host_tasks WHERE allowed = 0
            AND NOT EXISTS (SELECT 1 FROM integration_asks a WHERE a.task_id = host_tasks.id AND a.state = 'pending');
        """);

    // ------------------------------------------------------------------ the standing approval

    public ApprovalRow? Approval(long taskId) => Query(
        "SELECT task_id, definition_hash, files_hash, definition_json, files_json, commit_sha, approved_by, via, approved_at, carried_json FROM host_task_approvals WHERE task_id = $i;",
        r => new ApprovalRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.StringOrNull(6), r.StringOrNull(7), r.GetString(8))
            { CarriedJson = r.StringOrNull(9) },
        ("$i", taskId)).FirstOrDefault();

    /// <summary>Stores "Always allow for this team" at the shown hashes, replacing any older one (a carried one too).</summary>
    public void SetApproval(long taskId, string defHash, string filesHash, string defJson, string filesJson, string commit, Provenance.Actor? who) =>
        Exec("""
            INSERT INTO host_task_approvals (task_id, definition_hash, files_hash, definition_json, files_json, commit_sha, approved_by, via, approved_at)
            VALUES ($i, $dh, $fh, $dj, $fj, $c, $by, $via, $now)
            ON CONFLICT(task_id) DO UPDATE SET definition_hash = $dh, files_hash = $fh, definition_json = $dj, files_json = $fj, commit_sha = $c,
                approved_by = $by, via = $via, approved_at = $now, carried_json = NULL;
            """, ("$i", taskId), ("$dh", defHash), ("$fh", filesHash), ("$dj", defJson), ("$fj", filesJson), ("$c", commit), ("$by", who?.User), ("$via", who?.Via), ("$now", Now()));

    /// <summary>
    /// Stores an approval carried from another computer: its pin (<see cref="CarriedPin"/>), with who approved it there and
    /// when. Its hashes match nothing here, so it covers a run only after <see cref="RebindCarried"/> once what would run
    /// here matched the pin.
    /// </summary>
    public void SetCarriedApproval(long taskId, CarriedPin pin, string? approvedBy, string? via, string approvedAt)
    {
        using var c = Open();
        WriteCarriedApproval(c, null, taskId, pin, approvedBy, via, approvedAt);
    }

    /// <summary><see cref="SetCarriedApproval"/> on an open connection, in the caller's transaction (an import's merge).</summary>
    internal static void WriteCarriedApproval(SqliteConnection c, SqliteTransaction? tx, long taskId, CarriedPin pin, string? approvedBy, string? via, string approvedAt) =>
        c.Exec(tx, """
            INSERT INTO host_task_approvals (task_id, definition_hash, files_hash, definition_json, files_json, commit_sha, approved_by, via, approved_at, carried_json)
            VALUES ($i, $dh, $dh, $dj, $fj, $c, $by, $via, $at, $cj)
            ON CONFLICT(task_id) DO UPDATE SET definition_hash = $dh, files_hash = $dh, definition_json = $dj, files_json = $fj, commit_sha = $c,
                approved_by = $by, via = $via, approved_at = $at, carried_json = $cj;
            """, ("$i", taskId), ("$dh", CarriedPin.Unmatched), ("$dj", pin.Command), ("$fj", TaskPinning.FilesJson(pin.Files)), ("$c", pin.Commit ?? ""),
            ("$by", approvedBy), ("$via", via), ("$at", approvedAt), ("$cj", pin.ToJson()));

    /// <summary>
    /// A carried approval whose pin matched what runs here becomes this computer's own, at this computer's hashes; who
    /// approved it, how and when are kept. False when the row is no longer the carried one.
    /// </summary>
    public bool RebindCarried(long taskId, string defHash, string filesHash, string defJson, string filesJson, string commit) =>
        Count("""
            UPDATE host_task_approvals SET definition_hash = $dh, files_hash = $fh, definition_json = $dj, files_json = $fj, commit_sha = $c, carried_json = NULL
            WHERE task_id = $i AND carried_json IS NOT NULL;
            """, ("$i", taskId), ("$dh", defHash), ("$fh", filesHash), ("$dj", defJson), ("$fj", filesJson), ("$c", commit)) > 0;

    public void RevokeApproval(long taskId) => Exec("DELETE FROM host_task_approvals WHERE task_id = $i;", ("$i", taskId));

    // ------------------------------------------------------------------ what a program needs on this computer

    /// <summary>What the program needs here (<see cref="TeamProgramNeed"/>), or null when nothing is recorded.</summary>
    public TeamProgramNeed? Needs(long taskId) => Query("SELECT needs_json FROM host_task_needs WHERE task_id = $i;",
        r => TeamProgramNeed.Parse(r.GetString(0)), ("$i", taskId)).FirstOrDefault();

    /// <summary>What the program still waits for here ("the toolchain dotnet ..."), or null when it waits for nothing.</summary>
    public string? Waiting(long taskId) => Query("SELECT waiting FROM host_task_needs WHERE task_id = $i;", r => r.StringOrNull(0), ("$i", taskId)).FirstOrDefault();

    /// <summary>Records what the program needs here, replacing what was recorded; what it waits for is checked again at its next run.</summary>
    public void SetNeeds(long taskId, TeamProgramNeed need) =>
        Exec("""
            INSERT INTO host_task_needs (task_id, needs_json, waiting, checked_at) VALUES ($i, $n, NULL, NULL)
            ON CONFLICT(task_id) DO UPDATE SET needs_json = $n, waiting = NULL, checked_at = NULL;
            """, ("$i", taskId), ("$n", need.ToJson()));

    /// <summary>What the last check found missing (null: nothing), and when it checked.</summary>
    public void SetWaiting(long taskId, string? waiting) =>
        Exec("UPDATE host_task_needs SET waiting = $w, checked_at = $now WHERE task_id = $i;", ("$i", taskId), ("$w", waiting), ("$now", Now()));

    public void ClearNeeds(long taskId) => Exec("DELETE FROM host_task_needs WHERE task_id = $i;", ("$i", taskId));

    // ------------------------------------------------------------------ asks

    private const string AskColumns = "id, team_id, integration, task_id, member, reason, deliverable, causation_seq, state, note, at, commit_sha, definition_hash, files_hash, detail_json";

    private static TaskAskRow ReadAsk(SqliteDataReader r) => new(r.GetInt64(0), r.GetInt64(1), r.GetString(2)["task:".Length..], r.GetInt64(3), r.GetString(4), r.GetString(5),
        r.GetInt64(6), r.GetInt64(7), r.GetString(8), r.StringOrNull(9), r.GetString(10), r.StringOrNull(11), r.StringOrNull(12), r.StringOrNull(13), r.StringOrNull(14));

    public TaskAskRow? Ask(long id) => Query($"SELECT {AskColumns} FROM integration_asks WHERE id = $i AND task_id IS NOT NULL;", ReadAsk, ("$i", id)).FirstOrDefault();

    public TaskAskRow? PendingAsk(long taskId) =>
        Query($"SELECT {AskColumns} FROM integration_asks WHERE task_id = $i AND state = 'pending' ORDER BY id LIMIT 1;", ReadAsk, ("$i", taskId)).FirstOrDefault();

    public IReadOnlyList<TaskAskRow> PendingAsks(long? teamId = null) =>
        Query($"SELECT {AskColumns} FROM integration_asks WHERE task_id IS NOT NULL AND state = 'pending' {(teamId is null ? "" : "AND team_id = $t")} ORDER BY id;",
            ReadAsk, ("$t", teamId));

    /// <summary>Every task request still held, answered or not (the restart check asks which ones were removed).</summary>
    public IReadOnlyList<TaskAskRow> AllAsks() =>
        Query($"SELECT {AskColumns} FROM integration_asks WHERE task_id IS NOT NULL ORDER BY id;", ReadAsk);

    /// <summary>
    /// Called when a task's request for the person's approval starts to wait or stops waiting, whoever closed it (the
    /// person, a stale closing, a withdrawal): the count in app.overview changed. It answers at once.
    /// </summary>
    public Action? AsksChanged { get; set; }

    public long InsertAsk(HostTask task, string member, string reason, long deliverable, long causation, string commit, string defHash, string filesHash, string detailJson)
    {
        var id = Scalar("""
            INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq, task_id, commit_sha, definition_hash, files_hash, detail_json)
            VALUES ($at, $i, $t, $m, '[]', $r, $w, $c, $task, $commit, $dh, $fh, $d) RETURNING id;
            """, ("$at", Now()), ("$i", "task:" + task.Def.Name), ("$t", task.TeamId), ("$m", member), ("$r", Clip(reason, 500)), ("$w", deliverable), ("$c", causation),
            ("$task", task.Id), ("$commit", commit), ("$dh", defHash), ("$fh", filesHash), ("$d", detailJson));
        AsksChanged?.Invoke();
        return id;
    }

    /// <summary>Closes a pending ask. A closed-as-stale ask is 'declined' with a note starting "stale:" (the state column has no other word for it).</summary>
    public bool CloseAsk(long id, string state, string? note, Provenance.Actor? who)
    {
        var closed = Count("UPDATE integration_asks SET state = $s, decided_by = $by, decided_at = $now, note = $note WHERE id = $id AND state = 'pending';",
            ("$s", state), ("$by", who?.User), ("$now", Now()), ("$note", note), ("$id", id)) == 1;
        if (closed) AsksChanged?.Invoke();
        return closed;
    }

    /// <summary>When the task's last real decline was, or null (a stale closing is not a decline).</summary>
    public (string At, string? Note)? LastDecline(long taskId) => Query(
        "SELECT decided_at, note FROM integration_asks WHERE task_id = $i AND state = 'declined' AND (note IS NULL OR note NOT LIKE 'stale:%') ORDER BY id DESC LIMIT 1;",
        r => (r.GetString(0), r.StringOrNull(1)), ("$i", taskId)).Select(x => ((string, string?)?)x).FirstOrDefault();

    /// <summary>
    /// When the person last declined this exact command for the team (by the hash of what the request showed), or null.
    /// A declined request's entry is gone, so its decline is found by what was asked, not by the entry.
    /// </summary>
    public (string At, string? Note)? LastDeclineOf(long teamId, string definitionHash) => Query(
        "SELECT decided_at, note FROM integration_asks WHERE team_id = $t AND task_id IS NOT NULL AND definition_hash = $h AND state = 'declined' AND (note IS NULL OR note NOT LIKE 'stale:%') ORDER BY id DESC LIMIT 1;",
        r => (r.GetString(0), r.StringOrNull(1)), ("$t", teamId), ("$h", definitionHash)).Select(x => ((string, string?)?)x).FirstOrDefault();

    /// <summary>
    /// The asks of the team since the time that still wait for the person. An ask the person answered (allowed or declined) no
    /// longer counts, and neither does one a paired companion made: the person told it to. Only the waiting ones can flood the person.
    /// </summary>
    public int AsksSince(long teamId, DateTimeOffset since) => WaitingAsks(teamId, since).Count;

    /// <summary>The times (ISO 8601, oldest first) of the asks <see cref="AsksSince"/> counts.</summary>
    public IReadOnlyList<string> WaitingAsks(long teamId, DateTimeOffset since) => Query(
        """
        SELECT at FROM integration_asks
        WHERE team_id = $t AND task_id IS NOT NULL AND state = 'pending' AND at >= $s
          AND member NOT LIKE '\_companion%' ESCAPE '\'
          AND COALESCE(json_extract(CASE WHEN json_valid(detail_json) THEN detail_json ELSE '{}' END, '$.asker'), '') <> 'companion'
        ORDER BY at;
        """, r => r.GetString(0), ("$t", teamId), ("$s", since.ToString("O", CultureInfo.InvariantCulture)));

    // ------------------------------------------------------------------ calls (the existing log)

    public void Call(HostTask task, string? member, long? deliverable, string decision, string? rule, TaskRunRow? run, Provenance.Actor? who) =>
        Exec("""
            INSERT INTO integration_calls (at, integration, team, team_id, member, deliverable, args, decision, rule, exit_code, duration_ms, output_bytes, via, user_name)
            VALUES ($at, $i, $team, $tid, $m, $w, '[]', $d, $r, $x, $ms, $b, $via, $u);
            """, ("$at", Now()), ("$i", "task:" + task.Def.Name), ("$team", TeamName(task.TeamId)), ("$tid", task.TeamId), ("$m", member), ("$w", deliverable), ("$d", decision), ("$r", rule),
            ("$x", run?.ExitCode), ("$ms", run?.EndedAt is { } e ? (long)(DateTimeOffset.Parse(e, CultureInfo.InvariantCulture) - DateTimeOffset.Parse(run.StartedAt, CultureInfo.InvariantCulture)).TotalMilliseconds : null),
            ("$b", run?.OutputBytes), ("$via", who?.Via), ("$u", who?.User));

    public string? TeamName(long teamId) => Query("SELECT name FROM teams WHERE id = $i;", r => r.GetString(0), ("$i", teamId)).FirstOrDefault();

    // ------------------------------------------------------------------ runs

    private const string RunColumns = "id, task_id, team_id, task_name, state, started_at, ended_at, commit_sha, head_after, definition_hash, files_hash, program_resolved, exit_code, " +
        "timed_out, killed_by, output_bytes, truncated, log_path, log_sha256, dirty_after, ask_id, requested_by, missing_env, " +
        "waits_for_run_id, (SELECT w.task_name FROM host_task_runs w WHERE w.id = host_task_runs.waits_for_run_id), not_run_reason, deliverable, causation_seq, param_values, " +
        "covered_by_run_id, covered_relation, covered_commit, covering_commit, cover_note, " +
        "input_hash, tested_commit, result, duration_ms, tests_passed, tests_failed, failing_tests, reused, reused_from, tests_skipped";

    private static TaskRunRow ReadRun(SqliteDataReader r) => new(r.GetInt64(0), r.LongOrNull(1), r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5),
        r.StringOrNull(6), r.StringOrNull(7), r.StringOrNull(8), r.StringOrNull(9), r.StringOrNull(10), r.StringOrNull(11), r.IsDBNull(12) ? null : r.GetInt32(12), r.GetInt64(13) == 1, r.StringOrNull(14), r.LongOrNull(15),
        r.GetInt64(16) == 1, r.StringOrNull(17), r.StringOrNull(18), r.IsDBNull(19) ? null : r.GetInt64(19) == 1, r.LongOrNull(20), r.StringOrNull(21), r.StringOrNull(22))
    {
        WaitsForRunId = r.LongOrNull(23), WaitsForTaskName = r.StringOrNull(24), NotRunReason = r.StringOrNull(25), Deliverable = r.LongOrNull(26), CausationSeq = r.LongOrNull(27),
        ParamValues = r.StringOrNull(28),
        CoveredByRunId = r.LongOrNull(29), CoveredRelation = r.StringOrNull(30), CoveredCommit = r.StringOrNull(31), CoveringCommit = r.StringOrNull(32),
        CoverNote = r.StringOrNull(33),
        InputHash = r.StringOrNull(34), TestedCommit = r.StringOrNull(35), Result = r.StringOrNull(36), DurationMs = r.LongOrNull(37),
        TestsPassed = r.LongOrNull(38) is { } tp ? (int)tp : null, TestsFailed = r.LongOrNull(39) is { } tf ? (int)tf : null, FailingTests = r.StringOrNull(40), Reused = r.GetInt64(41) == 1, ReusedFrom = r.LongOrNull(42),
        TestsSkipped = r.LongOrNull(43) is { } ts ? (int)ts : null,
    };

    public TaskRunRow? Run(long id) => Query($"SELECT {RunColumns} FROM host_task_runs WHERE id = $i;", ReadRun, ("$i", id)).Select(Whole).FirstOrDefault();

    public IReadOnlyList<TaskRunRow> Runs(long taskId, int limit = 20) =>
        Query($"SELECT {RunColumns} FROM host_task_runs WHERE task_id = $i ORDER BY id DESC LIMIT $n;", ReadRun, ("$i", taskId), ("$n", limit)).Select(Whole).ToList();

    public IReadOnlyList<TaskRunRow> RecentRuns(long? teamId, int limit) =>
        Query($"SELECT {RunColumns} FROM host_task_runs {(teamId is null ? "" : "WHERE team_id = $t")} ORDER BY id DESC LIMIT $n;", ReadRun, ("$t", teamId), ("$n", limit)).Select(Whole).ToList();

    /// <summary>The run an approved ask started (null: none is recorded).</summary>
    public TaskRunRow? RunOfAsk(long askId) =>
        Query($"SELECT {RunColumns} FROM host_task_runs WHERE ask_id = $a ORDER BY id DESC LIMIT 1;", ReadRun, ("$a", askId)).Select(Whole).FirstOrDefault();

    public TaskRunRow? RunningRun(long taskId) =>
        Query($"SELECT {RunColumns} FROM host_task_runs WHERE task_id = $i AND state = 'running' LIMIT 1;", ReadRun, ("$i", taskId)).Select(Whole).FirstOrDefault();

    public TaskRunRow? RunningRunInRepo(string repoPath) =>
        Query("SELECT id, team_id, repo_path FROM host_task_runs WHERE state = 'running' ORDER BY id;", r => (Id: r.GetInt64(0), Team: r.GetInt64(1), Repo: r.GetString(2)))
            .Where(r => string.Equals(appDataRoot is null ? r.Repo : Teams.StoredPaths.Whole(TeamRootOf(r.Team), r.Repo), repoPath, StringComparison.Ordinal))
            .Select(r => Run(r.Id)).FirstOrDefault();

    /// <summary>
    /// Every host task run running now, of every team, oldest first: its task, team, start and the script whose run
    /// waits on it. A run waits for its script when the script's member asked for it ("Team/Member") and a run of that
    /// script on that team is still running (a script run that ended leaves its task run to finish on its own).
    /// </summary>
    public IReadOnlyList<RunningTaskRun> RunningRuns() => ActiveRuns().Where(r => r.State == "running").ToList();

    /// <summary>
    /// Every host task run running or queued now, of every team: the running ones oldest start first, then the queued ones
    /// in queue order. Each with its state, values, who asked, its deliverable and (queued) the run ahead of it.
    /// </summary>
    public IReadOnlyList<RunningTaskRun> ActiveRuns() => Query("""
        SELECT r.id, r.task_name, r.team_id, t.name, r.started_at,
            (SELECT s.name FROM script_uses u
                JOIN scripts s ON s.id = u.script_id
                JOIN teams ut ON ut.id = u.team_id
                JOIN members m ON m.id = u.member_id
             WHERE r.requested_by IS NOT NULL AND ut.name || '/' || m.name = r.requested_by COLLATE NOCASE
                AND EXISTS (SELECT 1 FROM script_runs sr WHERE sr.use_id = u.id AND sr.status = 'running')
             ORDER BY u.id LIMIT 1),
            r.state, r.param_values, r.requested_by, r.deliverable, r.waits_for_run_id,
            r.covered_by_run_id, r.covered_relation, r.covered_commit, r.covering_commit, r.cover_note
        FROM host_task_runs r LEFT JOIN teams t ON t.id = r.team_id
        WHERE r.state IN ('running', 'queued')
        ORDER BY r.state = 'queued', CASE WHEN r.state = 'running' THEN r.started_at END, r.id;
        """, r => new RunningTaskRun(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.StringOrNull(3), r.GetString(4), r.StringOrNull(5))
        {
            State = r.GetString(6), Values = r.StringOrNull(7), RequestedBy = r.StringOrNull(8),
            Deliverable = r.LongOrNull(9) is > 0 and var d ? d : null, WaitsFor = r.LongOrNull(10),
            CoveredByRunId = r.LongOrNull(11), CoveredRelation = r.StringOrNull(12), CoveredCommit = r.StringOrNull(13), CoveringCommit = r.StringOrNull(14),
            CoverNote = r.StringOrNull(15),
        });

    /// <summary>The runs left 'running' (read at start, before <see cref="MarkInterrupted"/>).</summary>
    public IReadOnlyList<TaskRunRow> RunningRunRows() => Query($"SELECT {RunColumns} FROM host_task_runs WHERE state = 'running' ORDER BY id;", ReadRun).Select(Whole).ToList();

    /// <summary>
    /// Called when a host task run starts or ends (or runs left from a closed app are marked cut off): app.overview's
    /// list of the host tasks running now changed. It answers at once.
    /// </summary>
    public Action? RunsChanged { get; set; }

    /// <param name="paramValues">The run's values as JSON {name: value-as-passed}; null for a task without parameters.</param>
    public long InsertRun(HostTask task, string repoPath, long? askId, string? requestedBy, string commit, string defHash, string filesHash, string program, string? missingEnv,
        Provenance.Actor? who, long? deliverable = null, long? causation = null, string? paramValues = null) =>
        Insert("running", task, repoPath, askId, requestedBy, commit, defHash, filesHash, program, missingEnv, who, null, deliverable, causation, paramValues);

    /// <summary>
    /// An allowed run that waits for <paramref name="waitsFor"/> (the run ahead of it on its task or checkout): state 'queued',
    /// started_at the time it was queued until it starts.
    /// </summary>
    public long InsertQueued(HostTask task, string repoPath, long? askId, string? requestedBy, string commit, string defHash, string filesHash, string program,
        Provenance.Actor? who, long waitsFor, long? deliverable, long? causation, string? paramValues = null) =>
        Insert("queued", task, repoPath, askId, requestedBy, commit, defHash, filesHash, program, null, who, waitsFor, deliverable, causation, paramValues);

    private long Insert(string state, HostTask task, string repoPath, long? askId, string? requestedBy, string commit, string defHash, string filesHash, string program,
        string? missingEnv, Provenance.Actor? who, long? waitsFor, long? deliverable, long? causation, string? paramValues)
    {
        var id = Scalar("""
            INSERT INTO host_task_runs (task_id, team_id, task_name, repo_path, ask_id, requested_by, started_at, commit_sha, definition_hash, files_hash, program_resolved, missing_env,
                state, via, user_name, waits_for_run_id, deliverable, causation_seq, param_values)
            VALUES ($t, $team, $n, $p, $a, $rb, $now, $c, $dh, $fh, $prog, $me, $state, $via, $u, $wf, $dv, $cs, $pv) RETURNING id;
            """, ("$t", task.Id), ("$team", task.TeamId), ("$n", task.Def.Name), ("$p", Stored(task.TeamId, repoPath)), ("$a", askId), ("$rb", requestedBy), ("$now", Now()), ("$c", commit),
            ("$dh", defHash), ("$fh", filesHash), ("$prog", program), ("$me", missingEnv), ("$state", state), ("$via", who?.Via), ("$u", who?.User),
            ("$wf", waitsFor), ("$dv", deliverable), ("$cs", causation), ("$pv", paramValues));
        RunsChanged?.Invoke();
        return id;
    }

    /// <summary>A queued run's turn came: it is 'running' from now, at what is checked now. False when it no longer waited.</summary>
    public bool StartQueued(long id, string commit, string defHash, string filesHash, string program, string? missingEnv)
    {
        var started = Count("""
            UPDATE host_task_runs SET state = 'running', started_at = $now, waits_for_run_id = NULL, commit_sha = $c, definition_hash = $dh, files_hash = $fh,
                program_resolved = $prog, missing_env = $me WHERE id = $id AND state = 'queued';
            """, ("$id", id), ("$now", Now()), ("$c", commit), ("$dh", defHash), ("$fh", filesHash), ("$prog", program), ("$me", missingEnv)) == 1;
        if (started) RunsChanged?.Invoke();
        return started;
    }

    /// <summary>
    /// A queued run leaves the queue without running: 'not-run' (cancelled, the app restarted) or 'refused' (its turn came and a
    /// check refused it), with the reason. False when it no longer waited.
    /// </summary>
    public bool EndQueued(long id, string state, string reason, string? headAfter = null, bool? dirtyAfter = null)
    {
        var ended = Count("""
            UPDATE host_task_runs SET state = $s, ended_at = $now, not_run_reason = $r, waits_for_run_id = NULL, head_after = $h, dirty_after = $d
            WHERE id = $id AND state = 'queued';
            """, ("$id", id), ("$s", state), ("$now", Now()), ("$r", reason), ("$h", headAfter), ("$d", dirtyAfter is null ? null : dirtyAfter.Value ? 1 : 0)) == 1;
        if (ended) RunsChanged?.Invoke();
        return ended;
    }

    /// <summary>Who a queued run waits for now (the queue moved on: the run ahead of it ended or left).</summary>
    public void SetWaitsFor(long id, long waitsFor)
    {
        if (Count("UPDATE host_task_runs SET waits_for_run_id = $w WHERE id = $id AND state = 'queued' AND waits_for_run_id IS NOT $w;", ("$id", id), ("$w", waitsFor)) == 1)
            RunsChanged?.Invoke();
    }

    /// <summary>
    /// A queued request waits on <paramref name="byRun"/> instead of running itself (it also names that run as the one it waits for).
    /// False when it no longer waited.
    /// </summary>
    public bool SetCovered(long id, long byRun, string relation, string? commit, string? coveringCommit)
    {
        var set = Count("""
            UPDATE host_task_runs SET covered_by_run_id = $b, covered_relation = $r, covered_commit = $c, covering_commit = $cc, waits_for_run_id = $b
            WHERE id = $id AND state = 'queued';
            """, ("$id", id), ("$b", byRun), ("$r", relation), ("$c", commit), ("$cc", coveringCommit)) == 1;
        if (set) RunsChanged?.Invoke();
        return set;
    }

    /// <summary>A covered request runs on its own after all: no cover, queued behind <paramref name="waitsFor"/> (null: nothing ahead).</summary>
    public void ClearCovered(long id, long? waitsFor, string note)
    {
        if (Count("""
                UPDATE host_task_runs SET covered_by_run_id = NULL, covered_relation = NULL, covered_commit = NULL, covering_commit = NULL, waits_for_run_id = $w, cover_note = $n
                WHERE id = $id AND state = 'queued';
                """, ("$id", id), ("$w", waitsFor), ("$n", note)) == 1)
            RunsChanged?.Invoke();
    }

    /// <summary>The variables a run could not be given (names, or a Connection's binding; never a value).</summary>
    public void SetMissingEnv(long id, string missing) => Exec("UPDATE host_task_runs SET missing_env = $m WHERE id = $id;", ("$id", id), ("$m", missing));

    /// <summary>Every queued run, in request order.</summary>
    public IReadOnlyList<TaskRunRow> QueuedRuns() => Query($"SELECT {RunColumns} FROM host_task_runs WHERE state = 'queued' ORDER BY id;", ReadRun);

    /// <summary>A task's queued runs, in queue order (a request covered by another run waits too, and is listed).</summary>
    public IReadOnlyList<long> QueuedRunIds(long taskId) =>
        Query("SELECT id FROM host_task_runs WHERE task_id = $i AND state = 'queued' ORDER BY id;", r => r.GetInt64(0), ("$i", taskId));

    /// <summary>A task's runs running now, oldest first (more than one when its runs-at-once is above 1).</summary>
    public IReadOnlyList<long> RunningRunIds(long taskId) =>
        Query("SELECT id FROM host_task_runs WHERE task_id = $i AND state = 'running' ORDER BY id;", r => r.GetInt64(0), ("$i", taskId));

    public void FinishRun(long id, string state, int? exitCode, bool timedOut, string? killedBy, long? bytes, bool truncated, string? logPath, string? logSha,
        string? headAfter, bool? dirtyAfter, string? notRunReason = null)
    {
        if (logPath is not null && appDataRoot is not null && Query("SELECT team_id FROM host_task_runs WHERE id = $i;", r => r.GetInt64(0), ("$i", id)) is [var teamId])
            logPath = Stored(teamId, logPath);
        var now = Now();
        // The record: a run that ran passed (exit 0 within its time), failed, or was stopped; a run refused before it started has no result.
        var result = state switch
        {
            "stopped" => RunResults.Stopped,
            "done" => exitCode == 0 && !timedOut && killedBy is null ? RunResults.Passed : RunResults.Failed,
            _ => null,
        };
        Exec("""
            UPDATE host_task_runs SET state = $s, ended_at = $now, exit_code = $x, timed_out = $to, killed_by = $kb, output_bytes = $b, truncated = $tr, log_path = $lp,
                log_sha256 = $ls, head_after = $h, dirty_after = $d, waits_for_run_id = NULL, not_run_reason = coalesce($nr, not_run_reason),
                result = $res, duration_ms = $ms WHERE id = $id;
            """, ("$id", id), ("$s", state), ("$now", now), ("$x", exitCode), ("$to", timedOut ? 1 : 0), ("$kb", killedBy), ("$b", bytes), ("$tr", truncated ? 1 : 0),
            ("$lp", logPath), ("$ls", logSha), ("$h", headAfter), ("$d", dirtyAfter is null ? null : dirtyAfter.Value ? 1 : 0), ("$nr", notRunReason),
            ("$res", result), ("$ms", result is null ? null : MillisecondsSinceStart(id, now)));
        RunsChanged?.Invoke();
    }

    private long? MillisecondsSinceStart(long id, string endedAt)
    {
        var started = Query("SELECT started_at FROM host_task_runs WHERE id = $i;", r => r.GetString(0), ("$i", id)).FirstOrDefault();
        return started is not null && DateTimeOffset.TryParse(started, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var s)
            && DateTimeOffset.TryParse(endedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e)
            ? Math.Max(0, (long)(e - s).TotalMilliseconds) : null;
    }

    /// <summary>
    /// What a run's result depends on, set when it starts: the hash of its inputs and the commit whose tree it covers. A row already
    /// recorded as reused (<see cref="MarkAttached"/>) keeps its covering run's, even when this comes late.
    /// </summary>
    public void SetRunInput(long id, string? inputHash, string? testedCommit) =>
        Exec("UPDATE host_task_runs SET input_hash = $h, tested_commit = $c WHERE id = $id AND reused = 0;", ("$id", id), ("$h", inputHash), ("$c", testedCommit));

    /// <summary>The counts and failing test names a results file gave for a run that ended (null leaves a value as it is).</summary>
    public void SetTestResults(long id, int? passed, int? failed, IReadOnlyList<string>? failing, int? skipped = null) =>
        Exec("UPDATE host_task_runs SET tests_passed = coalesce($p, tests_passed), tests_failed = coalesce($f, tests_failed), tests_skipped = coalesce($s, tests_skipped), failing_tests = coalesce($t, failing_tests) WHERE id = $id;",
            ("$id", id), ("$p", passed), ("$f", failed), ("$s", skipped), ("$t", failing is null ? null : JsonSerializer.Serialize(failing)));

    /// <summary>The report a run leaves (its events and results file, <see cref="HostRunStored"/>), kept so it survives a restart.</summary>
    public void SetRunReport(long id, string reportJson) =>
        Exec("UPDATE host_task_runs SET report_json = $r WHERE id = $id;", ("$id", id), ("$r", reportJson));

    public string? RunReportJson(long id) =>
        Query("SELECT report_json FROM host_task_runs WHERE id = $i;", r => r.StringOrNull(0), ("$i", id)).FirstOrDefault();

    /// <summary>A run that took over another's end (a covered request) gets that run's report and counts.</summary>
    public void CopyRunReport(long fromId, long toId) =>
        Exec("UPDATE host_task_runs SET report_json = (SELECT report_json FROM host_task_runs WHERE id = $f), tests_passed = (SELECT tests_passed FROM host_task_runs WHERE id = $f), " +
             "tests_failed = (SELECT tests_failed FROM host_task_runs WHERE id = $f), tests_skipped = (SELECT tests_skipped FROM host_task_runs WHERE id = $f), " +
             "failing_tests = (SELECT failing_tests FROM host_task_runs WHERE id = $f) WHERE id = $t;", ("$f", fromId), ("$t", toId));

    /// <summary>
    /// A covered request that got its covering run's result is recorded like a reused answer: reused = 1, reused_from the covering
    /// run, duration 0 (nothing ran for it), and the covering run's input hash and tested commit. Its cover columns stay.
    /// Migration 0118 applies the same rule to rows written before it.
    /// </summary>
    public void MarkAttached(long fromId, long toId)
    {
        Exec("""
            UPDATE host_task_runs SET reused = 1, reused_from = $f, duration_ms = 0,
                input_hash = (SELECT c.input_hash FROM host_task_runs c WHERE c.id = $f),
                tested_commit = (SELECT c.tested_commit FROM host_task_runs c WHERE c.id = $f)
            WHERE id = $t;
            """, ("$f", fromId), ("$t", toId));
        RunsChanged?.Invoke();
    }

    /// <summary>The running times (ms) of the last <paramref name="limit"/> runs of a program of the team that passed, newest first; a run that was only a reused answer never counts.</summary>
    public IReadOnlyList<long> PassedDurations(long teamId, string program, int limit, long excludeRunId) =>
        Query("SELECT duration_ms FROM host_task_runs WHERE team_id = $t AND task_name = $n AND result = 'passed' AND reused = 0 AND duration_ms IS NOT NULL AND id <> $x ORDER BY id DESC LIMIT $l;",
            r => r.GetInt64(0), ("$t", teamId), ("$n", program), ("$x", excludeRunId), ("$l", limit)).ToList();

    /// <summary>
    /// The latest run of <paramref name="program"/> (the task's name) of the team that passed on exactly these inputs
    /// (<see cref="HostTaskInputs.Hash"/>), or null. A run that failed or was stopped is never returned.
    /// </summary>
    public TaskRunRow? PassedRun(long teamId, string program, string inputHash) =>
        Query($"SELECT {RunColumns} FROM host_task_runs WHERE team_id = $t AND task_name = $n AND input_hash = $h AND result = 'passed' AND reused = 0 ORDER BY id DESC LIMIT 1;",
            ReadRun, ("$t", teamId), ("$n", program), ("$h", inputHash)).Select(Whole).FirstOrDefault();

    /// <summary>
    /// The run that answers a request for <paramref name="program"/> of the team on exactly these inputs, or null. It is the latest
    /// one that passed or failed on its own (exit code not 0, not timed out, not killed; a stopped run and a row written for a reused
    /// answer never count), and only when it passed or its record shows it tested something: a passed or failed test counted, or a
    /// failing test named. A failure that tested nothing may be the network or a server, so it answers nothing, and no older run
    /// answers in its place.
    /// </summary>
    public TaskRunRow? EndedRun(long teamId, string program, string inputHash) =>
        Query($"SELECT {RunColumns} FROM host_task_runs WHERE team_id = $t AND task_name = $n AND input_hash = $h AND reused = 0 " +
              "AND (result = 'passed' OR (result = 'failed' AND timed_out = 0 AND killed_by IS NULL)) ORDER BY id DESC LIMIT 1;",
            ReadRun, ("$t", teamId), ("$n", program), ("$h", inputHash)).Select(Whole).FirstOrDefault() is { } latest
        && (latest.Result == RunResults.Passed || TestedSomething(latest)) ? latest : null;

    private static bool TestedSomething(TaskRunRow run) => run.TestsPassed > 0 || run.TestsFailed > 0 || run.FailingTests is not (null or "[]");

    /// <summary>
    /// The records of runs that ended (a result is set), newest first, narrowed by <paramref name="filter"/>: program (the task's
    /// name), team, deliverable, commit (the tested commit, else the starting one; a full sha or a prefix of 7 or more), input hash,
    /// result, and runs ended at or after <see cref="RunRecordFilter.Since"/>.
    /// </summary>
    public IReadOnlyList<TaskRunRow> RunRecords(RunRecordFilter filter, int limit = 50)
    {
        var where = new List<string> { "result IS NOT NULL" };
        var args = new List<(string, object?)>();
        void Add(string clause, string name, object? value) { where.Add(clause); args.Add((name, value)); }
        if (filter.Program is { Length: > 0 } p) Add("task_name = $p", "$p", p);
        if (filter.TeamId is { } t) Add("team_id = $t", "$t", t);
        if (filter.Deliverable is { } d) Add("deliverable = $d", "$d", d);
        if (filter.Commit is { Length: > 0 } c)
        {
            var escaped = c.ToLowerInvariant().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
            Add("(lower(coalesce(tested_commit, commit_sha)) LIKE $c || '%' ESCAPE '\\')", "$c", escaped);
        }
        if (filter.InputHash is { Length: > 0 } h) Add("input_hash = $h", "$h", h);
        if (filter.Result is { Length: > 0 } r) Add("result = $r", "$r", r);
        if (filter.Since is { } since) Add("ended_at >= $s", "$s", since.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        args.Add(("$n", Math.Clamp(limit, 1, 500)));
        return Query($"SELECT {RunColumns} FROM host_task_runs WHERE {string.Join(" AND ", where)} ORDER BY id DESC LIMIT $n;", ReadRun, [.. args]).Select(Whole).ToList();
    }

    /// <summary>
    /// A request answered by an earlier ended run (passed, or failed on its own) leaves its own row: ended 'done' with that run's result,
    /// exit code and log path, reused = 1 and reused_from (and covered_by) the run it reused, the same input hash and tested commit,
    /// duration 0. Nothing ran. Returns the new run's id.
    /// </summary>
    public long InsertReused(HostTask task, TaskRunRow original, string? requestedBy, long? deliverable, long? causation, Provenance.Actor? who)
    {
        var now = Now();
        var id = Scalar("""
            INSERT INTO host_task_runs (task_id, team_id, task_name, repo_path, requested_by, started_at, ended_at, commit_sha, definition_hash, files_hash, program_resolved,
                exit_code, state, via, user_name, deliverable, causation_seq, param_values, input_hash, tested_commit, result, duration_ms, reused, reused_from,
                log_path, covered_by_run_id, covered_relation, covered_commit, covering_commit)
            VALUES ($t, $team, $n, $p, $rb, $now, $now, $c, $dh, $fh, $prog, $x, 'done', $via, $u, $dv, $cs, $pv, $ih, $tc, $res, 0, 1, $from,
                $lp, $from, 'same', $tc, $tc) RETURNING id;
            """, ("$t", task.Id), ("$team", task.TeamId), ("$n", task.Def.Name), ("$p", Query("SELECT repo_path FROM host_task_runs WHERE id = $i;", r => r.GetString(0), ("$i", original.Id)).FirstOrDefault() ?? ""),
            ("$rb", requestedBy), ("$now", now), ("$c", original.CommitSha), ("$dh", original.DefinitionHash), ("$fh", original.FilesHash), ("$prog", original.ProgramResolved),
            ("$via", who?.Via), ("$u", who?.User), ("$dv", deliverable), ("$cs", causation), ("$pv", original.ParamValues), ("$ih", original.InputHash), ("$tc", original.TestedCommit),
            ("$from", original.Id), ("$x", original.ExitCode ?? 0), ("$res", original.Result ?? RunResults.Passed), ("$lp", original.LogPath));
        RunsChanged?.Invoke();
        return id;
    }

    /// <summary>
    /// How many runs of the program the deliverable has executed: runs that started (running now, or ended with a result). A row
    /// written for a reused answer, a refused run and one that never ran are not counted.
    /// </summary>
    public int ExecutedRuns(long teamId, string program, long deliverable) =>
        (int)Scalar("SELECT count(*) FROM host_task_runs WHERE team_id = $t AND task_name = $n AND deliverable = $d AND reused = 0 AND (result IS NOT NULL OR state = 'running');",
            ("$t", teamId), ("$n", program), ("$d", deliverable));

    /// <summary>On app start: a run left 'running' means the app died (the job object killed the process).</summary>
    public int MarkInterrupted()
    {
        var marked = Count("UPDATE host_task_runs SET state = 'interrupted', ended_at = $now, killed_by = 'app-exit', not_run_reason = $why, result = 'stopped' WHERE state = 'running';",
            ("$now", Now()), ("$why", HostTaskRunText.Interrupted));
        if (marked > 0) RunsChanged?.Invoke();
        return marked;
    }

    // ------------------------------------------------------------------ plumbing
    public static string Clip(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    private SqliteConnection Open()
    {
        var c = Storage.Db.Open(connectionString);
        return c;
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> read, params (string, object?)[] args)
    {
        using var c = Open();
        return c.Query(sql, read, args);
    }

    private void Exec(string sql, params (string, object?)[] args) => Count(sql, args);

    private int Count(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        return c.Exec(sql, args);
    }

    private long Scalar(string sql, params (string, object?)[] args)
    {
        using var c = Open();
        return c.ScalarLong(sql, args);
    }
}
