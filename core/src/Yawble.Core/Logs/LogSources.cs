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
/// only and made again exactly as they were in the same transaction.
/// </summary>
public sealed record LogPrune(string Table, string TimeColumn, int? DefaultDays, string Loss, string? Where = null, string? FileColumn = null,
    IReadOnlyList<LogPrune>? Also = null, IReadOnlyList<LogPrune>? Before = null, string? Prepare = null, string Key = "rowid",
    IReadOnlyList<string>? Lift = null)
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
                new("team", "Team", "t.team", Filter: true),
                new("member", "Member", "t.member"),
                new("cli", "CLI", "t.cli", Filter: true),
                new("model", "Model", "t.model", Filter: true),
                new("kind", "Kind", "t.kind", Filter: true),
                new("end", "Ended", "t.end_class", Filter: true),
                new("exit", "Exit", "t.exit_code", "number"),
                new("duration", "Seconds", "ROUND(t.duration_ms / 1000.0, 1)", "number"),
                new("reason", "Reason", "t.reason"),
            ],
            "t.team = @team", "t.team = @team AND t.member = @name",
            new("run_records", "started_at", 365, "how each run before the cutoff ended. The agent's last run and the Settings > Agents run history lose those runs.")),

        new("tools", "Tool calls", "Accountability",
            "Each tool call an agent or a script made through an integration: the program, its action and arguments (the argument names and only the values that are not message content; a phone number to its last 4 digits), the rule that decided, how it ended (a program's exit code, a web API's HTTP status), how long it took, how much it returned, how it was made and in which deliverable. A script's routine mailbox list calls are one row per member per hour, unless one failed.",
            "integration_calls t", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", "t.team", Filter: true),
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
            "t.team = @team", "t.member = @member",
            new("integration_calls", "at", 365, "the record of which tool calls agents made and which rule allowed or refused each.")),

        new("approvals", "Approvals", "Accountability",
            "Tool calls that asked first, and hosts agents were refused (network): what was asked, why, and who approved or declined it, and for whom a host was allowed.",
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
            new("integration_asks", AnsweredAt, 365, "who approved or declined those requests, who allowed or denied which host, and which developer tools agents asked for and what the person did. Requests still waiting for an answer, a tool still installing, and a host denial or a tool's Not now from the last 24 hours are never pruned.", Where: "state <> 'pending'",
                Also:
                [
                    new("network_asks", AnsweredAt, null, "", Where: "state <> 'pending' AND NOT (state = 'denied' AND " + AnsweredAt + " >= @quietSince)"),
                    new("tool_ask_events", "(SELECT COALESCE(q.decided_at, q.at) FROM tool_asks q WHERE q.id = tool_ask_events.ask_id)", null, "",
                        Where: $"ask_id IN (SELECT id FROM tool_asks WHERE {ToolAskGoes})"),
                    new("tool_asks", AnsweredAt, null, "", Where: ToolAskGoes),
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
            new("transcripts", "started_at", 30, "the full terminal output of those runs: their files are deleted. The runs' records, messages and usage stay.", Where: "ended_at IS NOT NULL", FileColumn: "path")),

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
            null, "the team pages, deliverables and the Monitor's replay are built from them"),

        new("board", "Board history", "Work history",
            "What happened to each card on the board: who moved it, comments, and what the team said about it.",
            "board_trail t JOIN board_cards c ON c.id = t.card_id", "t.id", "t.at",
            [
                new("at", "Time", "t.at", "time"),
                new("team", "Team", "c.team", Filter: true),
                new("card", "Card", "c.title"),
                new("source", "By", "t.source", Filter: true),
                new("kind", "Event", "t.kind", Filter: true),
                new("text", "Text", "t.text"),
            ],
            "c.team = @team", "c.team = @team AND t.source = @name",
            // Only a card in Done loses old lines; a card on the board keeps all of its history. A card whose timeline is still to
            // be filled in from its lines (TimelineRebuild) keeps them. A card cleared from Done whose newest line is older than
            // the cutoff goes whole: its lines and its timeline with it.
            new("board_trail", "at", 365,
                "the history of cards in Done before the cutoff: who moved them, the comments and what the team said. A card cleared from Done with nothing newer goes from the board's data, with its time accounting, so its deliverable's time and its backlog item's card count leave it out. A card on the board keeps all of its history. Backlog items archived before the cutoff are deleted, with the record of their dispatches.",
                Where: "card_id IN (SELECT id FROM board_cards WHERE lane = 'done' AND timeline_rebuild = 0)",
                Also:
                [
                    new("board_timeline", "(SELECT c.updated_at FROM board_cards c WHERE c.id = board_timeline.card_id)", null, "",
                        Where: $"card_id IN (SELECT id FROM board_cards WHERE {ClearedCardGoes})"),
                    new("board_cards", "updated_at", null, "", Where: ClearedCardGoes),
                    // The backlog's archive: an item archived before the cutoff goes with the record of its dispatches.
                    new("backlog_items", "archived_at", null, "", Where: "archived_at IS NOT NULL"),
                ])),
    ];

    /// <summary>
    /// A board card that pruning deletes (with its trail and timeline): cleared from Done (0037), cleared before the cutoff,
    /// and with no trail line from the cutoff on. Its time column is updated_at, so it also has not changed since.
    /// </summary>
    private const string ClearedCardGoes =
        "lane = 'done' AND cleared_at IS NOT NULL AND cleared_at < @cutoff AND NOT EXISTS (SELECT 1 FROM board_trail t WHERE t.card_id = board_cards.id AND t.at >= @cutoff)";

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

    /// <summary>
    /// The Approvals log: the asked tool calls (integration_asks) and the network asks (network_asks, 0039: the host, the
    /// agent's reason or what was refused, how often; allowed for whom - agent, team or everywhere - or denied, by whom and how).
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
    /// </summary>
    private const string ActivityFrom = """
        (
          SELECT COALESCE(r.ended_at, r.started_at) AS at, 'Runs' AS source, r.team || '/' || r.member AS member, 'run ' || COALESCE(r.end_class, 'running') AS event,
                 trim(COALESCE(r.cli, '') || ' ' || COALESCE(r.model, '') || ' ' || COALESCE(r.kind, '') || COALESCE(' exit ' || r.exit_code, '')
                      || COALESCE(' ' || r.reason, '')) AS details,
                 'r' || r.id AS rid
            FROM run_records r
          UNION ALL
          SELECT g.at, 'Network', g.member, g.kind, trim(COALESCE(g.method, '') || ' ' || COALESCE(g.target, g.vhost, '') || COALESCE(' ' || g.status, '') || COALESCE(' ' || g.detail, '') || CASE WHEN g.count > 1 THEN ' (' || g.count || 'x)' ELSE '' END), 'g' || g.id
            FROM gateway_events g
          UNION ALL
          SELECT c.at, 'Tool calls', c.member, c.integration || ' ' || COALESCE(c.decision, ''), trim(COALESCE(c.args, '') || COALESCE(' exit ' || c.exit_code, '')), 'c' || c.id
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
