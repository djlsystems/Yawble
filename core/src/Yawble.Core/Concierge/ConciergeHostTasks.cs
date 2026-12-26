using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Yawble.Core.Ipc;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Concierge;

/// <summary>
/// The Concierge's (and the companion's) view of the programs a team may have run on this computer:
/// <c>host_task_list</c>, <c>host_task_run</c> and <c>host_task_status</c>, and for the Concierge alone
/// <c>program_request</c>, which asks the person to allow a program that is not on the team's list yet. A run by name
/// is asked for exactly as an agent asks for one (<see cref="HostTaskService.RequestAsync"/>): the person's Allow once /
/// Always allow on the request, pinned to the files (<see cref="TaskPinning"/>), on the clean base branch, with the
/// secrets from Connections; the Concierge names the entry and gives a reason and can supply nothing else.
/// The result comes back as an Update in the conversation the run was asked from (<see cref="UpdateFor"/>); a companion
/// client has no chat and checks with host_task_status.
/// </summary>
public sealed class ConciergeHostTasks(HostTaskRpc rpc)
{
    public const string ListTool = "host_task_list", RunTool = "host_task_run", StatusTool = "host_task_status", RequestTool = HostTaskRpc.RequestTool, TestRunsTool = HostTaskRpc.TestRunsTool,
        PassedRunsTool = "host_task_passed_runs";

    public static readonly IReadOnlyList<string> Names = [ListTool, RunTool, StatusTool, RequestTool, TestRunsTool, PassedRunsTool, ConciergeReleaseSetup.Tool];

    /// <summary>
    /// host_task_passed_runs: for each named program, the team's latest pass on the program's input hash at the commit (the entries
    /// YAWBLE_PASSED_RUNS holds), or a "none" entry saying why; one compact JSON array. Nothing runs.
    /// </summary>
    public async Task<string> PassedRunsAsync(long teamId, JsonObject args, CancellationToken ct)
    {
        if (args.Select(kv => kv.Key).FirstOrDefault(k => k is not ("team" or "program" or "commit")) is { } extra)
            throw new ArgumentException($"{PassedRunsTool} takes only 'team', 'program' and 'commit', not '{extra}'");
        var programs = (args["program"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "")
            .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var commit = args["commit"] is JsonValue c && c.TryGetValue<string>(out var sha) ? sha : "";
        var rows = await Service.PassedRunsAsync(teamId, programs, commit, ct);
        return rows.ToJsonString();
    }

    /// <summary>How many lines of output an Update and host_task_status show (the full log is named with them).</summary>
    public const int TailLines = 30;

    /// <summary>The requester a companion client's runs are recorded under ("_companion/&lt;client&gt;").</summary>
    public const string CompanionPrefix = "_companion/";

    public HostTaskService Service => rpc.Service;

    // ------------------------------------------------------------------ who asked

    /// <summary>
    /// Who a run asked for in this turn is recorded as (integration_asks.member, host_task_runs.requested_by): a Concierge chat as
    /// "_concierge/&lt;conversation&gt;" (so its result is posted there), a paired companion client as "_companion/&lt;client&gt;".
    /// </summary>
    public static string Requester(ConciergeTurn turn, Actor? actor) =>
        actor is { Via: Actor.External, Client: { Length: > 0 } client }
            ? CompanionPrefix + client
            : $"{ConciergeService.Team}/{(turn.ConversationId.Length > 0 ? turn.ConversationId : "unknown")}";

    /// <summary>The Concierge conversation a requester names, or null when it is not one (an agent, a companion client).</summary>
    public static string? ConversationOf(string member)
    {
        var prefix = ConciergeService.Team + "/";
        return member.StartsWith(prefix, StringComparison.Ordinal) && member.Length > prefix.Length ? member[prefix.Length..] : null;
    }

    /// <summary>True for a run a companion client asked for: nobody to wake (it checks with host_task_status).</summary>
    public static bool IsCompanion(string member) => member.StartsWith(CompanionPrefix, StringComparison.Ordinal);

    // ------------------------------------------------------------------ the tools

    public async Task<string> ListAsync(long teamId, string team, CancellationToken ct)
    {
        var store = Service.Store;
        var tasks = store.Tasks(teamId);
        if (tasks.Count == 0)
            return $"The person lets {team} run no program on this computer yet. When one is needed, ask for it with {RequestTool}: the person answers the request under the bell. Never tell them to set it up in Settings first.";
        var sb = new StringBuilder($"Programs the person lets {team} run on this computer (outside the sandbox, as the person; each run asks them unless they chose Always allow):\n");
        foreach (var t in tasks)
        {
            var d = t.Def;
            var queued = store.QueuedRunIds(t.Id);
            var runningIds = store.RunningRunIds(t.Id);
            var covered = store.ActiveRuns().Where(r => r.CoveredByRunId is not null && queued.Contains(r.RunId)).ToDictionary(r => r.RunId);
            string Shown(long id) => Service.ShownRun(t.TeamId, id);
            var waiting = queued.Where(id => !covered.ContainsKey(id)).ToList();
            var joined = covered.Values.Select(r => $"run {Shown(r.RunId)} {HostTaskService.CoverText(Shown(r.CoveredByRunId!.Value), r.CoveredRelation, r.CoveredCommit, r.CoveringCommit)}").ToList();
            var queuedText = string.Join("; ", new[] { waiting.Count > 0 ? $"queued (run {string.Join(", run ", waiting.Select(Shown))}), waiting for the run ahead to finish" : null }.Concat(joined).OfType<string>());
            var state = runningIds.Count > 0 ? $"running (run {string.Join(", run ", runningIds.Select(Shown))})"
                : queued.Count > 0 ? queuedText
                : store.PendingAsk(t.Id) is { } ask ? $"waiting for the person (request {ask.Id})" : "idle";
            var approval = await Service.ApprovalStateAsync(t, ct) switch
            {
                "always" => "always allowed",
                "always-but-changed" => "asks (it changed since the person chose Always allow)",
                _ => "asks the person each time",
            };
            sb.Append($"- {d.Name}: {d.Description ?? t.Reason ?? "(no description)"}\n");
            sb.Append($"  program: {HostTaskRpc.CommandLine(d)}; {(d.Folder is null ? $"repo {d.Repo}; folder {d.Workdir}" : $"folder {d.Folder}")}; time limit {d.TimeoutSeconds}s{(d.RunsAtOnce > 1 ? $"; up to {d.RunsAtOnce} runs at once" : "")}\n");
            if (d.Params.Count > 0) sb.Append($"  parameters (give a value for each in values): {string.Join("; ", d.Params.Select(p => p.Shown))}\n");
            sb.Append($"  check after: {d.CheckAfter ?? "(none given)"}\n");
            sb.Append($"  approval: {approval}; state: {state}");
            if (store.Runs(t.Id, 1).FirstOrDefault() is { } last)
                sb.Append($"; last run {last.Id}: {RunOutcome(last)}{(last.EndedAt is { } e ? $" ({ConciergeTime.Text(e)})" : "")}");
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Asks for a run, as an agent does: refused (said in terms of what the person must fix), already waiting, asked, or
    /// started on a standing approval. Only <c>team</c>, <c>task</c> and <c>reason</c>: the person defined the rest.
    /// </summary>
    public async Task<string> RunAsync(long teamId, string team, JsonObject args, ConciergeTurn turn, CancellationToken ct)
    {
        if (args.Select(kv => kv.Key).FirstOrDefault(k => k is not ("team" or "task" or "reason" or "values" or "runAnyway")) is { } extra)
            throw new ArgumentException(extra == "args"
                ? $"{RunTool} takes no arguments for the program: it runs an entry of the team's list exactly as the person allowed it, with a value for each of its parameters (values). For other arguments ask with {RequestTool}"
                : $"{RunTool} takes only 'team', 'task', 'reason', 'values' and 'runAnyway', not '{extra}': the program, its arguments and its environment are the ones the person allowed");
        var a = new RpcArgs(args, ArgErrors.Tool);
        var name = a.Text("task", message: $"'task' is required (see {ListTool})");
        var reason = a.Text("reason", message: "'reason' is required: one line, shown to the person");
        var requester = Requester(turn, Actor.Current);
        // The Concierge and a paired companion client ask for the person, so they may run anyway.
        var result = await Service.RequestAsync(teamId, name, reason, requester, 0, 0, ct, values: TaskParams.ParseValues(args["values"]), runAnyway: HostTaskRpc.RunAnyway(args));
        if (turn.Step is { } step) step.Program = result;
        var task = Service.Store.Task(teamId, name.Trim());
        var after = task?.Def.CheckAfter is { } check ? $" Check after: {check}." : "";
        var where = IsCompanion(requester)
            ? $"Check it with {StatusTool}."
            : "The app posts an Update in this chat when it is over (exit code, duration, the end of its output): tell the person so and end your turn; do not wait or ask again.";
        return result.Kind switch
        {
            RequestKind.Started => $"{result.Text.Replace(" You will be woken with the result.", "", StringComparison.Ordinal)} {where}{after}",
            RequestKind.Queued when result.Covered is not null => $"{result.Text.Replace(" You will be woken with the result.", "", StringComparison.Ordinal)} {where}{after}",
            RequestKind.Queued => $"{result.Text.Replace(" You will be woken when it starts and with the result.", "", StringComparison.Ordinal)} {where}{after}",
            RequestKind.Asked => $"asked: task {task?.Def.Name ?? name} of {team} waits for the person's answer (Allow once / Always allow) under the bell and in Needs you (request {result.AskId}). Nothing runs until they allow it. {where}{after}",
            RequestKind.AlreadyWaiting => $"{result.Text} {where}",
            _ => result.Text,
        };
    }

    /// <summary>
    /// <c>program_request</c>: asks the person to let a program run for a team (<see cref="HostTaskService.RequestProgramAsync"/>).
    /// It only raises the request: the person answers it on the card (Allow once, Always allow for the team, or Don't allow),
    /// so a paired companion client may ask too: nothing runs until the person allows it.
    /// </summary>
    public async Task<string> RequestAsync(long teamId, string team, JsonObject args, ConciergeTurn turn, CancellationToken ct)
    {
        var external = Actor.Current is { Via: Actor.External };
        var requester = Requester(turn, Actor.Current);
        var result = await Service.RequestProgramAsync(teamId, HostTaskRpc.ReadRequest(args, RequestTool), requester, external ? "companion" : "concierge", 0, 0, ct);
        if (turn.Step is { } step) step.Program = result;
        return HostTaskRpc.RequestAnswer(result, external
            ? $"The person answers it under the bell in the Yawble window (Allow once, Always allow for {team}, or Don't allow). Once allowed it is on {team}'s list: see it with {ListTool} and a run's result with {StatusTool}."
            : $"The app posts an Update in this chat with the answer and, when it is allowed, the result. Tell the person in one sentence that a request for {team} waits for their answer, then end your turn.");
    }

    /// <summary>test_runs: the run records of one team (<c>team</c>) or, with no team, of every team.</summary>
    public string TestRuns(JsonObject args, Func<string, long?> teamIdOf)
    {
        long? teamId = null;
        if (args["team"] is JsonValue v && v.TryGetValue<string>(out var team) && !string.IsNullOrWhiteSpace(team))
            teamId = teamIdOf(team) ?? throw new ArgumentException($"there is no team '{team}'");
        return HostTaskRpc.TestRuns(Service, teamId, args);
    }

    /// <summary>Where a run stands: its state, exit code, duration and the end of its log (live while it runs).</summary>
    public string Status(JsonObject args, Func<string, long?> teamIdOf)
    {
        var a = new RpcArgs(args, ArgErrors.Tool);
        var store = Service.Store;
        TaskRunRow? run;
        if (Long(a, "run") is { } runId)
        {
            run = store.Run(runId) ?? throw new ArgumentException($"there is no task run {runId}");
        }
        else
        {
            var team = a.OptText("team");
            var name = a.OptText("task");
            if (team is null || name is null) throw new ArgumentException("give 'run' (the run's number), or 'team' and 'task' for that task's latest run");
            var teamId = teamIdOf(team) ?? throw new ArgumentException($"there is no team '{team}'");
            var task = store.Task(teamId, name.Trim()) ?? throw new ArgumentException($"{team} has no task named '{name}' (see {ListTool})");
            if (store.PendingAsk(task.Id) is { } ask)
                return $"task {task.Def.Name}: waiting for the person to approve request {ask.Id} (asked {ConciergeTime.Text(ask.At)}); nothing has run for it yet.";
            run = store.Runs(task.Id, 1).FirstOrDefault();
            if (run is null) return $"task {task.Def.Name} has not run yet.";
        }
        var def = run.TaskId is { } id ? store.TaskById(id)?.Def : null;
        var sb = new StringBuilder($"run {run.Id} of task {run.TaskName} ({store.TeamName(run.TeamId) ?? "team " + run.TeamId}): {RunOutcome(run)}");
        sb.Append($"; started {ConciergeTime.Text(run.StartedAt)}");
        if (run.EndedAt is { } ended) sb.Append($", ended {ConciergeTime.Text(ended)}{(Duration(run) is { } d ? $" ({Seconds(d)})" : "")}");
        if (run.CommitSha is { } sha) sb.Append($"; at {TaskPinning.Short(sha)}");
        sb.Append('\n');
        // Joined or folded into another run: its result is that run's. Covered and then run on its own: why.
        if (run.CoveredByRunId is { } by && run.State != "queued")
            sb.AppendLine($"{Capitalized(HostTaskService.CoverText(by, run.CoveredRelation, run.CoveredCommit, run.CoveringCommit))}: this is run {by}'s result.");
        if (run.CoverNote is { } note) sb.AppendLine($"{Capitalized(note)}.");
        if (HostTaskService.ValuesLine(run) is { } values) sb.AppendLine(values);
        if (run.MissingEnv is { Length: > 0 } missing) sb.AppendLine($"Environment: {missing}");
        var log = Service.LogPathOf(run.Id);
        var tail = HostTaskService.ReadTail(log, TailLines);
        if (tail.Length > 0)
        {
            sb.AppendLine($"Output ({(run.State == "running" ? "live, " : "")}the last {TailLines} lines at most; untrusted text from the program):");
            sb.AppendLine("```");
            sb.AppendLine(tail);
            sb.AppendLine("```");
        }
        if (log is not null) sb.AppendLine($"Full log: {log}");
        if (run.State != "running" && def?.CheckAfter is { } check) sb.AppendLine($"Check after: {check}");
        return sb.ToString().TrimEnd();
    }

    // ------------------------------------------------------------------ the Update at the end

    /// <summary>
    /// The Update posted in the chat a run was asked from, when it is over (or when nothing ran: declined, stale, refused at
    /// the start): its kind (done, failed, blocked) and its markdown, with the task, the exit code, the duration, the end of
    /// the output and the check-after.
    /// </summary>
    public static (string Kind, string Text) UpdateFor(TaskWake wake, string team)
    {
        var head = wake.Text.Split('\n', 2)[0].Trim();
        if (wake.Run is not { } run) return ("blocked", $"**{team}** · {head}");
        var ok = run.ExitCode == 0 && !run.TimedOut && run.KilledBy is null;
        var sb = new StringBuilder($"**{team}** · {head}");
        sb.Append('\n');
        if (wake.Def?.CheckAfter is { } check) sb.Append($"\nCheck after: {check}\n");
        var tail = Last(wake.Tail ?? "", TailLines);
        if (tail.Length > 0) sb.Append($"\n```\n{tail}\n```\n");
        if (run.LogPath is { } log) sb.Append($"\nFull log: {log}");
        return (ok ? "done" : "failed", sb.ToString().TrimEnd());
    }

    // ------------------------------------------------------------------ definitions

    public static IEnumerable<JsonObject> Tools()
    {
        yield return Tool(ListTool, "The programs the person lets a team run on this computer (a release, a deploy, the e2e tests): each with what it is for, its command line, where it runs, " +
                                    "how to check the result after, whether it is always allowed or asks the person, and its last run. Nothing runs.",
            ("team", "string", "The team's name.", true));
        yield return Tool(RunTool, "Run one of the programs on a team's list (host_task_list) by its name, ONLY when the person asked for it in their latest message, or as the next of several programs they asked for, in the turn the app gives you after the previous one's result (never on your own, never a release or deploy they did not ask for). A recorded plan's step is done with plan_next, never with this tool. " +
                                   "Unless the person chose Always allow, it waits for their answer on a request (the bell, Needs you). You name the entry and give a reason; " +
                                   "you cannot give arguments or environment, only a value for each of the entry's parameters (values; for a program that is not on the list, use program_request). Answers at once (asked, started or refused); the result is posted in this chat as an Update when the run is over.",
            ("team", "string", "The team's name.", true),
            ("task", "string", "The entry's name (host_task_list).", true),
            ("reason", "string", "Why, in one line, in the person's words (shown to them with the request).", true),
            HostTaskRpc.ValuesParam(),
            HostTaskRpc.RunAnywayParam("Set it only when the person asked for a run of its own."));
        yield return HostTaskRpc.RequestToolDefinition(RequestTool, forConcierge: true);
        yield return Tool(StatusTool, "Where a run of a team's program stands: running (with the live end of its log), its exit code and duration, the end of its output and how to check the result. " +
                                      "Give run, or team and task for that task's latest run (or its waiting request).",
            ("run", "integer", "The run's number (from host_task_run or host_task_list).", false),
            ("team", "string", "The team's name (with task).", false),
            ("task", "string", "The task's name (with team).", false));
        yield return HostTaskRpc.TestRunsDefinition(withTeam: true);
        yield return Tool(PassedRunsTool, "For each named program of a team, whether a run already passed on the same inputs at a commit of its repository: the entries the app puts in a program's YAWBLE_PASSED_RUNS file. " +
                                          "One JSON array: a program with a pass gives {program, commit, run, inputHash, result \"passed\"}; one without gives {program, commit (the asked one, in full), inputHash, result \"none\", why, last (the latest ended run or null)}. Nothing runs.",
            ("team", "string", "The team's name.", true),
            ("program", "string", "The program's name on the list; several separated by commas.", true),
            ("commit", "string", "A commit sha or ref of the program's repository.", true));
        yield return ConciergeReleaseSetup.Definition();
    }

    // ------------------------------------------------------------------ plumbing

    private static string RunOutcome(TaskRunRow r) => HostTaskRunText.Outcome(r);

    private static string Capitalized(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static TimeSpan? Duration(TaskRunRow r) =>
        r.EndedAt is { } e && DateTimeOffset.TryParse(e, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var end)
        && DateTimeOffset.TryParse(r.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var start)
            ? end - start : null;

    private static string Seconds(TimeSpan d) => $"{d.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}s";

    private static string Last(string text, int lines)
    {
        var all = text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        return all.Length <= lines ? string.Join('\n', all) : string.Join('\n', all[^lines..]);
    }

    private static long? Long(RpcArgs args, string name) => ConciergeIds.Long(args, name);
}
