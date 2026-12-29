using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Goals;
using Yawble.Core.Ipc;
using Yawble.Core.Scripts;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Concierge;

/// <summary>
/// The Concierge's MCP tools, served at bus.yawble.internal/mcp by its turn's gateway (as a team run gets the bus tools).
/// It acts for the PERSON: it may read every team and tell any team's Manager, answer a decision, or create a team,
/// through the same operations as the person's own buttons (UiRpc), so the same rules apply. Its notes are its memory
/// across conversations.
/// </summary>
public sealed class ConciergeTools(
    BusEngine bus,
    ConciergeStore store,
    Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui,
    Func<string?> teamInFocus,
    string? conversationId = null,
    TimeProvider? clock = null,
    ConciergeActions? actions = null,
    bool? remote = null,
    ConciergeTurn? turn = null,
    Provenance.Actor? actingFor = null,
    bool companion = false) : IBusEndpoint
{
    /// <summary>Whether this turn's message came from anywhere but the app's window on this computer (given by the service;
    /// else the caller at construction, and an unknown caller counts as remote). The read tools then keep to what a Cloud
    /// Link viewer may see; <paramref name="actions"/> carry the same in their turn.</summary>
    private static bool Remote(bool? given) => given ?? Provenance.Actor.Current?.Via != Provenance.Actor.App;

    /// <summary>The person this turn acts for (the one who wrote, from the window or the cloud), captured when the turn
    /// began: the Concierge's tool calls arrive later through the gateway, where no caller is known. A caller that acts for
    /// someone else through these tools (the companion: a paired external client) gives its own actor instead.</summary>
    private readonly Provenance.Actor _actingFor = actingFor ?? new(Provenance.Actor.Concierge, Provenance.Actor.Current?.User ?? Provenance.Actor.LocalUser);

    /// <summary>
    /// The turn these tools serve (given by the service: who started it, from where). Made here only when a caller builds
    /// the tools directly (tests): then it counts as the person's own turn, local only when the caller is the app window.
    /// </summary>
    private readonly ConciergeTurn _turn = turn ?? new ConciergeTurn(conversationId ?? "", byPerson: true, remote: Remote(remote));

    /// <summary>
    /// The tools here that change something. A turn the person did not start (a watch's review of updates, which agents
    /// can steer through what they post) runs none of them: it may read, keep its notes and watches, and recommend.
    /// The one exception is a turn that carries on after a program's result (<see cref="ConciergeTurn.CarriesOn"/>): it
    /// may ask for the next program (<see cref="CarryOn"/>), which the person allows as they allow any other.
    /// </summary>
    public static readonly IReadOnlyList<string> Acting =
        ["tell", "answer", CloseObsoleteTool, "team_create", "team_pause", "team_resume", "deliverable_nudge", "deliverable_close", "deliverable_extend", "backlog_add", "team_repo_add", "team_repo_remove", "backup_now",
         ConciergeHostTasks.RunTool, ConciergeHostTasks.RequestTool, ConciergeReleaseSetup.Tool, .. GoalTools.Acting, .. ScriptChatTools.Acting];

    /// <summary>What a turn that carries on after a program's result may do besides reading: ask for or run a program.</summary>
    public static readonly IReadOnlyList<string> CarryOn = [ConciergeHostTasks.RunTool, ConciergeHostTasks.RequestTool];

    /// <summary>
    /// The tools here only for the person at this computer (as <see cref="ConciergeActions.LocalOnly"/>): a new team or
    /// repository makes the host clone a folder or address for a sandboxed agent, closing a deliverable ends work, a host
    /// task runs a program on this computer. Every script tool that changes something is here: over the Cloud Link the
    /// script tools only read.
    /// </summary>
    public static readonly IReadOnlyList<string> LocalOnly =
        ["team_create", "team_repo_add", "team_repo_remove", "deliverable_close", ConciergeHostTasks.RunTool, ConciergeHostTasks.RequestTool, ConciergeReleaseSetup.Tool, .. ScriptChatTools.Acting];

    public static readonly IReadOnlyList<string> ToolNames =
        ["team_list", "team_current", "team_status", "team_activity", "tell", "answer", CloseObsoleteTool, "team_create", "notes_read", "notes_write", LessonsWriteTool, TeamLessonsTool,
         "watch", "watch_list", "unwatch", "team_deliverables", "deliverable_nudge", "deliverable_close", "deliverable_extend", "team_pause", "team_resume",
         "documents_list", "documents_read", "backlog_add", "team_repos", "team_repo_add", "team_repo_remove",
         .. ConciergeHostTasks.Names, .. ConciergeReadTools.Names, .. GoalTools.Names, .. ScriptChatTools.Names];

    private readonly ConciergeReadTools _read = new(bus, ui, store.ConnectionString,
        openPrs: actions is null ? null : actions.OpenPullRequestsAsync, remote: Remote(remote), actsRemote: turn?.Remote, companion: companion);

    /// <summary>The goal tools, onto the goals.* RPC.</summary>
    private readonly GoalTools _goals = new(ui);

    /// <summary>The script tools, onto the scripts and the scripts.* / triggers.* RPC.</summary>
    private readonly ScriptChatTools _scripts = new(bus, ui);

    /// <summary>
    /// The version of the notes this turn has seen whole: the prompt's, when it carried them whole, or notes_read's.
    /// notes_write is refused when the notes are at another version (changed since, or only part of them was seen), so a
    /// write is always merged into the whole text. Null: not seen whole yet.
    /// </summary>
    public int? NotesSeen { get; set; }

    /// <summary>A write that keeps less than this share of the notes it replaces must say compact: true.</summary>
    public const double NotesShrinkShare = 0.6;

    /// <summary>A write that leaves the notes over this share of the limit is told to compact them next time.</summary>
    public const double NotesCompactShare = 0.75;

    /// <summary>What compacting the notes means (the tool's answers and refusals, and the prompt).</summary>
    public const string NotesCompactHow =
        "Compact them: fold finished work into one line each (what, where it landed, the commit), drop run-by-run history " +
        "and anything the teams or the backlog already record, and merge repeated lines. Keep every preference of the " +
        "person and everything still open or waiting.";

    public const string LessonsWriteTool = "concierge_retros_write", TeamLessonsTool = "team_lessons";

    /// <summary>Closes an old (or open) question as obsolete without answering it: wakes nobody, reopens nothing.</summary>
    public const string CloseObsoleteTool = "question_close_obsolete";

    /// <summary>The version of the Concierge's lessons this turn's prompt carried (a write is refused when they changed since); null: none read.</summary>
    public int? LessonsSeen { get; set; }

    /// <summary>
    /// Whether this turn asked for a program (a run that started, or a request that waits for the person): the plan
    /// goes on, so the turn is not its end.
    /// </summary>
    public bool AskedForProgram { get; private set; }

    /// <summary>The chats' plans, given by the service; null: no plan can be recorded here.</summary>
    public ConciergePlans? Plans { get; init; }

    /// <summary>The person's message that started this turn, given by the service; null in every turn no message of theirs started.</summary>
    public long? PersonMessageId { get; init; }

    /// <summary>
    /// Whether this turn's message came from anywhere but the window here. Not the same as the turn's own
    /// <see cref="ConciergeTurn.Remote"/>, which is false for a cloud viewer with full access.
    /// </summary>
    private readonly bool _fromElsewhere = Remote(remote) || turn?.Remote == true;

    /// <summary>plan_record and plan_stop: only in the turn of the person's own message, written in the app's window on this computer.</summary>
    private async Task<string> PlanAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (companion || conversationId is null || _actingFor.Via == Provenance.Actor.External)
            throw new ArgumentException($"refused: {name} is only for the person's own chats in the app's window. Nothing was changed.");
        if (_fromElsewhere)
            throw new ArgumentException($"refused: {name} works only when the person wrote their message in the app's window on this computer, not through the Cloud Link. Nothing was changed.");
        if (!_turn.ByPerson || _turn.Approved is not null || PersonMessageId is not { } message) throw new ArgumentException(ConciergeActions.ReviewRefusal(name));
        if (Plans is not { } plans) throw new ArgumentException($"refused: {name} is not available here. Nothing was changed.");
        if (name == ConciergePlans.StopTool)
        {
            if (args.Count > 0) throw new ArgumentException($"{name} takes no arguments");
            return plans.Active(conversationId) is { } active && plans.Stop(conversationId, active.Id)
                ? "ok: the plan is stopped; the app says in this chat which steps were not done."
                : throw new ArgumentException("this chat has no plan to stop.");
        }
        var plan = await plans.RecordAsync(conversationId, message, args, actions, ct);
        return $"ok: recorded plan {plan.Id}, waiting for {plan.Team} to finish deliverable {plan.Deliverable}, until {ConciergeTime.Text(plan.ExpiresAt)}:\n" +
               string.Join("\n", plan.Steps.Select(s => $"{s.N}. {s.Team}: {s.Text}{(s.Needs is null ? "" : " (the person is asked first)")}"));
    }

    private bool HasPlan() => conversationId is not null && Plans?.Active(conversationId) is not null;

    /// <summary>
    /// plan_next: in a plan's own turn, or the turn of the person's message written in the app's window on this computer. The
    /// app makes the recorded call through these same tools, in a turn that may make that one call only.
    /// </summary>
    private async Task<string> PlanNextAsync(JsonObject args, CancellationToken ct)
    {
        const string name = ConciergePlans.NextTool;
        if (companion || conversationId is null || _actingFor.Via == Provenance.Actor.External)
            throw new ArgumentException($"refused: {name} is only for the person's own chats in the app's window. Nothing was changed.");
        if (_fromElsewhere)
            throw new ArgumentException($"refused: {name} works only when the person wrote their message in the app's window on this computer, not through the Cloud Link. Nothing was changed.");
        if (_turn.Approved is not null || _turn.Step is not null || !(_turn.RunsPlan || (_turn.ByPerson && PersonMessageId is not null)))
            throw new ArgumentException(ConciergeActions.ReviewRefusal(name));
        if (args.Count > 0) throw new ArgumentException($"{name} takes no arguments: the step runs exactly as it was recorded. Nothing was changed.");
        if (Plans is not { } plans) throw new ArgumentException($"refused: {name} is not available here. Nothing was changed.");
        return await plans.NextAsync(conversationId, _turn.ByPerson ? PersonMessageId : null, actions, async (call, recorded) =>
        {
            var step = _turn.ForStep(call);
            var tools = new ConciergeTools(bus, store, ui, teamInFocus, conversationId, clock, actions?.ForTurn(step), remote: false, step, _actingFor);
            var answer = await tools.CallToolAsync(call.Tool, recorded, CancellationToken.None);
            AskedForProgram |= tools.AskedForProgram;
            return answer;
        }, ct);
    }

    public async Task<BusReply> HandleAsync(byte[] body, CancellationToken ct)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return new BusReply(400, Error(null, -32700, "parse error"));
        }
        if (parsed is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
                if (item is JsonObject o && await DispatchAsync(o, ct) is { } reply) replies.Add(reply);
            return replies.Count == 0 ? new BusReply(202, null) : new BusReply(200, replies.ToJsonString());
        }
        if (parsed is not JsonObject message) return new BusReply(400, Error(null, -32600, "invalid request"));
        var single = await DispatchAsync(message, ct);
        return single is null ? new BusReply(202, null) : new BusReply(200, single.ToJsonString());
    }

    private async Task<JsonNode?> DispatchAsync(JsonObject message, CancellationToken ct)
    {
        var id = message["id"]?.DeepClone();
        if (id is null) return null;
        var method = message["method"]?.GetValue<string>();
        JsonNode result;
        switch (method)
        {
            case "initialize":
                var requested = (message["params"] as JsonObject)?["protocolVersion"]?.GetValue<string>();
                result = new JsonObject
                {
                    ["protocolVersion"] = requested is not null && McpBusServer.SupportedProtocolVersions.Contains(requested) ? requested : McpBusServer.SupportedProtocolVersions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "yawble-concierge", ["version"] = CoreInfo.Version },
                    ["instructions"] = "The Concierge's tools: every team on this computer, acting for the person.",
                };
                break;
            case "ping":
                result = new JsonObject();
                break;
            case "tools/list":
                result = new JsonObject { ["tools"] = Definitions(actions is not null) };
                break;
            case "tools/call":
                var p = message["params"] as JsonObject;
                var called = p?["name"]?.GetValue<string>() ?? "";
                var (text, isError) = !ConciergePlans.Offered && ConciergePlans.Names.Contains(called)
                    ? ($"unknown tool: {called}", true)
                    : await CallToolAsync(called, p?["arguments"] as JsonObject ?? [], ct);
                result = Result(text, isError);
                break;
            default:
                return JsonNode.Parse(Error(id, -32601, $"method not found: {method}"));
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    /// <summary>
    /// Every tool offered here (tools/list), with the action tools when <paramref name="withActions"/>: a fresh copy for each
    /// caller (the companion offers a subset of them by name).
    /// </summary>
    public static JsonArray Definitions(bool withActions) => withActions
        ? [.. ConciergeReadTools.Append(Tools()).Select(t => t!.DeepClone()), .. ConciergeActions.Tools().Select(t => t!.DeepClone()), .. ConciergeHostTasks.Tools(), .. ConciergePlans.Offered ? ConciergePlans.Tools() : []]
        : ConciergeReadTools.Append(Tools());

    /// <summary>
    /// One tool call, as tools/call runs it but without the JSON-RPC framing: the text the tool answers, and whether it is an
    /// error (a refusal, an unknown tool, a missing argument). Every guard of the MCP path applies; it acts as this turn's actor.
    /// </summary>
    public async Task<(string Text, bool IsError)> CallToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        using var acting = Provenance.Actor.Use(_actingFor);
        var a = new RpcArgs(args, ArgErrors.Tool);
        try
        {
            await TeamNames.NameUidAsync(bus, args, ct); // a team named by its uid is the team by that name
            if (Acting.Contains(name) && _turn.Refuses(name, HasPlan) is { } refusal) throw new ArgumentException(refusal);
            if (_turn.Remote && LocalOnly.Contains(name)) throw new ArgumentException(ConciergeActions.RemoteRefusal(name));
            // The person's own turn may do anything they ask, but not a step of their plan beside the plan: it would be done twice.
            if (_turn is { ByPerson: true, Step: null, Approved: null } && conversationId is not null && Plans is { } plans && await plans.StepLikeAsync(conversationId, name, args, actions, ct) is { } n)
                throw new ArgumentException($"refused: this is step {n} of the plan: use plan_next. Nothing was changed. (To do it on its own instead, stop the plan first, when the person says so.)");
            var text = name switch
            {
                ConciergePlans.NextTool => await PlanNextAsync(args, ct),
                ConciergePlans.RecordTool or ConciergePlans.StopTool => await PlanAsync(name, args, ct),
                "team_list" => await ConciergeScope.LineAsync(ui, ct) + "\n" + await TeamListAsync(ct),
                "team_current" => teamInFocus() is { } t ? $"The person has team '{t}' in focus in this conversation." : "No team is in focus; the conversation is about all teams.",
                "team_status" => await TeamStatusAsync(await TeamAsync(a.Text("team", trim: false), ct), ct),
                "team_activity" => await ActivityAsync(await TeamAsync(a.Text("team", trim: false), ct), Int(a, "limit") ?? 25, ct),
                "tell" => await TellAsync(await TeamAsync(a.Text("team", trim: false), ct), a.Text("instruction", trim: false), a.Flag("follow_up", fromText: true), ct, a.OptText("images", trim: false)),
                "answer" => await AnswerAsync(await TeamAsync(a.Text("team", trim: false), ct), Int(a, "question") ?? throw new ArgumentException("'question' is required"), a.Text("answer", trim: false), ct, a.OptText("images", trim: false),
                    a.Flag("reopen", fromText: true)),
                CloseObsoleteTool => await CloseObsoleteAsync(await TeamAsync(a.Text("team", trim: false), ct), Long(a, "question") ?? throw new ArgumentException("'question' is required"), ct),
                "team_create" => await CreateAsync(a, ct),
                "notes_read" => ReadNotes(),
                "notes_write" => WriteNotes(a.Text("text", trim: false), a.Flag("compact", fromText: true)),
                LessonsWriteTool => WriteLessons(a.Text("text", trim: false)),
                TeamLessonsTool => TeamLessons(await TeamAsync(a.Text("team", trim: false), ct)),
                "watch" => await WatchAsync(await TeamAsync(a.Text("team", trim: false), ct), a.Text("what", trim: false), Long(a, "deliverable"),
                    a.Flag("follow_up", fromText: true), Int(a, "hours"), ct),
                "watch_list" => WatchList(),
                "unwatch" => Unwatch(Long(a, "id") ?? throw new ArgumentException("'id' is required")),
                "team_deliverables" => await DeliverablesAsync(await TeamAsync(a.Text("team", trim: false), ct),
                    DeliverableRange.Parse(a.OptText("range"), a.OptText("from"), a.OptText("to"), bus.UtcNow, ConciergeTime.Zone), ct),
                "deliverable_nudge" => await UiText("bus.nudgeDeliverable", await TeamAsync(a.Text("team", trim: false), ct),
                    new JsonObject { ["deliverable"] = Long(a, "deliverable") ?? throw new ArgumentException("'deliverable' is required"), ["note"] = a.OptText("note", trim: false) },
                    "nudged: its Manager is told to pick it up", ct),
                "deliverable_close" => await UiText("bus.closeDeliverable", await TeamAsync(a.Text("team", trim: false), ct),
                    new JsonObject { ["deliverable"] = Long(a, "deliverable") ?? throw new ArgumentException("'deliverable' is required"), ["reason"] = a.OptText("reason", trim: false) },
                    "closed", ct),
                "deliverable_extend" => await UiText("bus.deliverableExtend", await TeamAsync(a.Text("team", trim: false), ct),
                    new JsonObject { ["deliverable"] = Long(a, "deliverable") ?? throw new ArgumentException("'deliverable' is required") },
                    "extended: its idle clock starts again now", ct),
                "team_pause" => await UiText("teams.pause", await TeamAsync(a.Text("team", trim: false), ct), [], "paused: its work waits until it is resumed", ct),
                "team_resume" => await UiText("teams.resume", await TeamAsync(a.Text("team", trim: false), ct), [], "resumed", ct),
                "documents_list" => await DocumentsListAsync(await TeamAsync(a.Text("team", trim: false), ct), a.OptText("path", trim: false), ct),
                "documents_read" => await DocumentsReadAsync(await TeamAsync(a.Text("team", trim: false), ct), a.Text("path", trim: false), ct),
                "backlog_add" => await BacklogAddAsync(a, ct),
                "team_repos" => await ReposAsync(await TeamAsync(a.Text("team", trim: false), ct), ct),
                "team_repo_add" => await RepoAddAsync(await TeamAsync(a.Text("team", trim: false), ct), a, ct),
                "team_repo_remove" => await UiText("teams.removeRepo", await TeamAsync(a.Text("team", trim: false), ct),
                    new JsonObject { ["name"] = a.Text("name", trim: false) }, "removed: members no longer get it (its folder on this computer is kept)", ct),
                ConciergeHostTasks.ListTool => await HostTaskListAsync(a, ct),
                ConciergeHostTasks.RunTool => await HostTaskRunAsync(a, ct),
                ConciergeHostTasks.StatusTool => await HostTaskStatusAsync(args, ct),
                ConciergeHostTasks.TestRunsTool => await TestRunsAsync(args, ct),
                ConciergeHostTasks.PassedRunsTool => await HostTasks().PassedRunsAsync((await TeamAsync(a.Text("team", trim: false), ct)).Id, args, ct),
                ConciergeHostTasks.RequestTool => await ProgramRequestAsync(a, ct),
                ConciergeReleaseSetup.Tool => await ReleaseSetupAsync(a, ct),
                _ when GoalTools.Handles(name) => await GoalToolAsync(name, args, ct),
                _ when ScriptChatTools.Handles(name) => await ScriptToolAsync(name, args, ct),
                _ when ConciergeReadTools.Handles(name) => await _read.CallAsync(name, args, ct),
                _ => (actions is null ? null : await actions.TryCallAsync(name, args, ct)) ?? throw new ArgumentException($"unknown tool: {name}"),
            };
            if (CarryOn.Contains(name) && !text.StartsWith("refused", StringComparison.OrdinalIgnoreCase)) AskedForProgram = true;
            return (text, false);
        }
        catch (Exception e) when (e is ArgumentException or RpcException or BusRefusal)
        {
            return (e is RpcException r ? $"refused ({r.Code}): {r.Message}" : e is BusRefusal b ? $"refused ({b.Code}): {b.Message}" : e.Message, true);
        }
    }

    /// <summary>One goal tool. goal_delete goes through the actions' confirmation flow (what it does first, the person's yes in a later turn).</summary>
    private async Task<string> GoalToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (await _goals.YesNeededAsync(name, args, ct) is not { } yes) return await _goals.CallAsync(name, args, ct);
        if (actions is null) throw new ArgumentException($"refused: {name} needs the person's yes, and this chat cannot take one. Nothing was changed; the person can do it on the Goals page.");
        return await actions.ConfirmAsync(name, args, yes.Plan, yes.Key, async t =>
        {
            var done = await _goals.CallAsync(name, args, t);
            return done.StartsWith("ok: ", StringComparison.Ordinal) ? done[4..] : done;
        }, ct);
    }

    /// <summary>
    /// One script tool. Reads, working-file changes and Test runs run at once. Creating a script, saving one, a live run,
    /// turning a trigger on, changing settings and allowing an API action go through the actions' confirmation flow (the plan first, the person's
    /// yes in a later turn); the call then runs as this turn's actor carrying that yes, which the scripts.* calls require.
    /// </summary>
    private async Task<string> ScriptToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        // A paused Debug run's call stack and values are for a turn at this computer; any other turn reads where it is paused.
        if (await _scripts.YesNeededAsync(name, args, ct) is not { } yes) return await _scripts.CallAsync(name, args, ct, placeOnly: _turn.Remote);
        if (actions is null) throw new ArgumentException($"refused: {name} needs the person's yes, and this chat cannot take one. Nothing was changed; the person can do it on the Scripts page.");
        return await actions.ConfirmAsync(name, args, yes.Plan, yes.Key, async t =>
        {
            using var approved = Provenance.Actor.Use(_actingFor with { ApprovedBy = _actingFor.User ?? Provenance.Actor.LocalUser });
            var done = await _scripts.CallAsync(name, args, t);
            return done.StartsWith("ok: ", StringComparison.Ordinal) ? done[4..] : done;
        }, ct);
    }

    private ConciergeHostTasks HostTasks() =>
        actions?.HostTasks ?? throw new ArgumentException("running a program for a team is not available on this computer (no team repositories yet)");

    private async Task<string> HostTaskListAsync(RpcArgs args, CancellationToken ct)
    {
        var tasks = HostTasks();
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        return await tasks.ListAsync(team.Id, team.Name, ct);
    }

    private async Task<string> HostTaskRunAsync(RpcArgs args, CancellationToken ct)
    {
        var tasks = HostTasks();
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        return await tasks.RunAsync(team.Id, team.Name, args.Object!, _turn, ct);
    }

    private async Task<string> ProgramRequestAsync(RpcArgs args, CancellationToken ct)
    {
        var tasks = HostTasks();
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        return await tasks.RequestAsync(team.Id, team.Name, args.Object!, _turn, ct);
    }

    /// <summary>
    /// release_computer_setup: the one plan for the team on this computer (the platform from its OS) through the actions'
    /// confirmation flow; once approved, every step runs as this turn's actor carrying that yes (the scripts.* calls need it).
    /// </summary>
    private async Task<string> ReleaseSetupAsync(RpcArgs args, CancellationToken ct)
    {
        if (actions?.ReleaseSetup() is not { } setup)
            throw new ArgumentException("refused: setting up a release computer is not available on this computer (no team repositories yet). Nothing was changed.");
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        var platform = Tasks.ReleaseComputer.PlatformOf(actions.Os());
        return await setup.RequestAsync(team.Id, args.OptText("repo", trim: false), platform, (plan, key, run, t) =>
            actions.ConfirmAsync(ConciergeReleaseSetup.Tool, args.Object!, plan, key, async t2 =>
            {
                using var approved = Provenance.Actor.Use(_actingFor with { ApprovedBy = _actingFor.User ?? Provenance.Actor.LocalUser });
                return await run(t2);
            }, t), ct);
    }

    private async Task<string> HostTaskStatusAsync(JsonObject args, CancellationToken ct)
    {
        var tasks = HostTasks();
        var teams = await bus.TeamsAsync(ct);
        return tasks.Status(args, name => TeamNames.Find(teams, t => t.Name, name)?.Id);
    }

    private async Task<string> TestRunsAsync(JsonObject args, CancellationToken ct)
    {
        var tasks = HostTasks();
        var teams = await bus.TeamsAsync(ct);
        return tasks.TestRuns(args, name => TeamNames.Find(teams, t => t.Name, name)?.Id);
    }

    private async Task<string> UiText(string method, TeamSummary team, JsonObject p, string done, CancellationToken ct)
    {
        p["teamId"] = team.Id;
        await ui(method, p, ct);
        return $"ok: {team.Name}: {done}.";
    }

    /// <summary>How many ended deliverables the plain list shows besides every open one.</summary>
    private const int NewestListed = 20;

    private async Task<string> DeliverablesAsync(TeamSummary team, DeliverableRange.Resolved? range, CancellationToken ct)
    {
        var scope = await ConciergeScope.LineAsync(ui, ct);
        var listing = await bus.DeliverableListingAsync(team.Name, NewestListed, range is null ? null : (range.From, range.To), ct);
        var list = listing.Items;
        if (list.Count == 0 && listing.LeftOut == 0)
            return scope + "\n" + (range is null ? $"{team.Name} has no deliverables yet." : $"{team.Name}: no deliverable ended in {range.Words}, and none is open.");
        var stalls = bus.StallsNow();
        var lines = list.Select(w =>
            $"#{w.Id} [{(stalls.ContainsKey(w.Id) ? "stalled" : w.Undeclared ? "open, nobody working it" : w.State)}] {w.Title} (owner {w.Owner}; last {ConciergeTime.Text(w.LastAt)})" +
            (range is not null && w.State == "open" ? " - open now" : "") +
            (stalls.TryGetValue(w.Id, out var stall) ? $" - {stall.State.Words()}" : "") +
            (w.Busy.Count > 0 ? $" - {string.Join("; ", w.Busy)}" : "") +
            (w.State is "completed" or "closed" && w.EndedAt is { } ended ? $" - {w.State} {ConciergeTime.Text(ended)}" : "") +
            (w.State == "expired" && w.ExpiredAt is { } expired ? $" - expired {ConciergeTime.Text(expired)}" : "") +
            (w.Ending is { } e ? $" - {w.State switch { "closed" => "closed", "expired" => "expired", _ => "delivered" }}: {e}" : "") +
            (w.State == "expired" && w.EndedAt is { } end ? $" (last activity {ConciergeTime.Text(end)}; telling its team something reopens it)" : "") +
            (w.ExpiresAt is { } at ? $" - expires {ConciergeTime.Text(at)} unless something happens in it (deliverable_extend resets the clock)" : "") +
            (w.ExpiryWarning is { } warn ? $" - {warn}" : "") +
            // Its overall time and where it went (the same numbers as the Deliverables list).
            (w.Time is { } time ? $" - time {Board.BoardTimeline.Describe(time)}" : ""));
        var head = range is null
            ? $"{team.Name}'s deliverables, newest first (the newest {NewestListed}, and every older open one):"
            : $"{team.Name}'s deliverables that ended in {range.Words}, and every open one (marked open now):";
        var tail = listing.LeftOut == 0 ? ""
            : range is null
                ? $"\n{listing.LeftOut} older completed, closed or expired deliverable(s) are not listed. To see them, call team_deliverables with a range: {DeliverableRange.Forms}."
                : $"\n{listing.LeftOut} more ended in this range and are not listed (safety limit {DeliverableListing.RangeCap} ended ones). Narrow the range with from and to to see them.";
        return scope + "\n" + head + "\n" + string.Join("\n", lines) + tail;
    }

    private async Task<string> DocumentsListAsync(TeamSummary team, string? path, CancellationToken ct)
    {
        var r = await ui("docs.list", new JsonObject { ["teamId"] = team.Id, ["path"] = path }, ct) as JsonObject;
        var entries = (r?["entries"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (entries.Count == 0) return $"{team.Name}'s documents{(string.IsNullOrEmpty(path) ? "" : $" /{path}")}: nothing there.";
        return string.Join(Environment.NewLine, entries.Select(e =>
            $"{(e["folder"]?.GetValue<bool>() == true ? "[folder] " : "")}{e["path"]?.GetValue<string>()}" +
            (e["size"] is JsonValue sz && sz.TryGetValue<long>(out var n) ? $" ({n} bytes)" : "")));
    }

    private async Task<string> DocumentsReadAsync(TeamSummary team, string path, CancellationToken ct)
    {
        var r = await ui("docs.read", new JsonObject { ["teamId"] = team.Id, ["path"] = path }, ct) as JsonObject;
        var kind = r?["kind"]?.GetValue<string>();
        if (kind is "markdown" or "text") return r!["text"]?.GetValue<string>() ?? "";
        return $"{path} is a {kind} file; it is not shown as text. The person can open it in the team's Documents.";
    }

    private async Task<string> BacklogAddAsync(RpcArgs args, CancellationToken ct)
    {
        var title = args.Text("title", trim: false);
        var type = GivenBacklogType(args) ?? throw new ArgumentException(Board.BacklogTypes.Refusal);
        var team = args.OptText("team", trim: false) is { } t ? (await TeamAsync(t, ct)).Name : null;
        var r = await ui("backlog.add", new JsonObject
        {
            ["title"] = title, ["body"] = args.OptText("body", trim: false) ?? "", ["team"] = team, ["type"] = type,
        }, ct) as JsonObject;
        return $"ok: added {r?["label"]?.GetValue<string>() ?? "the item"} [{r?["type"]?.GetValue<string>() ?? type}] to the backlog " +
               "(pending: the person marks it ready, then dispatches it).";
    }

    /// <summary>
    /// The backlog tools' type parameter: text, one of the item types (offered as an enum), each with its meaning.
    /// </summary>
    internal static ToolParam BacklogTypeParameter(string lead, bool required) => new("type", new JsonObject
    {
        ["type"] = "string",
        ["enum"] = new JsonArray(Board.BacklogTypes.All.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
        ["description"] = lead + " Pick the type that best fits the work. " +
                          string.Join(" ", Board.BacklogTypes.Meanings.Select(m => $"{m.Type}: {m.Meaning}.")),
    }, required);

    /// <summary>
    /// The type a backlog tool call gives, in its canonical spelling (any letter case, padding trimmed); null when it is
    /// left out or null. Anything else (not text, blank, unknown) is refused with the backlog's own sentence.
    /// </summary>
    internal static string? GivenBacklogType(RpcArgs args) => args["type"] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) && Board.BacklogTypes.Canonical(s) is { } type => type,
        _ => throw new ArgumentException(Board.BacklogTypes.Refusal),
    };

    private async Task<TeamSummary> TeamAsync(string name, CancellationToken ct)
    {
        var teams = await bus.TeamsAsync(ct);
        // A plan's step is for the team it was recorded for, by its id: never for another one that has its name now.
        return (_turn.Step is { } step ? teams.FirstOrDefault(t => t.Id == step.TeamId) : TeamNames.Find(teams, t => t.Name, name))
               ?? throw new ArgumentException(TeamNames.NotFound(name, teams.Select(t => t.Name)));
    }

    public async Task<string> TeamListAsync(CancellationToken ct)
    {
        var teams = await bus.TeamsAsync(ct);
        if (teams.Count == 0) return "There are no teams yet. Offer to create one (team_create).";
        var sb = new StringBuilder();
        var stalls = bus.StallsNow();
        foreach (var t in teams)
        {
            var decisions = (await bus.OpenDecisionsAsync(t.Name, ct)).Count;
            sb.AppendLine($"- {t.Name}: {t.MembersText}, {t.Running} running, {t.Queued} queued, {decisions} open decision(s); repository {t.RepoPath ?? "(none)"}" + StalledText(stalls, t.Id));
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// "; stalled: #12 stalled since … UTC, nudged automatically (…)" for a team with deliverables the stall watcher nudged or
    /// raised and still at a dead end, oldest first; "" for none.
    /// </summary>
    internal static string StalledText(IReadOnlyDictionary<long, StallShown> stalls, long teamId)
    {
        var mine = StalledOf(stalls, teamId);
        return mine.Count == 0 ? "" : "; stalled: " + string.Join("; ", mine.Select(s => $"#{s.Deliverable} {s.Words()}"));
    }

    private static List<DeliverableStall> StalledOf(IReadOnlyDictionary<long, StallShown> stalls, long teamId) =>
        [.. stalls.Values.Where(s => s.TeamId == teamId).Select(s => s.State).OrderBy(s => s.Since ?? DateTimeOffset.MaxValue).ThenBy(s => s.Deliverable)];

    private async Task<string> TeamStatusAsync(TeamSummary team, CancellationToken ct)
    {
        var sb = new StringBuilder($"Team {team.Name} (repository {team.RepoPath ?? "none"})\n");
        var now = bus.UtcNow;
        var cards = await bus.AgentCardsAsync(team.Id, ct);
        foreach (var c in cards)
        {
            // A member whose own host run goes while it does not run waits on it: it is not idle.
            sb.Append($"- {c.Member.Name} ({c.Member.Role}, {c.Member.Cli}): {(c.WaitingOnHostRun is { } wait && c.State == "idle" ? wait.Line(now) : c.State)}");
            if (c.QueuePosition is { } q) sb.Append($", queued {q} of {c.QueueLength}");
            if (c.QueuedInstructions > 0)
                sb.Append($", {c.QueuedInstructions} instruction(s) waiting ({WaitStates.Text(c.WaitState ?? WaitStates.Pending, c.WaitsFor)})");
            if (c.StatusLine is { Length: > 0 } s) sb.Append($"; says: {s}");
            else if (c.PausedForLimit)
                sb.Append($"; paused for a usage limit{(c.LimitResumesAt is { } at ? $", resumes by itself at {ConciergeTime.Text(at)}" : "")} (Switch agent or Resume now ends the wait sooner); not a failure");
            else if (c.LastRunState is { } last) sb.Append($"; last run {(c.LastRunStopped ? "stopped" : last)}{(c.LastRunReason is { } r ? $" ({r})" : "")}");
            sb.AppendLine();
        }
        // Programs run on this computer for the team: activity like a run, so a team with only a host run going is busy.
        var hostRuns = await bus.HostRunsNowAsync(team.Id, ct);
        if (hostRuns.Count > 0)
        {
            if (!cards.Any(c => c.State == "running"))
                sb.AppendLine($"Team is busy: {HostRunsCount(hostRuns)} (a restart or quit would stop them).");
            sb.AppendLine("Host runs (programs run on this computer for the team):");
            foreach (var l in await bus.HostRunLinesAsync(hostRuns, ct)) sb.AppendLine("- " + l);
        }
        var stalled = StalledOf(bus.StallsNow(), team.Id);
        if (stalled.Count > 0)
        {
            sb.AppendLine("Stalled deliverables (nothing running, queued or waiting on the person; the app nudges the Manager, then raises it in Needs you):");
            foreach (var s in stalled) sb.AppendLine($"- deliverable {s.Deliverable}: {s.Words()}");
        }
        if (bus.Repos is { } repos && await repos.BehindLineAsync(team.Id, team.Name, ct) is { } behind) sb.AppendLine("Branch: " + behind + ".");
        var decisions = await bus.OpenDecisionsAsync(team.Name, ct);
        if (decisions.Count > 0)
        {
            sb.AppendLine("Open decisions (answer with the answer tool):");
            foreach (var d in decisions) sb.AppendLine($"- question {d.Seq} from {From(d)}: {Field(d, "question")}");
        }
        var old = await bus.OldDecisionsAsync(team.Name, ct);
        if (old.Count > 0)
        {
            // Not open decisions: their deliverables have ended. Answering one reopens it (answer with reopen, after the person's yes).
            sb.AppendLine($"Old questions (not answered when their deliverable ended; not open decisions; answer with reopen only after the person says yes, or {CloseObsoleteTool}):");
            foreach (var o in old) sb.AppendLine($"- question {o.Question.Seq} from {From(o.Question)} ({o.Age(now)}): {Field(o.Question, "question")}");
        }
        if (bus.FolderAsks is { } folders)
        {
            // What the team's Settings > Folders lists, and the folder requests still waiting for the person.
            var granted = folders.TeamFolderLines(team.Id);
            sb.AppendLine(granted.Count == 0 ? "Team folders (outside its own folders, for every member): none."
                : "Team folders (outside its own folders; every member has them from its next run; the person changes them in the team's Settings > Folders):");
            foreach (var l in granted) sb.AppendLine(l);
            var waiting = folders.PendingLines(team.Id);
            if (waiting.Count > 0)
            {
                sb.AppendLine("Folder requests waiting for the person (answered in Needs you, not from here):");
                foreach (var l in waiting) sb.AppendLine(l);
            }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>"1 host run going", "1 host run going, 2 queued", "1 host run queued".</summary>
    internal static string HostRunsCount(IReadOnlyCollection<HostRunNow> runs)
    {
        int running = runs.Count(r => r.Running), queued = runs.Count - running;
        return running > 0
            ? $"{running} host run{(running == 1 ? "" : "s")} going{(queued > 0 ? $", {queued} queued" : "")}"
            : $"{queued} host run{(queued == 1 ? "" : "s")} queued";
    }

    private async Task<string> ActivityAsync(TeamSummary team, int limit, CancellationToken ct)
    {
        var messages = await bus.RecentTeamMessagesAsync(team.Name, Math.Clamp(limit, 1, 100), ct);
        if (messages.Count == 0) return $"Team {team.Name} has no activity yet.";
        var sb = new StringBuilder();
        foreach (var m in messages)
        {
            var what = m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal)
                ? $"told {m.Type[MessageTypes.InstructionPrefix.Length..]}: {Field(m, "text", "instruction")}"
                : $"{m.Type}: {Field(m, "delivered", "status", "reason", "question", "text")}";
            sb.AppendLine($"[{ConciergeTime.Text(m.OccurredAt)}] #{m.Seq} (deliverable {m.CorrelationId}) {From(m)} {Clip(what, 400)}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The images the person attached in this chat that the Concierge forwards (comma- or line-separated paths), as the
    /// request's "images". Only files in this conversation's own attachments folder: the Concierge cannot hand a team
    /// anything else from the computer.
    /// </summary>
    private JsonArray? ForwardedImages(string? paths)
    {
        if (string.IsNullOrWhiteSpace(paths)) return null;
        if (conversationId is null || bus.Repos is not { } repos) throw new ArgumentException("images can only be forwarded from a chat");
        var folder = Path.GetFullPath(Path.Combine(repos.MemberRoot(ConciergeService.Team, ConciergeService.MemberOf(conversationId)), "home", Ui.Attachments.Folder))
                     + Path.DirectorySeparatorChar;
        var list = new JsonArray();
        foreach (var raw in paths.Split([',', '\n', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var full = Path.GetFullPath(raw.Trim('"', '\'', '`'));
            if (!full.StartsWith(folder, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                throw new ArgumentException($"{raw} is not an image the person attached in this chat (they are in {folder})");
            list.Add(new JsonObject { ["name"] = Path.GetFileName(full), ["base64"] = Convert.ToBase64String(File.ReadAllBytes(full)) });
        }
        return list.Count == 0 ? null : list;
    }

    private async Task<string> TellAsync(TeamSummary team, string instruction, bool followUp, CancellationToken ct, string? images = null)
    {
        var request = new JsonObject { ["teamId"] = team.Id, ["text"] = instruction };
        if (ForwardedImages(images) is { } forwarded) request["images"] = forwarded;
        var r = await ui("bus.tellManager", request, ct);
        var said = $"ok: told the Manager of {team.Name} (message {r?["seq"]}, new deliverable {r?["deliverable"]}). It runs when a slot is free.";
        // Every dispatch is followed up: the app watches the new deliverable and posts here when it finishes, fails, is
        // blocked or needs a decision, so the person hears back without asking.
        if (conversationId is null || ConciergeIds.Number(r?["deliverable"]) is not { } deliverable)
            return said + " Check on it with team_status.";
        if (_turn.Step is { } step) step.Deliverable = deliverable;
        var since = ConciergeIds.Number(r?["seq"]) ?? deliverable;
        var w = store.AddWatch(conversationId, team.Name, deliverable, Clip(FirstLine(instruction), 120), followUp, since, Now() + ConciergeWatcher.DefaultLife);
        return said + $" The app now watches this deliverable (watch {w.Id}) and posts updates in this chat when it finishes, fails, " +
               "is blocked or needs a decision" + (followUp ? "; you will be woken to review the outcome." : ". Tell the person so.");
    }

    private async Task<string> WatchAsync(TeamSummary team, string what, long? deliverable, bool followUp, int? hours, CancellationToken ct)
    {
        if (conversationId is null) throw new ArgumentException("watches belong to a conversation");
        var life = TimeSpan.FromHours(Math.Clamp(hours ?? (int)ConciergeWatcher.DefaultLife.TotalHours, 1, (int)ConciergeWatcher.MaxLife.TotalHours));
        var w = store.AddWatch(conversationId, team.Name, deliverable, Clip(FirstLine(what), 120), followUp, await bus.MaxSeqAsync(ct), Now() + life);
        var target = deliverable is { } wf ? $"deliverable {wf} of {team.Name}" : $"team {team.Name}";
        return $"ok: watch {w.Id} on {target}: the app posts updates in this chat when {(deliverable is null ? "any of the team's work" : "it")} " +
               $"finishes, fails, is blocked or needs a decision, for {life.TotalHours:0} hours.";
    }

    private string WatchList()
    {
        if (conversationId is null) return "Nothing is being watched.";
        var watches = store.ActiveWatches(conversationId);
        if (watches.Count == 0) return "Nothing is being watched in this conversation.";
        return string.Join("\n", watches.Select(w =>
            $"- watch {w.Id}: {(w.Deliverable is { } wf ? $"deliverable {wf} of {w.Team}" : $"team {w.Team}")}: {w.What}" +
            $"{(w.FollowUp ? " (you review each update)" : "")}; until {ConciergeTime.Text(w.ExpiresAt)}"));
    }

    private string Unwatch(long id)
    {
        var w = store.Watch(id);
        if (w is null || w.ConversationId != conversationId) throw new ArgumentException($"there is no watch {id} in this conversation");
        return store.EndWatch(id, "cancelled") ? $"ok: stopped watch {id}." : $"watch {id} had already ended ({w.State}).";
    }

    private DateTimeOffset Now() => (clock ?? TimeProvider.System).GetUtcNow();

    private static string FirstLine(string s) => s.Trim().Split('\n', 2)[0].Trim();

    /// <summary>
    /// The answer tool: bus.answer. An old question (its deliverable has ended) is refused with reopen_needed and the
    /// question to put to the person, unless <paramref name="reopen"/> says they already said yes to reopening it.
    /// </summary>
    private async Task<string> AnswerAsync(TeamSummary team, int question, string answer, CancellationToken ct, string? images = null, bool reopen = false)
    {
        var request = new JsonObject { ["teamId"] = team.Id, ["seq"] = (long)question, ["text"] = answer };
        if (reopen) request["reopen"] = true;
        if (ForwardedImages(images) is { } forwarded) request["images"] = forwarded;
        try
        {
            var r = await ui("bus.answer", request, ct);
            return $"ok: answered question {question} in {team.Name} (message {r?["seq"]})" + (reopen ? "; its deliverable is open again and the asker is woken." : ".");
        }
        catch (RpcException e) when (e.Code == OldDecision.ReopenNeeded)
        {
            throw new RpcException(e.Code, $"{e.Message} Nothing was sent. Ask the person exactly that; only if they say yes, call answer again with reopen true. " +
                "Otherwise offer to close it as obsolete (question_close_obsolete).");
        }
    }

    /// <summary>The question_close_obsolete tool: bus.closeObsolete. Wakes nobody and reopens nothing.</summary>
    private async Task<string> CloseObsoleteAsync(TeamSummary team, long question, CancellationToken ct)
    {
        var r = await ui("bus.closeObsolete", new JsonObject { ["teamId"] = team.Id, ["seq"] = question }, ct);
        return $"ok: closed question {question} in {team.Name} as obsolete (message {r?["seq"]}); nobody was woken and its deliverable stays as it was.";
    }

    private async Task<string> CreateAsync(RpcArgs args, CancellationToken ct)
    {
        var repos = new JsonArray();
        foreach (var item in RepoItems(args))
            repos.Add(new JsonObject { [Teams.TeamRepos.IsAddress(item) ? "url" : "path"] = item });
        var p = new JsonObject
        {
            ["name"] = args.Text("name", trim: false),
            // No Manager name, agent or members given: the person's defaults (Settings > Teams) apply.
            ["managerCli"] = args.OptText("manager_cli", trim: false),
        };
        if (repos.Count > 0) p["repos"] = repos;
        else if (args.Flag("no_repo", fromText: true)) p["noRepo"] = true;
        var r = await ui("teams.create", p, ct);
        var added = (r?["added"] as JsonArray ?? []).Select(a => a?.ToString()).OfType<string>().ToList();
        var made = r?["main"]?.ToString() is { Length: > 0 } main
            ? $"main repository {main}" + (added.Count > 0 ? $", and added {string.Join(", ", added)}" : "")
            : "no repository (the app makes an empty one at the first run)";
        return $"ok: created team {p["name"]} (id {r?["teamId"]}) with its Manager and the person's default members; {made}. " +
               "Tell its Manager what to do with tell; the Manager hires any others.";
    }

    /// <summary>team_create's repositories: repos (one per line or comma separated, the first is the main one), else repo_url or repo_path.</summary>
    internal static IReadOnlyList<string> RepoItems(RpcArgs args)
    {
        var list = args["repos"] switch
        {
            JsonArray a => a.Select(x => x?.ToString().Trim() ?? "").ToList(),
            JsonValue v when v.TryGetValue<string>(out var s) => s.Split([',', '\n']).Select(x => x.Trim()).ToList(),
            _ => [],
        };
        list = list.Where(x => x.Length > 0).ToList();
        if (list.Count > 0) return list;
        if (args.OptText("repo_url") is { Length: > 0 } url) return [url];
        if (args.OptText("repo_path") is { Length: > 0 } path) return [path];
        return [];
    }

    private async Task<string> ReposAsync(TeamSummary team, CancellationToken ct)
    {
        var r = await ui("teams.repos", new JsonObject { ["teamId"] = team.Id }, ct);
        var lines = new List<string>();
        lines.Add(r?["main"] is JsonObject m ? $"main: {m["path"]} (base branch {m["baseBranch"]}; every member's working directory)" : "main: not made yet (made at the first run)");
        foreach (var e in r?["extras"] as JsonArray ?? [])
            lines.Add($"{e?["name"]}: {e?["path"]} ({(e?["writable"]?.GetValue<bool>() == true ? "writable: each member has a clone, branches pushed like the main one's" : "read-only reference")}; base branch {e?["baseBranch"]})");
        return string.Join('\n', lines);
    }

    private async Task<string> RepoAddAsync(TeamSummary team, RpcArgs args, CancellationToken ct)
    {
        var p = new JsonObject
        {
            ["teamId"] = team.Id,
            ["name"] = args.OptText("name", trim: false),
            ["path"] = args.OptText("repo_path", trim: false),
            ["url"] = args.OptText("repo_url", trim: false),
            ["writable"] = !args.Flag("read_only", fromText: true),
        };
        var r = await ui("teams.addRepo", p, ct);
        return $"ok: team {team.Name} now has repository {r?["name"]} at {r?["path"]} ({(r?["writable"]?.GetValue<bool>() == true ? "writable" : "read-only reference")}). " +
               "Its members get it from their next run; tell the Manager it is there.";
    }

    /// <summary>The Concierge's lessons, written whole (Skills/ConciergeRetros.cs): versioned, never over an edit it has not seen.</summary>
    private string WriteLessons(string text)
    {
        var catalog = new Skills.SkillCatalog(store.ConnectionString);
        try
        {
            var written = catalog.WriteConciergeRetros(text, LessonsSeen, store.LessonsLimit());
            LessonsSeen = written.Version;
            return $"ok: lessons saved (version {written.Version}, {Skills.TeamRetros.CountLessons(written.Body)} lessons). They are in every later turn's prompt; " +
                   $"the person reads and edits them in Settings > Skills ({Skills.ConciergeRetros.Name}).";
        }
        catch (Skills.TeamRetrosRefusal e) when (e.Code == "changed")
        {
            // The text as it is now comes with the refusal, and counts as read: the next write merges into it.
            var now = catalog.ConciergeRetrosNow();
            LessonsSeen = now.Version;
            throw new ArgumentException($"{e.Message}\nThe text now:\n{now.Body}");
        }
    }

    /// <summary>A team's own lessons (its team_retros): what its Manager kept from the team's retrospectives.</summary>
    private string TeamLessons(TeamSummary team) =>
        new Skills.SkillCatalog(store.ConnectionString).TeamRetrosNow(team.Id).Body is { } body
            ? $"{team.Name}'s lessons (kept by its Manager; every run of the team reads them):\n{body}"
            : $"{team.Name} has kept no lessons yet.";

    private string ReadNotes()
    {
        var now = store.NotesNow();
        NotesSeen = now.Version;
        return now.Text.Length > 0 ? now.Text : "(no notes yet)";
    }

    /// <summary>
    /// notes_write: the whole new text. Refused over the limit (Settings > Concierge), when the notes changed since this
    /// turn saw them whole (notes_read, merge, write again), and when it keeps less than <see cref="NotesShrinkShare"/>
    /// of them without compact: true, so a write from a part of the notes can never erase the rest. Every write is a
    /// version the person can restore.
    /// </summary>
    private string WriteNotes(string text, bool compact)
    {
        var limit = store.NotesLimit();
        if (text.Length > limit)
            throw new ArgumentException($"your notes are limited to {limit:N0} characters (Settings > Concierge); this text is {text.Length:N0}. {NotesCompactHow} Then write the whole text again.");
        var now = store.NotesNow();
        if (NotesSeen != now.Version && now.Text.Length > 0) // empty notes: nothing a write could erase
            throw new ArgumentException(NotesSeen is null
                ? "you have not seen your whole notes in this turn: call notes_read, merge your change into the whole text, then write it."
                : "your notes changed since you read them: call notes_read again, merge your change into the whole text, then write it.");
        if (!compact && now.Text.Length > 1_000 && text.Length < now.Text.Length * NotesShrinkShare)
            throw new ArgumentException($"this write keeps {text.Length:N0} of your {now.Text.Length:N0} characters of notes. If you meant to compact them, " +
                $"check that every preference and open item is still there and call notes_write again with compact: true. Otherwise call notes_read and write the whole text.");
        NotesSeen = store.SaveNotes(text);
        var answer = $"ok: notes saved as version {NotesSeen} ({text.Length:N0} of {limit:N0} characters; the person can restore any earlier version).";
        return text.Length > limit * NotesCompactShare
            ? answer + $" They are {100 * text.Length / limit}% of your limit: {NotesCompactHow}"
            : answer;
    }

    private static string From(Message m) => m.Source == MessageTypes.PersonSource ? "the person" : m.Source;

    private static string Field(Message m, params string[] names)
    {
        try
        {
            if (JsonNode.Parse(m.Payload) is JsonObject o)
                foreach (var n in names)
                    if (o[n] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
        }
        catch (JsonException) { }
        return m.Payload;
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static long? Long(RpcArgs args, string name) => ConciergeIds.Long(args, name);

    private static int? Int(RpcArgs args, string name) =>
        args[name] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<string>(out var s) && int.TryParse(s, out var j) ? j : null) : null;

    private static JsonObject Result(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    private static string Error(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    }.ToJsonString();

    private static JsonArray Tools() =>
    [
        Tool("team_list", "Every team on this computer (only this computer's: other computers of the organization are not seen): agents, running, queued, open decisions, repository."),
        Tool("team_current", "The team the person has in focus in this conversation, if any (a hint, not a limit)."),
        Tool("team_status", "One team: each agent's state and what it says, its queue, the open decisions waiting for the person, its old questions (unanswered in deliverables that have ended, with their age), the team's folders (Settings > Folders) and its waiting folder requests.",
            ("team", "string", "The team's name.", true)),
        Tool("team_activity", "One team's latest messages: who was told what, progress, hand-backs, completions, failures.",
            ("team", "string", "The team's name.", true), ("limit", "integer", "How many messages (default 25, at most 100).", false)),
        Tool("tell", "Give a team's Manager new work, for the person: starts a new deliverable. Write the full instruction; the Manager plans it and tells its members. " +
                     "The app then watches the deliverable and posts updates in this chat (finished, failed, blocked, decision needed).",
            ("team", "string", "The team's name.", true), ("instruction", "string", "The complete instruction, as the person would give it.", true),
            ("follow_up", "boolean", "true to be woken to review the outcome when an update arrives (an extra agent turn); default false: the person just sees the update.", false),
            ("images", "string", ImagesParameter, false)),
        Tool("answer", "Answer an open decision of a team (question number from team_status) for the person, once they have told you the answer. " +
                       "Say in it who really does the work: the team, the person or you, and you only for what you do in this turn or what is a recorded step of a plan. " +
                       "An old question (its deliverable has ended) is refused with reopen_needed and a question: ask the person exactly that, and only after their yes call again with reopen true.",
            ("team", "string", "The team's name.", true), ("question", "integer", "The question's number.", true),
            ("answer", "string", "The answer, as the person gave it.", true),
            ("images", "string", ImagesParameter, false),
            ("reopen", "boolean", "Only for an old question, and only after the person said yes to reopening its deliverable: the answer reopens it and wakes the asker.", false)),
        Tool(CloseObsoleteTool, "Close a team's question as obsolete without answering it (an old question from team_status, usually), when the person says so. " +
                                "Nobody is woken, no run starts and its deliverable stays as it is.",
            ("team", "string", "The team's name.", true), ("question", "integer", "The question's number.", true)),
        Tool("team_create", "Create a team with a Manager, when the person asks for one. It starts with the person's default Manager and default " +
                            "members (Settings > Teams). Give its repositories in repos (the first is its main one, the others are added, writable), " +
                            "or no_repo when the person says the team does not work on code; with neither it is refused, so ask the person which. " +
                            "Every repository is checked first and a refusal makes nothing. Add read-only references afterwards with team_repo_add (read_only). " +
                            "Then give its Manager work with tell.",
            ("name", "string", "A short name for the team.", true),
            ("repos", "string", "The repositories, one per line or comma separated: addresses to clone with the person's own git (https://git.example.com/owner/repo.git or git@git.example.com:owner/repo.git; the team's branches are pushed back there) or folders on this computer (a git repository or an empty folder). The first is the main one.", false),
            ("no_repo", "boolean", "true for a team that does not work on code: the app makes an empty repository for it.", false),
            ("repo_path", "string", "Older form of repos: one repository folder on this computer.", false),
            ("repo_url", "string", "Older form of repos: one repository address to clone.", false),
            ("manager_cli", "string", "The Manager's agent CLI: claude, grok, codex, copilot or yawble-agent (default: the person's default Manager's).", false)),
        Tool("team_repos", "A team's repositories: its main one and any others, writable or read-only references.",
            ("team", "string", "The team's name.", true)),
        Tool("team_repo_add", "Give a team another repository, when the person asks (a team works on one main repository and may have more). " +
                              "Writable: every member gets its own clone and its branches are pushed back like the main one's. Read-only: a reference members can read, kept current. " +
                              "Give repo_url (cloned with the person's own git) or repo_path (a folder on this computer).",
            ("team", "string", "The team's name.", true),
            ("repo_url", "string", "The repository's address on any git host, e.g. https://git.example.com/owner/repo.git.", false),
            ("repo_path", "string", "Or the repository's folder on this computer.", false),
            ("name", "string", "A short name members see it by (default: the repository's own name).", false),
            ("read_only", "boolean", "true for a read-only reference; default false (writable).", false)),
        Tool("team_repo_remove", "Take a repository (not the main one) away from a team, when the person asks. Its folder on this computer is kept.",
            ("team", "string", "The team's name.", true), ("name", "string", "The repository's name (team_repos).", true)),
        Tool("watch", "Keep tabs on a team (or one of its deliverables) for the person: the app posts an update in this chat when its work finishes, fails, " +
                      "is blocked or needs a decision. tell already watches the deliverable it starts.",
            ("team", "string", "The team's name.", true), ("what", "string", "What the person wants to hear about, in a few words.", true),
            ("deliverable", "integer", "Only this deliverable (from team_activity); omit for the whole team.", false),
            ("follow_up", "boolean", "true to be woken to review each update (an extra agent turn); default false.", false),
            ("hours", "integer", "How long to watch (default 48, at most 168).", false)),
        Tool("watch_list", "What this conversation is watching."),
        Tool("unwatch", "Stop a watch, when the person no longer wants updates.", ("id", "integer", "The watch's number (from watch_list).", true)),
        Tool("deliverable_extend", "Extend an open deliverable that is about to expire (nothing happened in it for the team's expiry days): its idle clock starts again now. When the person asks.",
            ("team", "string", "The team's name.", true), ("deliverable", "integer", "The deliverable's number (team_deliverables).", true)),
        Tool("team_deliverables", "One team's deliverables of this computer, newest first: every open one however old (and who works them, or that nobody does, and when it expires), " +
                                  "and the newest 20 deliverables of any state, an ended one with when it ended (an expired one: when it expired, and its last activity). " +
                                  "It says how many ended ones it leaves out. For a day or a period, pass range (or from and to): every one that ended in it, plus every open one marked open.",
            ("team", "string", "The team's name.", true),
            ("range", "string", "\"today\" or \"yesterday\" (the local calendar day). Leave out for the plain list.", false),
            ("from", "string", "First local date of a period, YYYY-MM-DD (instead of range).", false),
            ("to", "string", "Last local date of the period, YYYY-MM-DD, that whole day included (default: today).", false)),
        Tool("deliverable_nudge", "Nudge an open deliverable nobody is working: its Manager is told to pick it up. When the person asks, or after asking them.",
            ("team", "string", "The team's name.", true), ("deliverable", "integer", "The deliverable's number (team_deliverables).", true),
            ("note", "string", "A note for the Manager (optional).", false)),
        Tool("deliverable_close", "Close a deliverable without declaring it complete. Only when the person asks for it.",
            ("team", "string", "The team's name.", true), ("deliverable", "integer", "The deliverable's number.", true),
            ("reason", "string", "Why, in the person's words (optional).", false)),
        Tool("team_pause", "Pause a team: it starts no new runs; what it is told waits. Only when the person asks.",
            ("team", "string", "The team's name.", true)),
        Tool("team_resume", "Resume a paused team: its waiting work runs, oldest first. Only when the person asks.",
            ("team", "string", "The team's name.", true)),
        Tool("documents_list", "A team's documents folder: the reports, specs and plans its agents wrote for the person.",
            ("team", "string", "The team's name.", true), ("path", "string", "A folder inside it (optional).", false)),
        Tool("documents_read", "Read one of a team's documents (Markdown and text files).",
            ("team", "string", "The team's name.", true), ("path", "string", "The file's path, from documents_list.", true)),
        Tool("backlog_add", "Put work in the person's backlog for later: what the person asked for or agreed to, or a real bug that was seen going wrong; never an idea of your own without their yes. It starts pending; the person marks it ready and dispatches it.",
            ("title", "string", "A short title.", true),
            BacklogTypeParameter("What kind of work it is (needed).", true),
            ("body", "string", "What and why: the spec a Manager will cut into cards.", false),
            ("team", "string", "The team it is meant for (optional).", false)),
        Tool("notes_read", "Your notes: what you keep across conversations with the person (preferences, what was dispatched, decisions). Your prompt carries them whole unless it says otherwise."),
        Tool("notes_write", "Replace your notes with the whole new text: your notes as your prompt (or notes_read) gave them, with your change merged in. " +
                            "Write after dispatching work, a decision, or learning a preference. Refused when they changed since you saw them whole, and when it " +
                            "drops much of them without compact: true. Every write is a version the person can restore.",
            ("text", "string", "The whole new notes text (markdown).", true),
            ("compact", "boolean", "true when this write compacts the notes on purpose (it keeps much less than before); default false.", false)),
        Tool(LessonsWriteTool, "Replace your lessons: what you should do differently next time, for any team (in your prompt as \"Lessons from your earlier work\"). " +
                               $"Write them in a retrospective (skills_get {Skills.ConciergeRetros.HowTo}), or when the person tells you a lesson to keep. Every write is a version the person can restore.",
            ("text", "string", "The whole new lessons text (markdown: headings by where a lesson applies, one \"- \" line per lesson).", true)),
        Tool(TeamLessonsTool, "A team's own lessons, kept by its Manager's retrospectives.", ("team", "string", "The team's name.", true)),
        .. GoalTools.Definitions(),
        .. ScriptChatTools.Definitions().Select(d => d!.DeepClone()),
    ];

    private const string ImagesParameter =
        "Images the person attached in this chat that the team needs (a screenshot of a bug, a mock-up): their paths exactly as " +
        "listed in the person's message, separated by commas. The app copies them into the team's documents and names them in the " +
        "message. Only forward images that matter to the work.";
}
