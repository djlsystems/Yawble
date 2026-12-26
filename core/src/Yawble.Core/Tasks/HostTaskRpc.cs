using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Tasks;

/// <summary>
/// The two surfaces of host tasks. The person's: <c>tasks.*</c> RPCs, which only the person's
/// window or an authenticated Cloud Link viewer may call - an agent, the Concierge, a trigger or the host itself is refused.
/// The agent's: <c>program_request</c>, with which a team's Manager asks the person to let a program run (a member is
/// told to ask its Manager), and, for a team whose list holds at least one program, <c>task_list</c> and
/// <c>task_run(name, reason)</c>, which run one by its name.
/// </summary>
public sealed class HostTaskRpc(HostTaskService tasks, Func<long, IReadOnlyList<string>> repoNames, Func<long, IReadOnlyCollection<string>>? teamKeysOf = null)
{
    public const string RunReportMethod = "hostTasks.runReport";

    public static bool Handles(string method) => method.StartsWith("tasks.", StringComparison.Ordinal) || method == RunReportMethod;

    public HostTaskService Service => tasks;

    // ------------------------------------------------------------------ the person's RPCs

    /// <summary>Null when the current actor may write host tasks; otherwise why not.</summary>
    public static string? WriteRefusal(Actor? actor) =>
        actor is { Via: Actor.App or Actor.Cloud } ? null
            : $"a program agents may run is set up, allowed and run only by the person (through the app's window), not by {(actor?.Via is { } via ? "an actor of kind '" + via + "'" : "an unidentified caller")}";

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        if (WriteRefusal(Actor.Current) is { } refusal) throw new RpcException("forbidden", refusal);
        try
        {
            return method switch
            {
                "tasks.list" => await ListAsync(Long(p, "teamId"), ct),
                "tasks.preview" => await PreviewAsync(Long(p, "teamId"), tasks.Placed(Long(p, "teamId"), Def(p)), ct),
                "tasks.save" => await SaveAsync(Long(p, "teamId"), tasks.Placed(Long(p, "teamId"), Def(p)), ct),
                "tasks.delete" => Then(() => tasks.Delete(Long(p, "teamId"), Str(p, "name"))),
                "tasks.revoke" => Then(() => tasks.RevokeApproval(Long(p, "teamId"), Str(p, "name"))),
                "tasks.alwaysAllow" => await AlwaysAllowAsync(Long(p, "teamId"), Str(p, "name"), p!, ct),
                // teamId rides along so the answer's run id is named with the team's key (KEY-T197), as every other run read names it.
                "tasks.runNow" => WithTeam(Result(await tasks.RunNowAsync(Long(p, "teamId"), Str(p, "name"), ct, TaskParams.ParseValues(p?["values"]), RunAnyway(p))), Long(p, "teamId")),
                "tasks.cancel" => new JsonObject { ["cancelled"] = tasks.Cancel(RunId(p)) },
                "tasks.stop" => await StopAsync(RunId(p)),
                "tasks.run" => tasks.View(RunId(p)),
                "hostTasks.runReport" => tasks.RunReport(RunId(p)),
                "tasks.asks" => Asks(Opt(p, "teamId")),
                "tasks.approve" => Result(await tasks.ApproveAsync(Long(p, "id"), p?["always"]?.GetValue<bool>() == true, ct)),
                "tasks.decline" => await DeclineAsync(Long(p, "id"), p?["note"]?.GetValue<string>(), ct),
                "tasks.testRuns" => TestRunsRpc(p),
                "tasks.runs" => Runs(Opt(p, "teamId"), (int)(Opt(p, "limit") ?? 50)),
                _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
            };
        }
        catch (ArgumentException e)
        {
            throw new RpcException("bad_params", e.Message);
        }
    }

    /// <summary>
    /// runAnyway: true runs it even when a run of the same task and values, or of a newer commit, is going (no join, no fold).
    /// Absent, null or false: it may join or fold. Anything but a boolean is refused.
    /// </summary>
    public static bool RunAnyway(JsonObject? p) => p?["runAnyway"] switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => throw new ArgumentException("runAnyway is true or false"),
    };

    private static JsonNode Then(Action action)
    {
        action();
        return new JsonObject { ["ok"] = true };
    }

    private async Task<JsonNode> StopAsync(long runId)
    {
        var (stopped, text) = await tasks.StopAsync(runId);
        return new JsonObject { ["stopped"] = stopped, ["text"] = text };
    }

    private async Task<JsonNode?> DeclineAsync(long id, string? note, CancellationToken ct)
    {
        await tasks.DeclineAsync(id, note, ct);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>
    /// The answer the window gets. For kind "queued" from an approval or Run now, <c>text</c> is "Allowed: waits for run N (task) to
    /// finish" and <c>runId</c> is the queued run.
    /// </summary>
    private static JsonObject WithTeam(JsonObject answer, long teamId)
    {
        answer["teamId"] = teamId;
        return answer;
    }

    public static JsonObject Result(TaskRequestResult r) => new()
    {
        ["kind"] = r.Kind.ToString().ToLowerInvariant(), ["text"] = r.Text, ["askId"] = r.AskId, ["runId"] = r.RunId, ["precondition"] = r.Precondition,
    };

    /// <summary>
    /// Null when the current actor may save <paramref name="def"/> over <paramref name="existing"/>; otherwise why not. A Cloud Link viewer
    /// defines or changes a task's environment from Connections only with full access: a read-only one adding, removing or
    /// re-pointing a binding is refused; a save that keeps the bindings exactly as they are is not.
    /// </summary>
    public static string? BindingRefusal(Actor? actor, HostTaskDef def, HostTaskDef? existing)
    {
        if (actor?.Via != Actor.Cloud || Link.RemoteAccess.Permits(actor)) return null;
        static IEnumerable<(string, string, string)> Keys(IEnumerable<EnvBinding> list) =>
            list.Select(b => (b.Name, b.ConnectionId, b.Field)).OrderBy(k => k.Name, StringComparer.Ordinal);
        return Keys(def.EnvFromConnections).SequenceEqual(Keys(existing?.EnvFromConnections ?? []))
            ? null
            : Link.RemoteAccess.ReadOnlyRefusal;
    }

    /// <summary>
    /// An entry's Always allow switch. Without "on": what turning it on would cover (nothing changes). "on": false turns
    /// it off (Ask me each time). "on": true with the "key" the cover gave turns it on without a run; when what would
    /// run changed since, it stays off and the new cover is returned ("changed": true) to be shown again.
    /// </summary>
    private async Task<JsonNode> AlwaysAllowAsync(long teamId, string name, JsonObject p, CancellationToken ct)
    {
        switch (p["on"])
        {
            case null:
                return CoverAnswer(false, await tasks.AlwaysCoverAsync(teamId, name, ct), changed: false);
            case JsonValue v when v.TryGetValue<bool>(out var on) && !on:
                tasks.AlwaysOff(teamId, name);
                return new JsonObject { ["on"] = false };
            case JsonValue v when v.TryGetValue<bool>(out var on) && on:
                var key = p["key"] is JsonValue k && k.TryGetValue<string>(out var s) && s.Length > 0
                    ? s : throw new ArgumentException("key is required: the one the cover you confirmed gave");
                var (stored, cover) = await tasks.AlwaysAllowAsync(teamId, name, key, ct);
                return CoverAnswer(stored, cover, changed: !stored);
            default:
                throw new ArgumentException("on is true or false");
        }
    }

    private static JsonObject CoverAnswer(bool on, AlwaysCover c, bool changed) => new()
    {
        ["on"] = on, ["changed"] = changed, ["key"] = c.Key,
        ["covers"] = new JsonObject
        {
            ["lines"] = Arr(c.Lines), ["command"] = c.Command, ["params"] = TaskParams.Json(c.Params), ["commit"] = c.Commit, ["scripts"] = Arr(c.Scripts), ["files"] = Arr(c.Files),
            ["secrets"] = new JsonArray(c.Secrets.Select(x => (JsonNode?)new JsonObject { ["env"] = x.Variable, ["connection"] = x.Connection, ["field"] = x.Field }).ToArray()),
        },
    };

    private async Task<JsonNode> SaveAsync(long teamId, HostTaskDef def, CancellationToken ct)
    {
        if (BindingRefusal(Actor.Current, def, tasks.Store.Task(teamId, def.Name)?.Def) is { } refused) throw new RpcException("forbidden", refused);
        var saved = await tasks.SaveAsync(teamId, def, ct);
        return new JsonObject { ["ok"] = true, ["id"] = saved.Id };
    }

    private async Task<JsonNode> PreviewAsync(long teamId, HostTaskDef def, CancellationToken ct)
    {
        // A Cloud Link preview with new bindings is refused like a save: its errors would name the computer's Connections.
        if (BindingRefusal(Actor.Current, def, tasks.Store.Task(teamId, def.Name)?.Def) is { } refused) throw new RpcException("forbidden", refused);
        var rules = Validation(def);
        var pv = rules is null ? await tasks.PreviewAsync(teamId, def, ct) : null;
        return new JsonObject
        {
            ["problem"] = rules ?? pv!.Refusal?.Message,
            ["programResolved"] = pv?.ProgramResolved, ["commit"] = pv?.Commit,
            ["pinned"] = new JsonArray((pv?.Pins?.Files ?? []).Select(f => (JsonNode?)f.Path).ToArray()),
            ["warnings"] = new JsonArray((pv?.Pins?.Warnings ?? []).Select(w => (JsonNode?)w).ToArray()),
            ["commandLineOnly"] = pv?.Pins?.CommandLineOnly ?? false,
        };
    }

    private string? Validation(HostTaskDef def)
    {
        try { HostTaskRules.Validate(def); HostTaskRules.ValidateBindings(def, tasks.Connections); return null; }
        catch (ArgumentException e) { return e.Message; }
    }

    private async Task<JsonNode> ListAsync(long teamId, CancellationToken ct)
    {
        var store = tasks.Store;
        var list = new JsonArray();
        foreach (var t in store.Tasks(teamId))
        {
            var approval = store.Approval(t.Id);
            var preview = await tasks.PreviewAsync(teamId, t.Def, ct);
            var last = store.Runs(t.Id, 1).FirstOrDefault();
            list.Add(new JsonObject
            {
                ["id"] = t.Id, ["def"] = DefJson(t.Def), ["commandLine"] = CommandLine(t.Def), ["params"] = TaskParams.Json(t.Def.Params),
                // Who made the entry (the person, or a request: who asked and why), and whether the person allowed it yet.
                ["origin"] = t.Origin, ["askedBy"] = t.AskedBy, ["reason"] = t.Reason, ["allowed"] = t.Allowed, ["confirmed"] = t.Confirmed,
                ["envFromConnectionsShown"] = Arr(t.Def.EnvFromConnections.Select(b => b.Shown)),
                ["approval"] = await tasks.ApprovalStateAsync(t, ct),
                ["approvedAt"] = approval?.ApprovedAt, ["approvedCommit"] = approval?.CommitSha, ["approvedBy"] = approval?.ApprovedBy,
                ["programResolved"] = preview.ProgramResolved, ["commit"] = preview.Commit,
                ["pinned"] = new JsonArray((preview.Pins?.Files ?? []).Select(f => (JsonNode?)f.Path).ToArray()),
                ["warnings"] = new JsonArray((preview.Pins?.Warnings ?? []).Select(w => (JsonNode?)w).ToArray()),
                ["problem"] = ProblemOf(t.Def, preview.Refusal?.Message),
                // "waiting: <what is missing>" (as the last check found it), and the computer a carried approval was given on until it matched here.
                ["waiting"] = store.Waiting(t.Id), ["approvalCarriedFrom"] = approval?.CarriedJson is null ? null : approval.Carried?.From ?? "",
                ["runningRunId"] = store.RunningRun(t.Id)?.Id, ["pendingAskId"] = store.PendingAsk(t.Id)?.Id,
                // Up to how many of its runs start together, and the ones running now (more than one when that is above 1).
                ["runsAtOnce"] = t.Def.RunsAtOnce,
                ["runningRunIds"] = new JsonArray(store.RunningRunIds(t.Id).Select(id => (JsonNode?)id).ToArray()),
                ["queuedRunIds"] = new JsonArray(store.QueuedRunIds(t.Id).Select(id => (JsonNode?)id).ToArray()),
                ["lastRun"] = last is null ? null : RunJson(last),
                ["updatedAt"] = t.UpdatedAt, ["updatedBy"] = t.UpdatedBy,
            });
        }
        return new JsonObject { ["tasks"] = list, ["repos"] = new JsonArray(repoNames(teamId).Select(n => (JsonNode?)n).ToArray()) };
    }

    /// <summary>Why the entry cannot run as it is: the refusal of its preview, else the first binding that has no Connection yet.</summary>
    private static string? ProblemOf(HostTaskDef d, string? refusal) =>
        refusal ?? (d.EnvFromConnections.FirstOrDefault(b => b.IsOpen) is { } open ? $"{open.Name}: {open.OpenText}" : null);

    public static string CommandLine(HostTaskDef d) => string.Join(' ', new[] { d.Program }.Concat(d.Args).Select(a => a.Contains(' ') ? $"\"{a}\"" : a));

    private static JsonObject DefJson(HostTaskDef d) => new()
    {
        ["name"] = d.Name, ["repo"] = d.Repo, ["program"] = d.Program, ["args"] = Arr(d.Args), ["workdir"] = d.Workdir, ["timeoutSeconds"] = d.TimeoutSeconds,
        ["envNames"] = Arr(d.EnvNames), ["watch"] = Arr(d.Watch), ["pinMode"] = d.PinMode, ["commandLineOnly"] = d.CommandLineOnly,
        ["description"] = d.Description, ["checkAfter"] = d.CheckAfter, ["folder"] = d.Folder, ["params"] = TaskParams.Json(d.Params), ["runsAtOnce"] = d.RunsAtOnce, ["inputs"] = Arr(d.Inputs), ["reusePassedOf"] = Arr(d.ReusePassedOf), ["maxRunsPerDeliverable"] = d.MaxRunsPerDeliverable,
        ["usualDurationSec"] = d.UsualDurationSec, ["resultsFile"] = d.ResultsFile, ["printsProgress"] = d.PrintsProgress, ["exitCodes"] = d.ExitCodes,
        ["osCommands"] = JsonNode.Parse(HostTaskStore.OsCommandsJson(d)),
        ["envFromConnections"] = new JsonArray(d.EnvFromConnections.Select(b => (JsonNode?)new JsonObject
        {
            ["name"] = b.Name, ["connectionId"] = b.ConnectionId, ["field"] = b.Field, ["connectionName"] = b.ConnectionName,
            // An open binding came from another computer and has no Connection yet: it reads nothing until it is linked.
            ["open"] = b.IsOpen, ["openReason"] = b.IsOpen ? b.OpenText : null,
        }).ToArray()),
    };

    private static JsonArray Arr(IEnumerable<string> s) => new(s.Select(x => (JsonNode?)x).ToArray());

    public static JsonObject RunJson(TaskRunRow r) => new()
    {
        ["id"] = r.Id, ["task"] = r.TaskName, ["teamId"] = r.TeamId, ["state"] = r.State, ["startedAt"] = r.StartedAt, ["endedAt"] = r.EndedAt, ["commit"] = r.CommitSha,
        ["headAfter"] = r.HeadAfter, ["definitionHash"] = Short(r.DefinitionHash), ["filesHash"] = Short(r.FilesHash), ["program"] = r.ProgramResolved, ["exitCode"] = r.ExitCode,
        ["timedOut"] = r.TimedOut, ["killedBy"] = r.KilledBy, ["outputBytes"] = r.OutputBytes, ["truncated"] = r.Truncated, ["logPath"] = r.LogPath,
        ["dirtyAfter"] = r.DirtyAfter, ["askId"] = r.AskId, ["requestedBy"] = r.RequestedBy, ["missingEnv"] = r.MissingEnv,
        // A 'queued' run: the run it waits for; a 'not-run' run (or one refused when its turn came): why it never ran.
        ["waitsForRunId"] = r.WaitsForRunId, ["waitsForTaskName"] = r.WaitsForTaskName, ["notRunReason"] = r.NotRunReason,
        // The values the run passed to its program ({name: value}, a commit as its full sha); null for a task without parameters.
        ["values"] = ValuesNode(r.ParamValues),
        // A request waiting on another run instead of running itself (and, once over, the run that covered it); null otherwise.
        ["coveredBy"] = CoveredByJson(r),
        // A request that was covered and then runs on its own: why ("run 12 failed, so 1a2b3c4 runs on its own as run 10").
        ["coverNote"] = r.CoverNote,
        // The record of a run that ended: what its result depends on, the result and what a results file found.
        ["inputHash"] = r.InputHash, ["testedCommit"] = r.TestedCommit, ["result"] = r.Result, ["durationMs"] = r.DurationMs,
        ["reused"] = r.Reused, ["reusedFrom"] = r.ReusedFrom,
        ["testsPassed"] = r.TestsPassed, ["testsFailed"] = r.TestsFailed, ["testsSkipped"] = r.TestsSkipped, ["failingTests"] = FailingNode(r.FailingTests),
    };

    private static JsonNode? FailingNode(string? json)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json) as JsonArray; }
        catch (JsonException) { return null; }
    }

    /// <summary>{runId, relation: "same" | "ancestor", commit, coveringCommit}, or null for a run no other run covers.</summary>
    public static JsonObject? CoveredByJson(TaskRunRow r) => CoveredByJson(r.CoveredByRunId, r.CoveredRelation, r.CoveredCommit, r.CoveringCommit);

    /// <summary>The same for a running or queued run (app.overview's hostTasks).</summary>
    public static JsonObject? CoveredByJson(RunningTaskRun r) => CoveredByJson(r.CoveredByRunId, r.CoveredRelation, r.CoveredCommit, r.CoveringCommit);

    private static JsonObject? CoveredByJson(long? coveredBy, string? relation, string? commit, string? coveringCommit) => coveredBy is { } by
        ? new JsonObject { ["runId"] = by, ["relation"] = relation, ["commit"] = commit, ["coveringCommit"] = coveringCommit }
        : null;

    private static string? Short(string? hash) => hash is { Length: > 12 } ? hash[..12] : hash;

    /// <summary>A run's stored values as an object; null when it has none (or they cannot be read).</summary>
    public static JsonObject? ValuesNode(string? json)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public JsonNode Runs(long? teamId, int limit)
    {
        var rows = tasks.Store.RecentRuns(teamId, Math.Clamp(limit, 1, 200));
        return new JsonArray(rows.Select(r => (JsonNode?)RunJson(r)).ToArray());
    }

    /// <summary>Pending asks with what the person is shown (4.3): the command, the base commit, the pinned files, and what changed.</summary>
    public JsonArray Asks(long? teamId) => new(tasks.Store.PendingAsks(teamId).Select(AskJson).ToArray());

    public JsonNode? AskJson(TaskAskRow a) => AskJsonCore(a);

    private JsonObject AskJsonCore(TaskAskRow a)
    {
        JsonNode? detail = null;
        if (a.DetailJson is not null) { try { detail = JsonNode.Parse(a.DetailJson); } catch (JsonException) { } }
        return new JsonObject
        {
            ["id"] = a.Id, ["at"] = a.At, ["integration"] = "task:" + a.TaskName, ["task"] = true, ["taskName"] = a.TaskName, ["teamId"] = a.TeamId, ["member"] = a.Member,
            ["team"] = tasks.Store.TeamName(a.TeamId), ["asker"] = AskerKind(a.Member, detail),
            ["command"] = $"task {a.TaskName}", ["reason"] = a.Reason, ["deliverable"] = a.Deliverable, ["commit"] = a.CommitSha, ["detail"] = detail,
        };
    }

    /// <summary>
    /// Who asks, for the card's first line: "concierge", "companion", "manager", "script" or "member". A request says it
    /// itself (its detail); one that does not is read from the requester's key.
    /// </summary>
    public static string AskerKind(string member, JsonNode? detail) =>
        detail?["asker"] is JsonValue v && v.TryGetValue<string>(out var said) && said.Length > 0 ? said
        : member.StartsWith("_concierge", StringComparison.Ordinal) ? "concierge"
        : member.StartsWith("_companion", StringComparison.Ordinal) ? "companion"
        : "member";

    /// <summary>The bell's line for a waiting request: the program's file name and its arguments, as one line.</summary>
    public static string AskTitle(TaskAskRow a)
    {
        try
        {
            if (a.DetailJson is not null && JsonNode.Parse(a.DetailJson) is JsonObject d && d["program"]?.GetValue<string>() is { Length: > 0 } program)
            {
                var words = new[] { Path.GetFileName(program) }.Concat((d["args"] as JsonArray ?? []).Select(x => x?.GetValue<string>() ?? ""));
                return string.Join(' ', words.Select(w => w.Contains(' ') ? $"\"{w}\"" : w));
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        return a.TaskName;
    }

    private static HostTaskDef Def(JsonObject? p)
    {
        var d = p?["def"] as JsonObject ?? throw new ArgumentException("def is required");
        static string[] List(JsonNode? n) => n is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").ToArray() : [];
        return new HostTaskDef(d["name"]?.GetValue<string>()?.Trim() ?? "", d["repo"]?.GetValue<string>()?.Trim() ?? (OptText(d, "folder") is null ? "main" : ""), d["program"]?.GetValue<string>()?.Trim() ?? "",
            List(d["args"]), d["workdir"]?.GetValue<string>()?.Trim() is { Length: > 0 } w ? w : ".", (int)(Opt(d, "timeoutSeconds") ?? 600),
            List(d["envNames"]).Select(s => s.Trim()).Where(s => s.Length > 0).ToArray(), List(d["watch"]).Select(s => s.Trim()).Where(s => s.Length > 0).ToArray(),
            d["pinMode"]?.GetValue<string>() ?? PinModes.Files, d["commandLineOnly"]?.GetValue<bool>() ?? false)
        {
            EnvFromConnections = Bindings(d["envFromConnections"]),
            Description = OptText(d, "description"), CheckAfter = OptText(d, "checkAfter"), Folder = OptText(d, "folder"),
            Params = TaskParams.Parse(d["params"]),
            OsCommands = OsCommandsOf(d["osCommands"]),
            Inputs = d["inputs"] switch
            {
                null => [],
                JsonArray ia => [.. ia.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : throw new ArgumentException("inputs is a list of globs"))],
                _ => throw new ArgumentException("inputs is a list of globs of repository files, such as [\"shell/**\", \"!**/*.md\"]"),
            },
            ReusePassedOf = d["reusePassedOf"] switch
            {
                null => [],
                JsonArray ra => [.. ra.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : throw new ArgumentException("reusePassedOf is a list of program names"))],
                _ => throw new ArgumentException("reusePassedOf is a list of program names, such as [\"test-suite\"]"),
            },
            MaxRunsPerDeliverable = d["maxRunsPerDeliverable"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<int>(out var n) => n,
                JsonValue v when v.TryGetValue<long>(out var l) => l < 0 ? -1 : int.MaxValue, // out of range: refused by the rules with the range
                _ => throw new ArgumentException($"maxRunsPerDeliverable is a whole number from 1 to {HostTaskRules.MaxRunsPerDeliverableLimit} (leave it out for no cap)"),
            },
            UsualDurationSec = d["usualDurationSec"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<int>(out var n) => n,
                JsonValue v when v.TryGetValue<long>(out var l) => l < 0 ? -1 : int.MaxValue, // out of range: refused by the rules with the range
                _ => throw new ArgumentException($"usualDurationSec is a whole number of seconds from 1 to {HostTaskRules.MaxUsualDurationSec} (leave it out when unknown)"),
            },
            ResultsFile = d["resultsFile"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
                _ => throw new ArgumentException("resultsFile is a repository-relative file or glob"),
            },
            PrintsProgress = d["printsProgress"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<bool>(out var b) => b,
                _ => throw new ArgumentException("printsProgress is true or false"),
            },
            ExitCodes = d["exitCodes"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                _ => throw new ArgumentException("exitCodes is text, such as \"0 passed, 1 tests failed\""),
            },
            RunsAtOnce = d["runsAtOnce"] switch
            {
                null => 1,
                JsonValue v when v.TryGetValue<int>(out var n) => n,
                JsonValue v when v.TryGetValue<long>(out _) => int.MaxValue, // out of range: refused by the rules with the range
                _ => throw new ArgumentException($"runs at once is a whole number from 1 to {HostTaskRules.MaxRunsAtOnce}"),
            },
        };
    }

    /// <summary>osCommands: {windows|linux|macos: {program, args}}; a system without a program is left out (it has no command of its own).</summary>
    private static Dictionary<string, OsCommand> OsCommandsOf(JsonNode? n)
    {
        var map = new Dictionary<string, OsCommand>();
        if (n is null) return map;
        if (n is not JsonObject o) throw new ArgumentException("osCommands is an object: {windows, linux, macos: {program, args}}");
        foreach (var (os, c) in o)
        {
            if (c is null) continue;
            if (c is not JsonObject co) throw new ArgumentException($"osCommands.{os} is {{program, args}}");
            var program = co["program"]?.GetValue<string>()?.Trim() ?? "";
            var args = co["args"] is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").ToArray() : [];
            if (program.Length == 0 && args.Length == 0) continue;
            map[os] = new OsCommand(program, args);
        }
        return map;
    }

    /// <summary>An optional free-text field: trimmed, null when absent, null or blank; anything but a string is refused.</summary>
    private static string? OptText(JsonObject d, string name) => d[name] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => HostTaskRules.Text(s),
        _ => throw new ArgumentException($"{name} is text"),
    };

    /// <summary>envFromConnections: [{name, connectionId, field, connectionName}]; connectionId may come as a number or a string. A value is never accepted.</summary>
    private static EnvBinding[] Bindings(JsonNode? n)
    {
        if (n is null) return [];
        if (n is not JsonArray a) throw new ArgumentException("envFromConnections is a list of {name, connectionId, field}");
        static string Text(JsonNode? v) => v is JsonValue jv
            ? jv.TryGetValue<string>(out var s) ? s.Trim() : jv.TryGetValue<long>(out var l) ? l.ToString(System.Globalization.CultureInfo.InvariantCulture) : ""
            : "";
        return a.Select(x => x is JsonObject o
                ? o.ContainsKey("value") ? throw new ArgumentException("a binding names a Connection's field, never a value")
                : new EnvBinding(Text(o["name"]), Text(o["connectionId"]), Text(o["field"]), Text(o["connectionName"]))
                : throw new ArgumentException("envFromConnections is a list of {name, connectionId, field}"))
            .Where(b => b.Name.Length > 0 || b.ConnectionId.Length > 0 || b.Field.Length > 0).ToArray();
    }

    private static long? Opt(JsonObject? p, string name) =>
        p?[name] is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<int>(out var i) && (l = i) == i) || (v.TryGetValue<string>(out var s) && long.TryParse(s, out l))) ? l : null;

    private static long Long(JsonObject? p, string name) => Opt(p, name) ?? throw new ArgumentException($"{name} is required");

    /// <summary>
    /// A host run's id as the wire names it ("KEY-T197"), or a bare number (a JSON number or digits). An identifier of another
    /// team's key, of another kind, or no identifier at all is refused.
    /// </summary>
    private long RunId(JsonObject? p)
    {
        if (p?["runId"] is not JsonValue v) throw new ArgumentException("runId is required");
        if (v.TryGetValue<long>(out var n)) return n;
        if (v.TryGetValue<int>(out var i)) return i;
        if (!v.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s)) throw new ArgumentException("runId is required");
        var reading = Teams.Ident.Read(s);
        if (reading is null || (reading.Kind is { } k && k != Teams.IdentKind.HostTaskRun))
            throw new ArgumentException($"runId must be {Teams.Ident.Expected(Teams.IdentKind.HostTaskRun)}, not \"{s}\"");
        if (reading.Key is { } key && teamKeysOf is not null
            && tasks.Store.Run(reading.Number) is { } run && !Teams.Ident.Owns(teamKeysOf(run.TeamId), key))
            throw new ArgumentException($"runId \"{s}\" names another team's run");
        return reading.Number;
    }

    private static string Str(JsonObject? p, string name) =>
        p?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : throw new ArgumentException($"{name} is required");

    // ------------------------------------------------------------------ the agent's tools

    public const string RunTool = "task_run", ListTool = "task_list", RequestTool = "program_request";

    public const string TestRunsTool = "test_runs";

    public static bool IsTool(string name) => name is RunTool or ListTool or RequestTool or TestRunsTool;

    /// <summary>The most rows <c>test_runs</c> answers, and how many it answers when <c>limit</c> is left out.</summary>
    public const int TestRunsMax = 100, TestRunsDefault = 20;

    /// <summary>The definition of <c>test_runs</c>: for a team's agents (their own team only) or, with <c>team</c>, for the Concierge and companions.</summary>
    public static JsonObject TestRunsDefinition(bool withTeam)
    {
        var parameters = new List<ToolParam>();
        if (withTeam) parameters.Add(("team", "string", "The team's name; left out: every team.", false));
        parameters.Add(("program", "string", "Only runs of this program (its name on the list).", false));
        parameters.Add(("deliverable", "integer", "Only runs asked in this deliverable.", false));
        parameters.Add(("commit", "string", "Only runs on this commit: a full sha or a prefix of 7 or more characters.", false));
        parameters.Add(("inputHash", "string", "Only runs whose inputs hash to this (the inputHash of an earlier row).", false));
        parameters.Add(("since", "string", "Only runs that ended at or after this time (ISO 8601, e.g. 2026-12-20T09:00:00Z).", false));
        parameters.Add(("result", "string", "Only runs with this result: passed, failed or stopped.", false));
        parameters.Add(("limit", "integer", $"At most this many rows ({TestRunsDefault} when left out, {TestRunsMax} at most).", false));
        return Tool(TestRunsTool,
            "The records of host program runs that ended (tests run on the person's computer), newest first: run (T number), program, commit, inputHash, result (passed, failed, stopped), " +
            "duration, test counts and failing tests, log path. Read this BEFORE asking for any full run: a run that passed on the same commit or the same inputs already answers it. Nothing runs.",
            [.. parameters]);
    }

    /// <summary>
    /// Answers <c>test_runs</c>: the run records that match, as JSON rows (<see cref="RunJson"/> plus <c>run</c>, the run as shown, "ENG-T197").
    /// <paramref name="teamId"/> is the one team whose runs are read; null reads every team.
    /// </summary>
    public static string TestRuns(HostTaskService service, long? teamId, JsonObject args)
    {
        var rows = TestRunRows(service, teamId, args);
        return rows.Count == 0 ? "No run record matches." : rows.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The rows <c>test_runs</c> answers, as an array (empty when none match): what <c>tasks.testRuns</c> gives the window.</summary>
    public static JsonArray TestRunRows(HostTaskService service, long? teamId, JsonObject args)
    {
        var allowed = new[] { "team", "program", "deliverable", "commit", "inputHash", "since", "result", "limit" };
        if (args.Select(kv => kv.Key).FirstOrDefault(k => !allowed.Contains(k)) is { } extra)
            throw new ArgumentException($"{TestRunsTool} has no '{extra}': it takes {string.Join(", ", allowed)}");
        string? Text(string name) => args[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        var result = Text("result")?.ToLowerInvariant();
        if (result is not null && result is not (RunResults.Passed or RunResults.Failed or RunResults.Stopped))
            throw new ArgumentException("'result' is passed, failed or stopped");
        var commit = Text("commit");
        if (commit is { Length: < 7 }) throw new ArgumentException("'commit' is a full sha or a prefix of 7 or more characters");
        DateTimeOffset? since = null;
        if (Text("since") is { } sinceText)
            since = DateTimeOffset.TryParse(sinceText, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
                ? at : throw new ArgumentException("'since' is a time such as 2026-12-20T09:00:00Z");
        var limit = (int)Math.Clamp(Opt(args, "limit") ?? TestRunsDefault, 1, TestRunsMax);
        var rows = service.Store.RunRecords(new RunRecordFilter(Text("program"), teamId, Opt(args, "deliverable"), commit, Text("inputHash"), since, result), limit);
        return new JsonArray(rows.Select(r =>
        {
            var json = RunJson(r);
            json["run"] = service.ShownRun(r.TeamId, r.Id);
            if (r.ReusedFrom is { } from) json["reusedFrom"] = service.ShownRun(r.TeamId, from);
            json["deliverable"] = r.Deliverable is > 0 ? r.Deliverable : null;
            return (JsonNode?)json;
        }).ToArray());
    }

    /// <summary>tasks.testRuns: teamId (optional) plus the <c>test_runs</c> filters; an array of rows, newest first.</summary>
    private JsonNode TestRunsRpc(JsonObject? p)
    {
        var args = new JsonObject();
        foreach (var kv in p ?? []) if (kv.Key != "teamId") args[kv.Key] = kv.Value?.DeepClone();
        return TestRunRows(tasks, Opt(p, "teamId"), args);
    }

    /// <summary>
    /// <c>program_request</c> for every team; <c>task_list</c> and <c>task_run</c> when the team's list holds at least one
    /// program. <c>task_run</c> has exactly <c>name</c> and <c>reason</c>.
    /// </summary>
    public IReadOnlyList<JsonObject> ToolsFor(long teamId)
    {
        var request = RequestToolDefinition(RequestTool, forConcierge: false);
        var records = TestRunsDefinition(withTeam: false);
        if (tasks.Store.Tasks(teamId).Count == 0) return [request, records];
        return
        [
            records,
            Tool(ListTool, "The programs the person lets your team run on their computer: name, command line, whether it is always allowed or asks each time, state and the last run. Nothing runs."),
            Tool(RunTool, "Run one of the programs on your team's list (task_list) on the person's computer, by its name. You give the name, a reason and, for a program with parameters, " +
                          "a value for each (values); you cannot give other arguments or environment. " +
                          "One the person always allows runs at once, for any value that passes its check; otherwise the Manager's call asks the person, and a member is told to ask its Manager. " +
                          "A request for the same program and values as a run already going or queued joins that run, and one for a commit that is an ancestor of a queued or running run's commit is covered by it; either way you get that run's result. " +
                          "You get a one-line answer at once and are woken with the result (exit code, duration, output tail, log path): end your turn instead of waiting.",
                ("name", "string", "The program's name on the list (see task_list).", true),
                ("reason", "string", "Why you need it, in one line (shown to the person, as your words).", true),
                ValuesParam(),
                RunAnywayParam("Only the Manager may set it.")),
            request,
        ];
    }

    /// <summary>What <c>program_request</c> says to the one who may call it: short, and never "go to Settings first".</summary>
    public const string RequestToolSays =
        "Ask the person to let a program run on their computer, outside any sandbox, as them (a deploy, a release, an installer, a test that needs the real machine). " +
        "Give the program and its arguments as a list (never a shell line), where it runs, and one plain sentence on why. The person sees exactly that on a request " +
        "(the bell at the top of the app, and Needs you) and answers Allow once, Always allow, or Don't allow. It answers at once: tell the person in one sentence that a request " +
        "waits for their answer, and end your turn. A program they always allow runs at once. A script in a repository runs from the base branch of the person's clean checkout, so merge it first. " +
        "To test commits on the computer, ask once for a program with a commit parameter (params, and values for this run), not one program per commit: one Always allow then covers every commit that passes the check. " +
        "Never tell the person to set something up in Settings first.";

    /// <summary>The definition of <c>program_request</c>: for a team's Manager, or (with <c>team</c>) for the Concierge.</summary>
    public static JsonObject RequestToolDefinition(string name, bool forConcierge)
    {
        var parameters = new List<ToolParam>();
        if (forConcierge) parameters.Add(("team", "string", "The team's name.", true));
        parameters.Add(("program", "string", "The program: its name when it is on the PATH (az, npm, pwsh, dotnet), or its full path, or a path inside the repository.", true));
        parameters.Add(new ToolParam("args", new JsonObject
        {
            ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = "Its arguments, one per item, exactly as the program gets them. A shell with an inline command (-c, /c, -Command) is refused: put the commands in a script in the repository.",
        }, false));
        parameters.Add(("repo", "string", "The team repository it runs in (team_repos names them; 'main' when left out). Leave out when folder is a full path.", false));
        parameters.Add(("folder", "string", "The folder it runs in: a path inside the repository ('.' when left out), or the full path of the team's documents folder or of a folder on the team's list.", false));
        parameters.Add(("reason", "string", "Why, in one plain sentence. The person reads it on the request.", true));
        parameters.Add(("name", "string", "A short name for the team's list (a-z, 0-9, '-'), such as deploy. Optional.", false));
        parameters.Add(("timeout_s", "integer", $"The time limit in seconds ({HostTaskRules.MinTimeoutSeconds} to {HostTaskRules.MaxTimeoutSeconds}; 600 when left out).", false));
        parameters.Add(new ToolParam("secret", new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["description"] = "A secret the program needs, from one of the person's Connections: named, never its value. Optional.",
            ["properties"] = new JsonObject
            {
                ["connection"] = new JsonObject { ["type"] = "string", ["description"] = "The Connection's name." },
                ["field"] = new JsonObject { ["type"] = "string", ["description"] = "The Connection's secret field, such as token." },
                ["env"] = new JsonObject { ["type"] = "string", ["description"] = "The environment variable the program reads it from, such as AZURE_TOKEN." },
            },
            ["required"] = new JsonArray("connection", "field", "env"),
        }, false));
        parameters.Add(new ToolParam("params", new JsonObject
        {
            ["type"] = "array",
            ["description"] = "Checked parameters, for a program that runs again and again with one part changing (the commit to test, a count, a mode). " +
                              "Each has its place in args as an argument that is exactly \"{name}\" (a whole argument, used once). Always allow then covers every value that passes the check, " +
                              "so ask once for a program with a commit parameter, not one program per commit. Optional.",
            ["items"] = new JsonObject
            {
                ["type"] = "object", ["additionalProperties"] = false,
                ["properties"] = new JsonObject
                {
                    ["name"] = new JsonObject { ["type"] = "string", ["description"] = "a-z, 0-9 and '_', 1 to 20 characters." },
                    ["kind"] = new JsonObject
                    {
                        ["type"] = "string", ["enum"] = new JsonArray([.. ParamKinds.All.Select(k => (JsonNode?)k)]),
                        ["description"] = "commit: a sha (7-40 hex) or a branch or tag of the team, which must be a commit of this repository; it is passed as the full sha. " +
                                          "int: a whole number from min to max. choice: one of choices. " +
                                          "names (test names): one or more names joined by |, each of letters, digits, _ and . and starting with a letter, at most max names (default 50) and 4000 characters; passed as one argument; values takes a string such as \"ClassA|ClassB.Test1\". There is no free text.",
                    },
                    ["min"] = new JsonObject { ["type"] = "integer", ["description"] = "int only: the smallest value." },
                    ["max"] = new JsonObject { ["type"] = "integer", ["description"] = "int: the largest value. names: the most names, 1 to 200 (default 50)." },
                    ["choices"] = new JsonObject
                    {
                        ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
                        ["description"] = "choice only: 1 to 20 fixed texts, none starting with '-'.",
                    },
                },
                ["required"] = new JsonArray("name", "kind"),
            },
        }, false));
        parameters.Add(ValuesParam());
        parameters.Add(new ToolParam("inputs", new JsonObject
        {
            ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = "The repository files the result depends on, as globs such as \"shell/**\" or \"core/src/**\"; a leading ! excludes (\"!**/*.md\"). " +
                              "A later request that finds a run of this program that passed on identical inputs is answered with that run instead of running again. Left out: the whole tree. Optional.",
        }, false));
        parameters.Add(new ToolParam("reusePassedOf", new JsonObject
        {
            ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" },
            ["description"] = "Names of other programs of the team whose pass on identical inputs this program may skip, such as a release program that need not run the test suite again. " +
                              "When a run starts, the passed runs found at its commit are listed in a file named by YAWBLE_PASSED_RUNS. Optional.",
        }, false));
        parameters.Add(new ToolParam("maxRunsPerDeliverable", new JsonObject
        {
            ["type"] = "integer", ["minimum"] = 1, ["maximum"] = HostTaskRules.MaxRunsPerDeliverableLimit,
            ["description"] = "The most runs of this program one deliverable may execute (answers by reuse are not counted). Past it a run is not started: the person is asked, and only their yes runs it. Left out: no cap. Optional.",
        }, false));
        parameters.Add(new ToolParam("usualDurationSec", new JsonObject
        {
            ["type"] = "integer", ["minimum"] = 1, ["maximum"] = HostTaskRules.MaxUsualDurationSec,
            ["description"] = "How long a run usually takes, in seconds. Shown to people and used for progress. Optional.",
        }, false));
        parameters.Add(("resultsFile", "string", $"The file or glob, relative to the repository, the program writes its results to (at most {HostTaskRules.MaxResultsFileLength} characters, '/' between folders, never outside the repository). Optional.", false));
        parameters.Add(("printsProgress", "boolean", "true when the program prints '::yawble ' progress lines. Optional.", false));
        parameters.Add(("exitCodes", "string", $"What the exit codes mean, such as \"0 passed, 1 tests failed\" (at most {HostTaskRules.MaxExitCodesLength} characters). Optional.", false));
        return Tool(name,
            forConcierge
                ? RequestToolSays + " ONLY when the person asked for it in their latest message, or as the next of several programs they asked for, in the turn the app gives you after the previous one's result (never on your own, never a release or deploy they did not ask for). A recorded plan's step is done with plan_next, never with this tool. The result is posted in this chat as an Update when the run is over."
                : RequestToolSays + " Only the team's Manager may ask: a member asks its Manager. You are woken with the person's answer and, when allowed, the result (exit code, output tail, log path).",
            [.. parameters]);
    }

    /// <summary>The <c>values</c> parameter of a run: one value per parameter of the program, by name.</summary>
    public static ToolParam ValuesParam() => new("values", new JsonObject
    {
        ["type"] = "object",
        ["description"] = "For a program with parameters: a value for each, by name, such as {\"commit\": \"team/x\"} or {\"count\": 3}; a names (test names) parameter takes one string, the names joined by |, such as {\"tests\": \"ClassA|ClassB\"}. " +
                          "A missing, extra or failing value is refused and nothing runs. Leave out for a program without parameters.",
        ["additionalProperties"] = new JsonObject { ["type"] = new JsonArray("string", "integer") },
    }, false);

    /// <summary>Reads a <c>program_request</c> call. Anything but its own parameters is refused, a single command line among them.</summary>
    public static ProgramRequest ReadRequest(JsonObject args, string tool)
    {
        var a = new RpcArgs(args, ArgErrors.Tool);
        if (args.Select(kv => kv.Key).FirstOrDefault(k => k is not ("team" or "program" or "args" or "repo" or "folder" or "reason" or "name" or "timeout_s" or "secret" or "params" or "values" or "inputs" or "reusePassedOf" or "maxRunsPerDeliverable" or "usualDurationSec" or "resultsFile" or "printsProgress" or "exitCodes")) is { } extra)
            throw new ArgumentException(extra is "command" or "cmd" or "shell" or "line"
                ? $"{tool} takes a program and its arguments as a list ('program', 'args'), never one command line"
                : $"{tool} has no '{extra}': it takes program, args, repo, folder, reason, name, timeout_s, secret, params, values, inputs, reusePassedOf, maxRunsPerDeliverable, usualDurationSec, resultsFile, printsProgress and exitCodes");
        if (args["args"] is not (null or JsonArray)) throw new ArgumentException("'args' is a list of strings, one per argument (not one line)");
        var list = a.Strings("args", "'args' is a list of strings, one per argument");
        (string, string, string)? secret = null;
        if (args["secret"] is JsonObject o)
        {
            if (o.ContainsKey("value")) throw new ArgumentException("a secret names a Connection and its field, never a value");
            var named = a.Sub("secret");
            secret = (named.Text("connection", message: "secret: which Connection (its name)?"),
                named.Text("field", message: "secret: which field of the Connection?"),
                named.Text("env", message: "secret: which environment variable does the program read it from ('env')?"));
        }
        else if (args["secret"] is not null) throw new ArgumentException("'secret' is {connection, field, env}: it names a Connection, never a value");
        return new ProgramRequest(a.Text("program", message: "'program' is required: the program's name or full path"), list, a.OptText("repo"), a.OptText("folder"),
            a.Text("reason", message: "'reason' is required: one plain sentence on why, which the person reads on the request"))
        {
            Name = a.OptText("name"), TimeoutSeconds = Opt(args, "timeout_s") is { } t ? (int)Math.Clamp(t, int.MinValue, int.MaxValue) : null, Secret = secret,
            Params = TaskParams.Parse(args["params"]), Values = TaskParams.ParseValues(args["values"]),
            Inputs = a.Strings("inputs", "'inputs' is a list of globs of repository files, one per item").Select(s => s.Trim()).ToArray(),
            ReusePassedOf = a.Strings("reusePassedOf", "'reusePassedOf' is a list of program names, one per item").Select(s => s.Trim()).ToArray(),
            MaxRunsPerDeliverable = args["maxRunsPerDeliverable"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<int>(out var n) => n,
                JsonValue v when v.TryGetValue<long>(out var l) => l < 0 ? -1 : int.MaxValue,
                _ => throw new ArgumentException($"'maxRunsPerDeliverable' is a whole number from 1 to {HostTaskRules.MaxRunsPerDeliverableLimit}"),
            },
            UsualDurationSec = args["usualDurationSec"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<int>(out var n) => n,
                JsonValue v when v.TryGetValue<long>(out var l) => l < 0 ? -1 : int.MaxValue,
                _ => throw new ArgumentException($"'usualDurationSec' is a whole number of seconds from 1 to {HostTaskRules.MaxUsualDurationSec}"),
            },
            ResultsFile = args["resultsFile"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<string>(out var s) => s.Trim(),
                _ => throw new ArgumentException("'resultsFile' is a repository-relative file or glob"),
            },
            PrintsProgress = args["printsProgress"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<bool>(out var b) => b,
                _ => throw new ArgumentException("'printsProgress' is true or false"),
            },
            ExitCodes = args["exitCodes"] switch
            {
                null => null,
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                _ => throw new ArgumentException("'exitCodes' is text, such as \"0 passed, 1 tests failed\""),
            },
        };
    }

    /// <summary>What the asker reads once a request is made: asked (it waits for the person), started (always allowed), or refused.</summary>
    public static string RequestAnswer(TaskRequestResult r, string then) => r.Kind switch
    {
        RequestKind.Asked => $"asked (request {r.AskId}): the person decides in the app (the bell at the top, or Needs you). Nothing runs until they allow it. {then}",
        RequestKind.AlreadyWaiting => $"asked (request {r.AskId}): the same request already waits for the person's answer. Do not ask again. {then}",
        RequestKind.Started => $"started (run {r.RunId}): the person always allows this program for the team, so it runs now. {then}",
        RequestKind.Queued when r.Covered is not null =>
            $"{r.Covered} (run {r.RunId} waits for it and gets its result): the person always allows this program for the team. {then}",
        RequestKind.Queued => $"queued (run {r.RunId}): {r.Message}. The person always allows this program for the team; it starts by itself when it is its turn. {then}",
        _ => r.Text,
    };

    public async Task<string> CallToolAsync(RunContext run, string tool, JsonObject args, CancellationToken ct)
    {
        var teamId = run.Member.TeamId;
        var manager = run.Member.Role == MemberRole.Manager;
        // A team's agent reads its own team's records only: a 'team' argument is not part of its tool.
        if (tool == TestRunsTool) return args.ContainsKey("team") ? throw new ArgumentException($"{TestRunsTool} reads your own team's runs: it has no 'team'") : TestRuns(tasks, teamId, args);
        if (tool == ListTool) return TaskList(teamId, await ListStatesAsync(teamId, ct));
        if (tool == RequestTool)
        {
            // Only the Manager puts a request before the person: a member's is refused before anything is read or stored.
            if (!manager) return "refused: " + HostTaskService.MemberMayNotAsk;
            var asked = await tasks.RequestProgramAsync(teamId, ReadRequest(args, RequestTool), run.Member.Qualified, "manager", run.Correlation, run.Causation, ct);
            return RequestAnswer(asked, "You are woken with their answer and, when it is allowed, the result. Tell the person in one sentence that a request waits for their answer, then end your turn.");
        }
        if (args.Select(kv => kv.Key).FirstOrDefault(k => k is not ("name" or "reason" or "values" or "runAnyway")) is { } extra)
            throw new ArgumentException($"task_run takes only 'name', 'reason', 'values' and 'runAnyway', not '{extra}': the program, its arguments and its environment are the ones on the team's list");
        var a = new RpcArgs(args, ArgErrors.Tool);
        var name = a.Text("name", trim: false, message: "'name' is required (see task_list)");
        var reason = a.OptStr("reason");
        var anyway = RunAnyway(args);
        if (anyway && !manager) return "refused: " + MemberMayNotRunAnyway;
        var result = await tasks.RequestAsync(teamId, name, reason ?? "", run.Member.Qualified, run.Correlation, run.Causation, ct, mayAsk: manager, askerKind: manager ? "manager" : "member",
            values: TaskParams.ParseValues(args["values"]), runAnyway: anyway);
        return result.Text;
    }

    /// <summary>What a member that is not its team's Manager is told when it asks to run a program anyway.</summary>
    public const string MemberMayNotRunAnyway = "only the person or your team's Manager may run a program anyway. "
        + "Ask without runAnyway: your request then joins a run of the same program and values already going, or one of a newer commit, and gets its result.";

    /// <summary>The <c>runAnyway</c> parameter of a run by name.</summary>
    public static ToolParam RunAnywayParam(string who) => ("runAnyway", "boolean",
        "true: start a run of its own even when a run of the same program and values, or of a newer commit (one this commit is an ancestor of), is already going or queued. "
        + "Left out: the request joins that run and gets its result (when the newer commit's run fails, this commit runs on its own). " + who, false);

    private async Task<IReadOnlyList<JsonObject>> ListStatesAsync(long teamId, CancellationToken ct)
    {
        var store = tasks.Store;
        var rows = new List<JsonObject>();
        foreach (var t in store.Tasks(teamId))
        {
            var last = store.Runs(t.Id, 1).FirstOrDefault();
            var row = new JsonObject
            {
                ["name"] = t.Def.Name, ["description"] = t.Def.Description, ["check_after"] = t.Def.CheckAfter,
                ["repo"] = t.Def.Repo, ["command"] = CommandLine(t.Def), ["params"] = TaskParams.Json(t.Def.Params), ["workdir"] = t.Def.Workdir, ["timeout_s"] = t.Def.TimeoutSeconds,
                ["env_names"] = Arr(t.Def.EnvNames), ["env_from_connections"] = Arr(t.Def.EnvFromConnections.Select(b => b.Name)), ["approval"] = await tasks.ApprovalStateAsync(t, ct),
                ["state"] = store.RunningRun(t.Id) is not null ? "running" : store.QueuedRunIds(t.Id).Count > 0 ? "queued"
                    : store.PendingAsk(t.Id) is not null ? "waiting-for-person" : "idle",
                ["last_run"] = last is null ? null : new JsonObject { ["run"] = last.Id, ["exit"] = last.ExitCode, ["ended"] = last.EndedAt, ["commit"] = last.CommitSha, ["log"] = last.LogPath },
            };
            // A program that waits for a dependency on this computer says what is missing (as its last check found it).
            if (store.Waiting(t.Id) is { } waiting) row["waiting"] = waiting;
            rows.Add(row);
        }
        return rows;
    }

    private static string TaskList(long teamId, IReadOnlyList<JsonObject> rows) =>
        rows.Count == 0 ? "The person lets your team run no program on their computer yet." : new JsonArray(rows.Select(r => (JsonNode?)r).ToArray()).ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}
