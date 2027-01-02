namespace Yawble.Core.Logs;

/// <summary>One column of a log source. <paramref name="Sql"/> reads it from the source's FROM clause (alias t).
/// <paramref name="Kind"/>: "time", "text" or "number". <paramref name="Filter"/>: the dialog offers its values.</summary>
public sealed record LogColumn(string Key, string Label, string Sql, string Kind = "text", bool Filter = false);

/// <summary>
/// How old entries of a source are deleted: rows of <paramref name="Table"/> whose <paramref name="TimeColumn"/> is
/// before the cutoff (and match <paramref name="Where"/>). <paramref name="FileColumn"/>: a file each row names, deleted
/// with it. <paramref name="Loss"/>: what the person loses, said before they confirm. <paramref name="Also"/>: more
/// tables the log reads, pruned with it by the same cutoff (their own time column and Where; their own DefaultDays,
/// Loss and FileColumn are not used). <paramref name="Before"/>: the same, pruned before this table (rows that point at
/// its rows, which a Where finds through them). <paramref name="Prepare"/>: statements run first in the prune's
/// transaction (and in the preview's), with @cutoff and @quietSince, that fill the temp tables the Where clauses read, so
/// every table goes by one decision taken once. <paramref name="Key"/>: the column a chunk of rows is chosen by (rowid;
/// a table without one names its own). <paramref name="Lift"/>: triggers that refuse a delete, dropped for this prune
/// only and made again exactly as they were in the same transaction. <paramref name="FolderColumn"/>: a folder each row
/// names, as a path relative to the app's root with '/' between names (NULL: none), deleted after the rows are.
/// </summary>
public sealed record LogPrune(string Table, string TimeColumn, int? DefaultDays, string Loss, string? Where = null, string? FileColumn = null,
    IReadOnlyList<LogPrune>? Also = null, IReadOnlyList<LogPrune>? Before = null, string? Prepare = null, string Key = "rowid",
    IReadOnlyList<string>? Lift = null, string? FolderColumn = null)
{
    /// <summary>Each in <see cref="Before"/>, this table, then each in <see cref="Also"/>.</summary>
    public IEnumerable<LogPrune> Tables => [.. Before ?? [], this, .. Also ?? []];
}

/// <summary>
/// A log in the database. <paramref name="From"/> is its FROM clause with the alias t; <paramref name="TeamWhere"/> and
/// <paramref name="MemberWhere"/> are predicates over the parameters @team, @teamId, @member ("Team/Name"), @name and
/// @memberId. <paramref name="Prune"/> null: kept, because <paramref name="KeptBecause"/>. <paramref name="AppWhere"/>: the
/// rows about no team and no member (the app filter); null: the source has none to offer. <paramref name="LevelSql"/>:
/// each row's level (<see cref="LogLevels"/>), for the Level filter and the rows' "level"; null: the source has no levels.
/// <paramref name="ReadsInSpans"/>: a page newest first is read one stretch of time after another (the last day first),
/// for a source that gathers several tables and so has no index of its own to read its newest rows from.
/// </summary>
public sealed record LogSource(
    string Id, string Title, string Group, string About, string From, string RowId, string Time,
    IReadOnlyList<LogColumn> Columns, string? TeamWhere, string? MemberWhere, LogPrune? Prune, string? KeptBecause = null,
    string? AppWhere = null, string? LevelSql = null, bool ReadsInSpans = false);

/// <summary>Every log the app keeps in its database, and the combined view of a member's activity across them.</summary>
public static class LogSources
{
    public const string Activity = "activity";

    /// <summary>The Script runs log's id.</summary>
    public const string ScriptRuns = "scripts";

    /// <summary>The team part and the name part of a "Team/Name" key.</summary>
    private static string TeamOf(string key) => $"substr({key}, 1, instr({key}, '/') - 1)";
    private static string NameOf(string key) => $"substr({key}, instr({key}, '/') + 1)";
    private static string IsTeamOf(string key) => $"substr({key}, 1, length(@team) + 1) = @team || '/'";

    /// <summary>A row's team, of a table that keeps the team's id beside its name (0099): its name now, by the id.</summary>
    private static string TeamNow(string alias) => Storage.TeamLink.NameOf(alias + ".team_id", alias + ".team");

    /// <summary>The row is the chosen team's, by the team's id (a name no team has matches nothing).</summary>
    private static string TeamIs(string alias) => $"{alias}.team_id = @teamId";

    public static readonly IReadOnlyList<LogSource> All =
    [
        new(Activity, "All activity", "Activity",
            "Everything that happened, by members, teams and the app. It gathers every log at once: what each member did or was asked to do (runs, network, tool calls, approvals, model requests, messages, transcripts, agent changes), and every Audit entry, including those about a whole team (shown as <Team>) or the app itself (shown as app).",
            ActivityFrom, "t.rid", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("source", "Source", "t.source", Filter: true),
                new("team", "Team", $"NULLIF({TeamOf("t.member")}, '')", Filter: true),
                new("member", "Member", NameOf("t.member")),
                new("event", "Event", "t.event"),
                new("details", "Details", "t.details"),
            ],
            IsTeamOf("t.member"), "t.member = @member", null,
            "it is read from the other logs; prune each of them instead",
            AppWhere: $"t.member = '{Provenance.AuditLog.AppKey}'",
            // The level logs.tail gives the same entry (LogLevels.OfActivity).
            LevelSql: "yawble_log_level(t.source, t.event, t.details)",
            ReadsInSpans: true),

        new("audit", "Audit", "Accountability",
            "Every change made from the window, a Cloud Link viewer, the Concierge or a paired program: who, how, which call, what it was about, and whether it worked. Never a key, a token or a message.",
            "audit_log t", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("via", "Via", "t.via", Filter: true),
                new("user", "Who", "t.user_name", Filter: true),
                new("client", "Program", "t.client", Filter: true),
                new("method", "Call", "t.method", Filter: true),
                new("target", "About", "t.target"),
                new("outcome", "Outcome", "t.outcome"),
            ],
            "(instr(t.target || ' ', 'team=' || @team || ' ') > 0 OR (' ' || t.target || ' ') LIKE '% teamId=' || @teamId || ' %')",
            "((' ' || t.target || ' ') LIKE '% memberId=' || @memberId || ' %' OR (instr(t.target || ' ', 'team=' || @team || ' ') > 0 AND instr(t.target || ' ', ' member=' || @name || ' ') > 0))",
            new("audit_log", "at", 365, "who changed what, and when, for those entries. The record of changes made before the cutoff is gone; nothing in the app itself changes.")),

        new("gateway", "Network", "Security",
            "Each run's gateway: its first model request to each model API (where the credential is swapped in) and every one that failed, every connection it allowed or refused (a host refused again, over plain http or https, is counted on one row), sign-in problems and rate limits.",
            "gateway_events t", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", TeamOf("t.member"), Filter: true),
                new("member", "Member", NameOf("t.member")),
                new("kind", "Event", "t.kind", Filter: true),
                new("method", "Method", "t.method", Filter: true),
                new("target", "Host or path", "COALESCE(t.target, t.vhost)"),
                new("status", "Status", "t.status", "number"),
                new("detail", "Detail", "t.detail"),
                new("count", "Times", "t.count", "number"),
            ],
            IsTeamOf("t.member"), "t.member = @member",
            new("gateway_events", "at", 365, "the record of which hosts each run reached or was refused. The guardrail check's report of its own run is kept.")),

        new("runs", "Runs", "Security",
            "One row per sandboxed run: who, which CLI and model, how it ended, its exit code and duration, whether anything outlived it, the policy in force, and the commit it started from.",
            "run_records t", "t.id", "t.started_at",
            [
                new("at", "Started", "t.started_at", "time"),
                new("team", "Team", TeamNow("t"), Filter: true),
                new("member", "Member", "t.member"),
                new("cli", "CLI", "t.cli", Filter: true),
                new("model", "Model", "t.model", Filter: true),
                new("kind", "Kind", "t.kind", Filter: true),
                new("end", "Ended", "t.end_class", Filter: true),
                new("exit", "Exit", "t.exit_code", "number"),
                new("duration", "Seconds", "ROUND(t.duration_ms / 1000.0, 1)", "number"),
                new("reason", "Reason", "t.reason"),
            ],
            TeamIs("t"), TeamIs("t") + " AND t.member = @name",
            // An ended interactive terminal session (sessions) goes by when it ended; one still going is never touched.
            new("run_records", "started_at", 365, "how each run before the cutoff ended. The agent's last run and the Settings > Agents run history lose those runs, and ended terminal sessions from before the cutoff leave each team's count of runs and waits.",
                Also: [new("sessions", "ended_at", null, "", Where: "state <> 'running' AND ended_at IS NOT NULL")])),

        new("tools", "Tool calls", "Accountability",
            "Each tool call an agent or a script made through an integration: the program, its action and arguments (the argument names and only the values that are not message content; a phone number to its last 4 digits), the rule that decided, how it ended (a program's exit code, a web API's HTTP status), how long it took, how much it returned, how it was made and in which deliverable. A script's routine mailbox list calls are one row per member per hour, unless one failed.",
            "integration_calls t", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", TeamNow("t"), Filter: true),
                new("member", "Member", NameOf("t.member")),
                new("integration", "Tool", "t.integration", Filter: true),
                new("args", "Arguments", "t.args"),
                new("decision", "Decision", "t.decision", Filter: true),
                new("rule", "Rule", "t.rule"),
                new("exit", "Exit/HTTP", "t.exit_code", "number"),
                new("duration", "Ms", "t.duration_ms", "number"),
                new("bytes", "Bytes", "t.output_bytes", "number"),
                new("via", "Via", "t.via", Filter: true),
                new("deliverable", "Deliverable", "t.deliverable", "number"),
            ],
            TeamIs("t"), "t.member = @member",
            new("integration_calls", "at", 365, "the record of which tool calls agents made and which rule allowed or refused each.")),

        new("approvals", "Approvals", "Accountability",
            "Tool calls that asked first, hosts agents were refused (network), and folders agents asked for: what was asked, why, and who approved or declined it, and for whom a host was allowed.",
            ApprovalsFrom, "t.rid", "t.at",
            [
                new("at", "Asked", "t.at", "time"),
                new("team", "Team", "tm.name", Filter: true),
                new("member", "Member", NameOf("t.member")),
                new("integration", "Tool", "t.integration", Filter: true),
                new("args", "Arguments", "t.args"),
                new("state", "State", "t.state", Filter: true),
                new("by", "Decided by", "t.decided_by", Filter: true),
                new("decided", "Decided", "t.decided_at", "time"),
            ],
            "tm.name = @team", "t.member = @member",
            // An answered ask goes by when it was answered, not raised: one that waited past the retention must not be
            // pruned the moment the person answers it (for a denied network ask that would lift the 24-hour DenyQuiet).
            // A network denial and a host tool Not now are also kept while their 24-hour quiet lasts (@quietSince), whatever
            // the cutoff: pruning them all would let the agent ask again at once. A tool ask's events go with it, first.
            new("integration_asks", AnsweredAt, 365, "who approved or declined those requests, who allowed or denied which host, which developer tools and folders agents asked for and what the person did. Requests still waiting for an answer, a tool still installing, and a host denial or a tool's Not now from the last 24 hours are never pruned.", Where: "state <> 'pending'",
                Also:
                [
                    new("network_asks", AnsweredAt, null, "", Where: "state <> 'pending' AND NOT (state = 'denied' AND " + AnsweredAt + " >= @quietSince)"),
                    new("tool_ask_events", "(SELECT COALESCE(q.decided_at, q.at) FROM tool_asks q WHERE q.id = tool_ask_events.ask_id)", null, "",
                        Where: $"ask_id IN (SELECT id FROM tool_asks WHERE {ToolAskGoes})"),
                    new("tool_asks", AnsweredAt, null, "", Where: ToolAskGoes),
                    // A folder request waiting for an answer stays; an answered one goes by when it was answered, its events first.
                    new("folder_ask_events", "(SELECT COALESCE(q.decided_at, q.at) FROM folder_asks q WHERE q.id = folder_ask_events.ask_id)", null, "",
                        Where: "ask_id IN (SELECT id FROM folder_asks WHERE state <> 'pending')"),
                    new("folder_asks", AnsweredAt, null, "", Where: "state <> 'pending'"),
                ])),

        new("usage", "Model usage", "Usage",
            "Tokens for each model request: input, output and cache, by run, member and model.",
            "usage_events t", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", TeamOf("t.member"), Filter: true),
                new("member", "Member", NameOf("t.member")),
                new("model", "Model", "t.model", Filter: true),
                new("input", "Input", "t.input_tokens", "number"),
                new("output", "Output", "t.output_tokens", "number"),
                new("cacheRead", "Cache read", "t.cache_read_tokens", "number"),
                new("cacheWrite", "Cache write", "t.cache_write_tokens", "number"),
                new("status", "Status", "t.status", "number"),
            ],
            IsTeamOf("t.member"), "t.member = @member",
            new("usage_events", "at", 365, "the token counts of those model requests. Usage totals that include that period, such as a backlog item's dispatches, count fewer tokens.")),

        new("changes", "Agent changes", "Accountability",
            "Every change of an agent's CLI or model, and of the default model, and who made it.",
            "agent_changes t", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("kind", "Change", "t.kind", Filter: true),
                new("subject", "Of", "t.subject"),
                new("fromAgent", "From agent", "t.from_agent"),
                new("toAgent", "To agent", "t.to_agent"),
                new("fromModel", "From model", "t.from_model"),
                new("toModel", "To model", "t.to_model"),
                new("by", "By", "t.actor_user", Filter: true),
                new("how", "How", "t.how", Filter: true),
            ],
            "(t.subject LIKE 'member:%' AND substr(t.subject, 8, length(@team) + 1) = @team || '/' OR t.subject = 'manager:' || @team)",
            "(t.subject = 'member:' || @member OR (@name = 'Manager' AND t.subject = 'manager:' || @team))",
            // The log is append-only (0035: triggers refuse an update and a delete). Pruning alone lifts the delete trigger, inside its
            // transaction, and each subject's newest change stays however old: it says what the agent runs with now.
            new("agent_changes", "at", 365,
                "which CLI and model each agent used before the cutoff, and who changed it. Settings > Agents, History, shows only the changes after it. Each agent's newest change is never pruned.",
                Where: "id < (SELECT max(k.id) FROM agent_changes k WHERE k.subject = agent_changes.subject)", Lift: ["agent_changes_no_delete"])),

        new("tasks", "Programs run on this computer", "Accountability",
            "Each run of a program you let agents run: which program, for which team, who asked, how it ended, and where its output went.",
            "host_task_runs t LEFT JOIN teams tm ON tm.id = t.team_id", "t.id", "t.started_at",
            [
                new("at", "Started", "t.started_at", "time"),
                new("team", "Team", "tm.name", Filter: true),
                new("task", "Task", "t.task_name", Filter: true),
                new("by", "Asked by", "t.requested_by", Filter: true),
                new("state", "State", "t.state", Filter: true),
                new("exit", "Exit", "t.exit_code", "number"),
                new("program", "Program", "t.program_resolved"),
                new("log", "Output", "t.log_path"),
            ],
            "tm.name = @team", "t.requested_by = @member",
            new("host_task_runs", "started_at", 365, "the record of those runs of programs agents may run. Their output files in the team's documents stay.", Where: "ended_at IS NOT NULL")),

        new(ScriptRuns, "Script runs", "Work history",
            "Each run of a script, and each Test run: its team and script, what started it (a trigger, a tell, an agent, the person, a test), what ran (the saved version, the working files or a Test run), how it ended, why it failed, its exit code and how long it took. A run that did not start because one was going is here as skipped. The script's page shows each run's output. An old run is deleted with its output; each script's newest runs in a team stay.",
            "script_runs t JOIN script_uses u ON u.id = t.use_id JOIN scripts s ON s.id = u.script_id JOIN teams tm ON tm.id = u.team_id", "t.id", "t.started_at",
            [
                new("at", "Started", "t.started_at", "time"),
                new("team", "Team", "tm.name", Filter: true),
                new("script", "Script", "s.name", Filter: true),
                new("startedBy", "Started by", "t.started_by"),
                new("ran", "Ran", "CASE WHEN t.test = 1 THEN 'test run' WHEN t.working = 1 THEN 'working files' ELSE 'version ' || substr(COALESCE(t.commit_sha, '?'), 1, 8) END", Filter: true),
                new("status", "Outcome", "t.status", Filter: true),
                new("reason", "Reason", "t.reason"),
                new("exit", "Exit", "t.exit_code", "number"),
                new("duration", "Seconds", "ROUND((julianday(t.ended_at) - julianday(t.started_at)) * 86400.0, 1)", "number"),
                new("ended", "Ended", "t.ended_at", "time"),
                new("run", "Script run", "t.id", "number"),
            ],
            "tm.name = @team", "u.member_id = @memberId",
            // An ended run goes by when it ended. Each team's newest ended runs of a script stay however old (its page lists them and
            // FailuresInARow reads them), and a run still going is never touched. A run's waiting tells go with its row.
            new("script_runs", "ended_at", Scripts.ScriptStore.RunRetentionDays,
                $"those runs: their output, result and reason, on the script's page and in this log. Each script's newest {Scripts.ScriptStore.RunsAlwaysKept} ended runs in a team and a run still going are never pruned.",
                Where: "ended_at IS NOT NULL AND status <> 'running' AND id NOT IN (SELECT k.id FROM script_runs k WHERE k.use_id = script_runs.use_id AND k.status <> 'running' " +
                       $"ORDER BY k.id DESC LIMIT {Scripts.ScriptStore.RunsAlwaysKept})")),

        new("scriptdesign", "Script chats and proposals", "Work history",
            "Each script's chat with the agent that writes its code (the person's messages and the agent's account of each turn), and the scripts Managers proposed for their teams with the person's answer.",
            ScriptDesignFrom, "t.rid", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", "t.team", Filter: true),
                new("script", "Script", "t.script", Filter: true),
                new("kind", "Kind", "t.kind", Filter: true),
                new("by", "From", "t.by", Filter: true),
                new("text", "Text", "t.text"),
                new("state", "State", "t.state", Filter: true),
            ],
            "t.team = @team", null,
            // The script's chat keeps its newest message from each side (the designer continues from them) and a turn that
            // Undo can still take back. A proposal goes by when it was answered; one waiting, one the person said never to
            // suggest again (the Manager is told so), and the newest of each name in a team are never pruned.
            new("script_code_messages", "at", 365,
                "the chat turns of scripts from before the cutoff and the Managers' answered proposals from before it. Each script's newest message from the person and from the agent, a turn Undo can still take back, a proposal waiting or answered Never, and the newest proposal of each name are never pruned.",
                Where: "undo IS NOT 'ready' AND id NOT IN (SELECT max(k.id) FROM script_code_messages k WHERE k.script_id = script_code_messages.script_id GROUP BY k.role)",
                Also:
                [
                    new("script_proposals", "COALESCE(answered_at, created_at)", null, "",
                        Where: "state NOT IN ('open', 'never') AND id <> (SELECT max(k.id) FROM script_proposals k WHERE k.team_id = script_proposals.team_id AND k.name = script_proposals.name COLLATE NOCASE)"),
                ])),

        new("transcripts", "Transcripts", "Agent output",
            "Each run's full terminal output, kept as a file only you can read.",
            "transcripts t", "t.run_id", "t.started_at",
            [
                new("at", "Started", "t.started_at", "time"),
                new("ended", "Ended", "t.ended_at", "time"),
                new("team", "Team", TeamOf("t.member"), Filter: true),
                new("member", "Member", NameOf("t.member")),
                new("run", "Run", "t.run_id", "number"),
                new("bytes", "Bytes", "t.bytes", "number"),
                new("path", "File", "t.path"),
            ],
            IsTeamOf("t.member"), "t.member = @member",
            new("transcripts", "ended_at", 30, "the full terminal output of those runs: their files are deleted. The runs' records, messages and usage stay.", Where: "ended_at IS NOT NULL", FileColumn: "path")),

        new("messages", "Team messages", "Work history",
            "The teams' messages: instructions, hand-backs, questions, progress and deliverable events.",
            "messages t", "t.seq", "t.occurred_at",
            [
                new("at", "Time", "t.occurred_at", "time"),
                new("type", "Type", "CASE WHEN t.type LIKE 'agent.instruction.%' THEN 'agent.instruction' ELSE t.type END", Filter: true),
                new("from", "From", "t.source", Filter: true),
                new("to", "To", "CASE WHEN t.type LIKE 'agent.instruction.%' THEN substr(t.type, 19) END"),
                new("payload", "Content", "substr(t.payload, 1, 2000)"),
                new("via", "Via", "t.via", Filter: true),
            ],
            $"({IsTeamOf("t.source")} OR substr(t.type, 1, 18 + length(@team) + 1) = 'agent.instruction.' || @team || '/' OR json_extract(t.payload, '$.team') = @team)",
            "(t.source = @member OR t.type = 'agent.instruction.' || @member)",
            // A deliverable goes whole or not at all, by the one decision MessagesPrepare takes: its messages, the runs and wakes
            // they caused (first: a run points at its message; a run's run_items go with it by ON DELETE CASCADE), and its own rows (the deliverables list's row, its teams, expiry,
            // goal, pull requests and time accounting lines).
            new("messages", "occurred_at", 365,
                "the messages of deliverables that ended before the cutoff, and of app events from before it: the deliverable leaves the Deliverables page, the team page and its goal, and the Monitor's history starts after it. A deliverable still open, one with a question not answered, anything a member or the board has not read yet, and each member's newest report are never pruned.",
                Where: PrunedDeliverable("correlation_id"),
                Prepare: MessagesPrepare,
                Before:
                [
                    new("runs", "started_at", null, "", Where: $"causation_seq IN (SELECT m.seq FROM messages m WHERE {PrunedDeliverable("m.correlation_id")})"),
                    new("wakes", "created_at", null, "", Where: $"causation_seq IN (SELECT m.seq FROM messages m WHERE {PrunedDeliverable("m.correlation_id")})"),
                ],
                Also:
                [
                    new("deliverable_expiry", HeadTime("deliverable_expiry.deliverable"), null, "", Where: PrunedDeliverable("deliverable")),
                    new("deliverable_goals", HeadTime("deliverable_goals.deliverable"), null, "", Where: PrunedDeliverable("deliverable")),
                    new("person_needs", HeadTime("person_needs.deliverable"), null, "", Where: PrunedDeliverable("deliverable")),
                    new("deliverable_pull_requests", HeadTime("deliverable_pull_requests.deliverable"), null, "", Where: PrunedDeliverable("deliverable")),
                    new("board_timeline", HeadTime("board_timeline.deliverable"), null, "", Where: "card_id IS NULL AND " + PrunedDeliverable("deliverable")),
                    new("deliverable_teams", HeadTime("deliverable_teams.deliverable"), null, "", Where: PrunedDeliverable("deliverable"), Key: "deliverable"),
                    new("deliverable_heads", "last_at", null, "", Where: PrunedDeliverable("id")),
                ])),

        new("code", "Code events", "Work history",
            "What reached each team's repository, as the Monitor shows it: a member's new commits, merges into the team branch, the team branch landing on the base branch, pushes, and the commits of a branch the person deleted.",
            "code_events t", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", TeamNow("t"), Filter: true),
                new("member", "Member", "t.member"),
                new("kind", "Event", "t.kind", Filter: true),
                new("branch", "Branch", "t.branch"),
                new("commit", "Commit", "substr(t.sha, 1, 12)"),
                new("message", "Message", "t.message"),
                new("deliverable", "Deliverable", "t.deliverable_id", "number"),
            ],
            TeamIs("t"), TeamIs("t") + " AND t.member = @name",
            // An event goes by when the app recorded it: a commit's own time can be much older than its arrival.
            new("code_events", "recorded_at", 365,
                "the code events recorded before the cutoff: the Monitor's code feed starts after it, and a commit's page no longer says which member made it or which deleted branch it was on.")),

        new("concierge", "Concierge chats", "Work history",
            "The person's chats with the Concierge: what the person asked, the Concierge's answers and the updates it posted about the teams.",
            "concierge_messages t JOIN concierge_conversations c ON c.id = t.conversation_id LEFT JOIN teams tm ON tm.id = c.team_id", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("chat", "Chat", "c.title"),
                new("team", "Team", "tm.name", Filter: true),
                new("role", "From", "t.role", Filter: true),
                new("text", "Text", "substr(t.text, 1, 2000)"),
                new("state", "Ended", "t.state", Filter: true),
            ],
            "tm.name = @team", null,
            // A chat goes whole, by the one decision ConciergePrepare takes, with its folder. A watch that ended goes by when it
            // ended, whichever chat it is in; an active watch is never touched. A plan goes the same way, with its steps.
            new("concierge_messages", "at", 365,
                "the chats with no activity since the cutoff: their messages, their ended watches and plans and their folder, with the images saved in it. The newest chat, and a chat with a watch or a plan still active, are never pruned. Ended watches and plans from before the cutoff go from every chat.",
                Where: "conversation_id IN (SELECT id FROM temp.pruned_conversations)",
                Prepare: ConciergePrepare,
                Also:
                [
                    new("concierge_watches", "COALESCE(ended_at, created_at)", null, "", Where: "state <> 'active'"),
                    new("concierge_plans", "COALESCE(ended_at, created_at)", null, "", Where: "state <> 'active'"),
                    new("concierge_conversations", "updated_at", null, "", Where: "id IN (SELECT id FROM temp.pruned_conversations)",
                        FolderColumn: ConciergeFolder),
                ])),

        new("board", "Board history", "Work history",
            "What happened to each card on the board: who moved it, comments, and what the team said about it.",
            "board_trail t JOIN board_cards c ON c.id = t.card_id", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", TeamNow("c"), Filter: true),
                new("card", "Card", "c.title"),
                new("source", "By", "t.source", Filter: true),
                new("kind", "Event", "t.kind", Filter: true),
                new("text", "Text", "t.text"),
            ],
            TeamIs("c"), TeamIs("c") + " AND t.source = @name",
            // Only a card in Done loses old lines; a card on the board keeps all of its history. A card whose timeline is still to
            // be filled in from its lines (TimelineRebuild) keeps them. A card in Done, cleared or not, with nothing newer than
            // the cutoff and nothing that still needs it (DoneCardGoes) goes whole: its lines, its timeline, its retries and
            // its hosts with it.
            new("board_trail", "at", 365,
                "the history of cards in Done before the cutoff: who moved them, the comments and what the team said. A card in Done (cleared or not) that has not changed since the cutoff goes from the board's data, with its time accounting, retries and hosts, so its deliverable's time and its backlog item's card count leave it out; a card of a deliverable still open, of one a goal or a backlog item in the list points to, stays. A card in Done also loses its time accounting before the cutoff, so its time and its deliverable's count only what is newer. A card on the board keeps all of its history. Backlog items archived before the cutoff are deleted, with the record of their dispatches.",
                Where: "card_id IN (SELECT id FROM board_cards WHERE lane = 'done' AND timeline_rebuild = 0)",
                Also:
                [
                    // A card in Done loses its old time accounting lines too, all but its newest state line (what it is in now,
                    // which the next change of state is compared with); a Scheduled span still running stays.
                    new("board_timeline", "COALESCE(until, at)", null, "", Where: DoneCardOldLine),
                    // A card that goes: every row keyed by its id, then the card (retries and hosts would also go by their
                    // ON DELETE CASCADE; named here so the preview counts them).
                    new("board_timeline", CardTime("board_timeline"), null, "", Where: $"card_id IN (SELECT id FROM board_cards WHERE {DoneCardGoes})"),
                    new("board_card_retries", CardTime("board_card_retries"), null, "", Where: $"card_id IN (SELECT id FROM board_cards WHERE {DoneCardGoes})"),
                    new("board_card_hosts", CardTime("board_card_hosts"), null, "", Where: $"card_id IN (SELECT id FROM board_cards WHERE {DoneCardGoes})"),
                    new("board_cards", "updated_at", null, "", Where: DoneCardGoes),
                    // The backlog's archive: an item archived before the cutoff goes with the record of its dispatches.
                    new("backlog_items", "archived_at", null, "", Where: "archived_at IS NOT NULL"),
                ])),
    ];

    /// <summary>How many deliverables one prune of Team messages takes at most, oldest first: its transaction holds the
    /// database's write lock, which the bus waits for, so a long history goes over several daily sweeps.</summary>
    public const int MessagesPruneDeliverables = 500;

    /// <summary>The column holds a deliverable that this prune of Team messages deletes (temp.pruned_deliverables).</summary>
    private static string PrunedDeliverable(string column) => $"{column} IN (SELECT id FROM temp.pruned_deliverables)";

    /// <summary>A row's prune time: its deliverable's newest message (deliverable_heads.last_at).</summary>
    private static string HeadTime(string column) => $"(SELECT h.last_at FROM deliverable_heads h WHERE h.id = {column})";

    /// <summary>The kinds of message a member's card shows the newest of (BusStore.LatestReports and LastStatusReport).</summary>
    private const string ReportTypes =
        $"'{Bus.MessageTypes.Progress}', '{Bus.MessageTypes.Blocked}', '{Bus.MessageTypes.NeedsDecision}', '{Bus.MessageTypes.Completed}', " +
        $"'{Bus.MessageTypes.Handback}', '{Bus.MessageTypes.Failed}', '{Bus.MessageTypes.DeliverableCompleted}'";

    /// <summary>
    /// Decides once which deliverables a prune of Team messages deletes (a deliverable is the messages of one correlation,
    /// with its row in deliverable_heads, 0072), into temp.pruned_deliverables. A deliverable goes only when all of these hold:
    /// <list type="bullet">
    /// <item>its newest message is before the cutoff;</item>
    /// <item>it has ended (its newest end is newer than its newest instruction), or it is an app event and never a deliverable:
    /// no instruction, no message from a member and no team;</item>
    /// <item>every subscriber's cursor, the board's projector and every active Concierge watch have read past its newest
    /// message, and no subscription lacks a cursor (one without reads from the start);</item>
    /// <item>none of its messages waits for delivery, and no wake of it is still to fire;</item>
    /// <item>it has no question not answered (DecisionAnswers.UnansweredSql, the rule BusStore.OpenDecisions uses: answered
    /// only by a reply to it, or a later reply to another question of the same asker in the deliverable; a nudge or any
    /// other later tell in the person's name answers nothing) and no script's open decision;</item>
    /// <item>no run of it is going, started or ended after the cutoff, or is a member's newest run (the member card shows it);</item>
    /// <item>no ask of it waits for an answer, no card of it is on the board out of Done, no backlog item in the list was
    /// dispatched to it, no script run going waits on it, and no active Concierge watch is about it;</item>
    /// <item>it holds no member's newest report (the member card's status line);</item>
    /// <item>no message of another deliverable points at one of its messages.</item>
    /// </list>
    /// </summary>
    private static string MessagesPrepare =>
        $"""
        DROP TABLE IF EXISTS temp.pruned_deliverables;
        CREATE TEMP TABLE pruned_deliverables (id INTEGER PRIMARY KEY);
        INSERT INTO temp.pruned_deliverables (id)
        SELECT h.id FROM deliverable_heads h
        WHERE h.last_at < @cutoff
          AND ((h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end))
               OR (h.last_instr IS NULL AND h.first_member IS NULL AND NOT EXISTS (SELECT 1 FROM deliverable_teams t WHERE t.deliverable = h.id)))
          AND h.max_seq < coalesce((SELECT min(position) FROM cursors), h.max_seq + 1)
          AND NOT EXISTS (SELECT 1 FROM subscriptions s WHERE NOT EXISTS (SELECT 1 FROM cursors c WHERE c.subscriber = s.subscriber))
          AND h.max_seq < (SELECT seq FROM board_cursor WHERE id = 1)
          AND h.max_seq < coalesce((SELECT min(since_seq) FROM concierge_watches WHERE state = 'active'), h.max_seq + 1)
          AND NOT EXISTS (SELECT 1 FROM concierge_watches w WHERE w.state = 'active' AND w.deliverable = h.id)
          AND h.max_seq < coalesce((SELECT min(since_seq) FROM concierge_plans WHERE state = 'active'), h.max_seq + 1)
          AND NOT EXISTS (SELECT 1 FROM concierge_plans p LEFT JOIN concierge_plan_steps s ON s.plan_id = p.id WHERE p.state = 'active' AND h.id IN (p.deliverable, s.deliverable))
          AND NOT EXISTS (SELECT 1 FROM pending_deliveries p JOIN messages m ON m.seq = p.seq WHERE m.correlation_id = h.id)
          AND NOT EXISTS (SELECT 1 FROM wakes w JOIN messages m ON m.seq = w.causation_seq WHERE w.fired_seq IS NULL AND m.correlation_id = h.id)
          AND NOT EXISTS (SELECT 1 FROM messages q WHERE q.correlation_id = h.id AND q.type = '{Bus.MessageTypes.NeedsDecision}'
                AND {Bus.DecisionAnswers.UnansweredSql("q")})
          AND NOT EXISTS (SELECT 1 FROM script_uses u JOIN messages m ON m.seq = u.failure_decision_seq WHERE m.correlation_id = h.id)
          AND NOT EXISTS (SELECT 1 FROM runs r JOIN messages m ON m.seq = r.causation_seq WHERE m.correlation_id = h.id
                AND (r.state = 'running' OR r.started_at >= @cutoff OR coalesce(r.ended_at, '') >= @cutoff
                     OR r.id IN (SELECT max(id) FROM runs GROUP BY member_id)))
          AND NOT EXISTS (SELECT 1 FROM integration_asks a WHERE a.deliverable = h.id AND a.state = 'pending')
          AND NOT EXISTS (SELECT 1 FROM network_asks a WHERE a.deliverable = h.id AND a.state = 'pending')
          AND NOT EXISTS (SELECT 1 FROM tool_asks a WHERE a.deliverable = h.id AND a.state IN ('pending', 'installing'))
          AND NOT EXISTS (SELECT 1 FROM folder_asks a WHERE a.deliverable = h.id AND a.state = 'pending')
          AND NOT EXISTS (SELECT 1 FROM board_cards c WHERE c.deliverable = h.id AND c.lane <> 'done')
          AND NOT EXISTS (SELECT 1 FROM backlog_items i WHERE i.dispatched_deliverable = h.id AND i.archived_at IS NULL)
          AND NOT EXISTS (SELECT 1 FROM backlog_dispatches d JOIN backlog_items i ON i.id = d.item_id WHERE d.deliverable = h.id AND i.archived_at IS NULL)
          AND NOT EXISTS (SELECT 1 FROM script_tells st JOIN script_runs sr ON sr.id = st.run_id WHERE st.deliverable = h.id AND (sr.ended_at IS NULL OR sr.status = 'running'))
          AND h.id NOT IN (SELECT m.correlation_id FROM messages m WHERE m.seq IN (SELECT max(seq) FROM messages WHERE type IN ({ReportTypes}) GROUP BY source))
          AND NOT EXISTS (SELECT 1 FROM messages m JOIN messages k ON k.causation_seq = m.seq WHERE m.correlation_id = h.id AND k.correlation_id <> h.id)
        ORDER BY h.id LIMIT {MessagesPruneDeliverables};
        """;

    /// <summary>A time accounting line (board_timeline, 0047) of a card in Done that pruning deletes: any but the card's newest
    /// state line other than Scheduled (BoardStore.RecordState reads it), of a card whose timeline is filled in.</summary>
    private const string DoneCardOldLine =
        "card_id IN (SELECT id FROM board_cards WHERE lane = 'done' AND timeline_rebuild = 0) " +
        "AND id <> (SELECT k.id FROM board_timeline k WHERE k.card_id = board_timeline.card_id AND k.kind = 'state' " +
        $"AND k.category <> '{Board.TimeCategories.Scheduled}' ORDER BY k.at DESC, k.id DESC LIMIT 1)";

    /// <summary>A chat's newest activity: its own last update, its newest message, and its watches' start and end.</summary>
    private const string ChatActivity =
        "max(c.updated_at, COALESCE((SELECT max(m.at) FROM concierge_messages m WHERE m.conversation_id = c.id), ''), " +
        "COALESCE((SELECT max(COALESCE(w.ended_at, w.created_at)) FROM concierge_watches w WHERE w.conversation_id = c.id), ''))";

    /// <summary>
    /// Decides once which Concierge chats a prune deletes (0012), into temp.pruned_conversations: a chat whose newest
    /// activity is before the cutoff, that is not the newest chat (the one the window opens first), and that has no watch
    /// still active.
    /// </summary>
    private const string ConciergePrepare =
        $"""
        DROP TABLE IF EXISTS temp.pruned_conversations;
        CREATE TEMP TABLE pruned_conversations (id TEXT PRIMARY KEY);
        INSERT INTO temp.pruned_conversations (id)
        SELECT c.id FROM concierge_conversations c
        WHERE {ChatActivity} < @cutoff
          AND c.id <> (SELECT n.id FROM concierge_conversations n ORDER BY n.updated_at DESC, n.rowid DESC LIMIT 1)
          AND NOT EXISTS (SELECT 1 FROM concierge_watches w WHERE w.conversation_id = c.id AND w.state = 'active')
          AND NOT EXISTS (SELECT 1 FROM concierge_plans p WHERE p.conversation_id = c.id AND p.state = 'active');
        """;

    /// <summary>
    /// A pruned chat's folder (ConciergeService: team "_concierge", member "c-" and the first 12 characters of its id), relative
    /// to the app's root; NULL while a chat that stays has the same folder.
    /// </summary>
    private const string ConciergeFolder =
        "CASE WHEN EXISTS (SELECT 1 FROM concierge_conversations o WHERE substr(o.id, 1, 12) = substr(concierge_conversations.id, 1, 12) " +
        "AND o.id NOT IN (SELECT id FROM temp.pruned_conversations)) THEN NULL " +
        "ELSE 'teams/" + Concierge.ConciergeService.Team + "/members/c-' || substr(concierge_conversations.id, 1, 12) END";

    /// <summary>
    /// A board card that pruning deletes, with every row keyed by its id (board_trail, board_timeline, board_card_retries,
    /// board_card_hosts): in Done, cleared from it (0037) before the cutoff or not cleared at all, with no trail line from the
    /// cutoff on (its time column is updated_at, so it also has not changed since). Its deliverable, when it has one, must
    /// have ended (deliverable_heads, the rule of the Team messages prune) or be gone, and no goal (deliverable_goals) and no
    /// backlog item still in the list (its latest dispatch or any in backlog_dispatches) may point to it: those keep only the
    /// deliverable's id and read its cards live, so the card stays while they do.
    /// </summary>
    private const string DoneCardGoes =
        "lane = 'done' AND (cleared_at IS NULL OR cleared_at < @cutoff) " +
        "AND NOT EXISTS (SELECT 1 FROM board_trail t WHERE t.card_id = board_cards.id AND t.at >= @cutoff) " +
        "AND (deliverable IS NULL OR (" +
        "NOT EXISTS (SELECT 1 FROM deliverable_heads h WHERE h.id = board_cards.deliverable " +
        "AND NOT (h.last_end IS NOT NULL AND (h.last_instr IS NULL OR h.last_instr < h.last_end))) " +
        "AND NOT EXISTS (SELECT 1 FROM deliverable_goals g WHERE g.deliverable = board_cards.deliverable) " +
        "AND NOT EXISTS (SELECT 1 FROM backlog_items i WHERE i.dispatched_deliverable = board_cards.deliverable AND i.archived_at IS NULL) " +
        "AND NOT EXISTS (SELECT 1 FROM backlog_dispatches d JOIN backlog_items i ON i.id = d.item_id " +
        "WHERE d.deliverable = board_cards.deliverable AND i.archived_at IS NULL)))";

    /// <summary>The prune time of a row keyed by a card: its card's last change.</summary>
    private static string CardTime(string table) => $"(SELECT c.updated_at FROM board_cards c WHERE c.id = {table}.card_id)";

    /// <summary>The prune time of an ask: when it was answered, or when it was raised if no answer time was kept.</summary>
    private const string AnsweredAt = "COALESCE(decided_at, at)";

    /// <summary>
    /// A host tool ask (tool_asks, 0040) that pruning may delete: installed, or Not now (dismissed) longer than 24 hours
    /// ago. Never one pending or installing. A Not now inside its 24 hours is kept, whichever catalog name it is under:
    /// the hold is read per team over every name of the package (ToolAsks.SamePackage), so keeping each such row keeps it.
    /// </summary>
    private const string ToolAskGoes = "state IN ('installed', 'dismissed') AND NOT (state = 'dismissed' AND " + AnsweredAt + " >= @quietSince)";

    /// <summary>How long a network denial and a tool's Not now keep the agent from asking again: pruning keeps those
    /// answers this long, whatever the cutoff (@quietSince is now less this).</summary>
    public static TimeSpan AnswerQuiet =>
        Integrations.NetworkAskService.DenyQuiet > Integrations.ToolAskService.NotNowQuiet ? Integrations.NetworkAskService.DenyQuiet : Integrations.ToolAskService.NotNowQuiet;

    public static LogSource? Find(string id) => All.FirstOrDefault(s => s.Id == id);

    /// <summary>The Script chats and proposals log: each script's code chat (script_code_messages, 0067), and the Managers'
    /// proposals of scripts (script_proposals) with their team.</summary>
    private const string ScriptDesignFrom = """
        (
          SELECT 'm' || m.id AS rid, m.at, NULL AS team, s.name AS script, 'chat' AS kind, m.role AS by, substr(m.text, 1, 2000) AS text, m.state
            FROM script_code_messages m JOIN scripts s ON s.id = m.script_id
          UNION ALL
          SELECT 'p' || p.id, p.created_at, tm.name, p.name, 'proposal', p.proposed_by, p.does, p.state
            FROM script_proposals p JOIN teams tm ON tm.id = p.team_id
        ) t
        """;

    /// <summary>
    /// The Approvals log: the asked tool calls (integration_asks), the network asks (network_asks, 0039: the host, the
    /// agent's reason or what was refused, how often; allowed for whom - agent, team or everywhere - or denied, by whom and how),
    /// the host tool asks' events (tool_ask_events) and the folder asks (folder_asks, 0053: the access and folder asked for, why,
    /// and the answer).
    /// </summary>
    private const string ApprovalsFrom = """
        (
          SELECT 'a' || a.id AS rid, a.at, a.team_id, a.member, a.integration, a.args, a.state, a.decided_by, a.decided_at
            FROM integration_asks a
          UNION ALL
          SELECT 'n' || n.id, n.at, n.team_id, n.member, 'network',
                 n.host || COALESCE(': ' || n.reason, ' (refused ' || n.method || COALESCE(' ' || n.path_sample, '') || ')', '') || ' (' || n.count || 'x)',
                 CASE WHEN n.state = 'allowed' THEN 'allowed for ' || COALESCE(n.scope, '?') ELSE n.state END,
                 NULLIF(trim(COALESCE(n.decided_by, '') || COALESCE(' via ' || n.decided_via, '')), ''), n.decided_at
            FROM network_asks n
          UNION ALL
          SELECT 'e' || e.id, e.at, ta.team_id, ta.member, 'host tool',
                 ta.tool || COALESCE(': ' || e.detail, ''), e.kind,
                 NULLIF(trim(COALESCE(e.by_user, '') || COALESCE(' via ' || e.via, '')), ''),
                 CASE WHEN e.kind IN ('asked', 'asked again') THEN NULL ELSE e.at END
            FROM tool_ask_events e JOIN tool_asks ta ON ta.id = e.ask_id
          UNION ALL
          SELECT 'f' || f.id, f.at, f.team_id, f.member, 'folder', f.access || ' ' || f.path || ': ' || f.reason,
                 CASE WHEN f.state = 'approved' THEN 'approved ' || COALESCE(f.granted_access, '') ELSE f.state END,
                 NULLIF(trim(COALESCE(f.decided_by, '') || COALESCE(' via ' || f.decided_via, '')), ''), f.decided_at
            FROM folder_asks f
        ) t LEFT JOIN teams tm ON tm.id = t.team_id
        """;

    /// <summary>
    /// The combined view: one row per thing that happened to or by a member, with its member as "Team/Name", and every
    /// audit entry: about a member when its target names one (memberId=…, member=Team/Name, or team=… member=…),
    /// else about a team as "Team/&lt;Team&gt;" (teamId=…, team=…, or the name= of teams.create), else about the app as
    /// "/app" (<see cref="Provenance.AuditLog.WhoOf"/>). An id whose name is lost leaves the member null.
    /// A run's row is dated by its end once it has ended (what it says, "run failed", happened then), by its start while it
    /// runs: so a run that started hours ago and failed just now is in the last hour (org.summary problems) and is new to an
    /// open logs.tail.
    /// A run's and a tool call's member name their team by the team's id (its name now), so a renamed team still finds them.
    /// </summary>
    private const string ActivityFrom = """
        (
          SELECT COALESCE(r.ended_at, r.started_at) AS at, 'Runs' AS source,
                 coalesce((SELECT tn.name FROM teams tn WHERE tn.id = r.team_id), r.team) || '/' || r.member AS member, 'run ' || COALESCE(r.end_class, 'running') AS event,
                 trim(COALESCE(r.cli, '') || ' ' || COALESCE(r.model, '') || ' ' || COALESCE(r.kind, '') || COALESCE(' exit ' || r.exit_code, '')
                      || COALESCE(' ' || r.reason, '')) AS details,
                 'r' || r.id AS rid
            FROM run_records r
          UNION ALL
          SELECT g.at, 'Network', g.member, g.kind, trim(COALESCE(g.method, '') || ' ' || COALESCE(g.target, g.vhost, '') || COALESCE(' ' || g.status, '') || COALESCE(' ' || g.detail, '') || CASE WHEN g.count > 1 THEN ' (' || g.count || 'x)' ELSE '' END), 'g' || g.id
            FROM gateway_events g
          UNION ALL
          SELECT c.at, 'Tool calls',
                 CASE WHEN c.team_id IS NULL THEN c.member
                      ELSE coalesce((SELECT tn.name FROM teams tn WHERE tn.id = c.team_id), c.team) || '/' || substr(c.member, instr(c.member, '/') + 1) END,
                 c.integration || ' ' || COALESCE(c.decision, ''), trim(COALESCE(c.args, '') || COALESCE(' exit ' || c.exit_code, '')), 'c' || c.id
            FROM integration_calls c
          UNION ALL
          SELECT a.at, 'Approvals', a.member, a.integration || ' ' || a.state, trim(COALESCE(a.args, '') || COALESCE(' by ' || a.decided_by, '')), 'a' || a.id
            FROM integration_asks a
          UNION ALL
          SELECT na.at, 'Approvals', na.member, 'network ' || na.state || COALESCE(' for ' || na.scope, ''),
                 trim(na.host || COALESCE(': ' || na.reason, '') || ' (' || na.count || 'x)' || COALESCE(' by ' || na.decided_by, '')), 'q' || na.id
            FROM network_asks na
          UNION ALL
          SELECT te.at, 'Approvals', tq.member, 'host tool ' || tq.tool || ' ' || te.kind,
                 trim(COALESCE(te.detail, '') || COALESCE(' by ' || te.by_user, '')), 'w' || te.id
            FROM tool_ask_events te JOIN tool_asks tq ON tq.id = te.ask_id
          UNION ALL
          SELECT u.at, 'Model usage', u.member, COALESCE(u.model, 'model request'),
                 'input ' || COALESCE(u.input_tokens, 0) || ', output ' || COALESCE(u.output_tokens, 0) || ', cache ' || (COALESCE(u.cache_read_tokens, 0) + COALESCE(u.cache_write_tokens, 0)), 'u' || u.id
            FROM usage_events u
          UNION ALL
          SELECT m.occurred_at, 'Messages', m.source, m.type, substr(m.payload, 1, 1000), 'm' || m.seq
            FROM messages m WHERE m.source LIKE '%/%' AND m.type NOT LIKE 'agent.instruction.%'
          UNION ALL
          SELECT m.occurred_at, 'Messages', m.source, 'instruction to ' || substr(m.type, 19), substr(m.payload, 1, 1000), 'm' || m.seq
            FROM messages m WHERE m.source LIKE '%/%' AND m.type LIKE 'agent.instruction.%'
          UNION ALL
          SELECT m.occurred_at, 'Messages', substr(m.type, 19), 'instruction from ' || m.source, substr(m.payload, 1, 1000), 'n' || m.seq
            FROM messages m WHERE m.type LIKE 'agent.instruction.%'
          UNION ALL
          SELECT t.started_at, 'Transcripts', t.member, 'transcript', 'run ' || t.run_id || ', ' || COALESCE(t.bytes, 0) || ' bytes', 't' || t.run_id
            FROM transcripts t
          UNION ALL
          SELECT ac.at, 'Agent changes', CASE WHEN ac.subject LIKE 'member:%' THEN substr(ac.subject, 8) ELSE substr(ac.subject, 9) || '/Manager' END, ac.kind,
                 trim(COALESCE(ac.from_agent, '') || ' ' || COALESCE(ac.from_model, '') || ' -> ' || COALESCE(ac.to_agent, '') || ' ' || COALESCE(ac.to_model, '') || COALESCE(' by ' || ac.actor_user, '')), 'h' || ac.id
            FROM agent_changes ac WHERE ac.subject LIKE 'member:%' OR ac.subject LIKE 'manager:%'
          UNION ALL
          SELECT x.at, 'Audit', yawble_audit_who(x.target, x.method, tt.name || '/' || mm.name, tx.name), x.method,
                 trim(COALESCE(x.via, '') || ' ' || COALESCE(x.user_name, '') || ' ' || COALESCE(x.target, '') || ': ' || x.outcome), 'x' || x.id
            FROM (
              SELECT au.id, au.at, au.via, au.user_name, au.method, au.target, au.outcome,
                     CASE WHEN instr(' ' || au.target, ' memberId=') > 0 THEN CAST(substr(' ' || au.target, instr(' ' || au.target, ' memberId=') + 10) AS INTEGER) END AS mid,
                     CASE WHEN instr(' ' || au.target, ' teamId=') > 0 THEN CAST(substr(' ' || au.target, instr(' ' || au.target, ' teamId=') + 8) AS INTEGER) END AS tid
                FROM audit_log au
            ) x
            LEFT JOIN members mm ON mm.id = x.mid
            LEFT JOIN teams tt ON tt.id = mm.team_id
            LEFT JOIN teams tx ON tx.id = x.tid
        ) t
        """;

    /// <summary>
    /// The SQL functions <see cref="ActivityFrom"/> calls, added to each connection that reads it:
    /// yawble_audit_who(target, method, joined member, joined team), <see cref="Provenance.AuditLog.WhoOf"/>; and
    /// yawble_log_level(source, event, details), <see cref="LogLevels.OfActivity"/>.
    /// </summary>
    public static void AddFunctions(Microsoft.Data.Sqlite.SqliteConnection c)
    {
        c.CreateFunction<string?, string?, string?, string?, string?>("yawble_audit_who",
            (target, method, member, team) => Provenance.AuditLog.WhoOf(target, method, member, team), isDeterministic: true);
        c.CreateFunction<string?, string?, string?, string>("yawble_log_level",
            (source, ev, details) => LogLevels.OfActivity(source, ev, details), isDeterministic: true);
    }
}
