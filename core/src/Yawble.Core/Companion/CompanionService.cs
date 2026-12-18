using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;

namespace Yawble.Core.Companion;

public sealed record CompanionResult(string Text, bool IsError, string? RequestId = null);
public sealed record PairingTicket(string Id, string Code, DateTimeOffset Expires);
public sealed record PairingOutcome(bool Approved, string? Key, CompanionLevel? Level, string Reason);
/// <summary>Running: approved and executing now (a second Approve runs nothing).</summary>
public enum ActionState { Pending, Done, Failed, Denied, Expired, Changed, Running }
public sealed record ActionStatus(string Id, ActionState State, string Plan, string? Result, string? NextId);

/// <summary>
/// What a paired external client (yawble-companion) may do, and how. Every call goes through the Concierge's own tools
/// (<see cref="ConciergeTools"/> → ConciergeReadTools / ConciergeActions) as <see cref="Actor.ExternalClient"/>: the same
/// refusals, scrubbing and confirmation binding apply. Reads and acts run in a turn that is the person's (they paired the
/// client and granted its level) but remote (Cloud Link parity). A destructive call never runs on the client's call: it
/// becomes an approval request with the exact plan, which only the person at the app's window approves or denies. A request
/// stays pending until the person decides it, the client cancels it or replaces it with a newer one of the same tool and
/// target, or <see cref="ActionCap"/> passes. On approval this service works the plan out again and runs exactly the stored
/// tool and arguments once, in a fresh local turn of the request's own conversation: a plan that changed meanwhile becomes a
/// new request and nothing runs. The confirmation token is issued at that approval, in this service's OWN
/// <see cref="ConfirmationBook"/> (never shown to the client, never the Concierge chat's). Pairings and requests are in memory
/// only: they end when the app restarts.
/// </summary>
public sealed partial class CompanionService(
    BusEngine bus,
    ConciergeStore store,
    Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> route,
    Func<ConciergeTurn, ConfirmationBook, ConciergeActions?> actionsFor,
    CompanionClientStore clients,
    AuditLog audit,
    Ui.AppEvents events,
    TimeProvider? clock = null) : IAsyncDisposable
{
    public const string ChangedEvent = "companion.changed";
    public static readonly TimeSpan PairingLife = TimeSpan.FromMinutes(5);
    /// <summary>
    /// The longest an approval request waits for the person: past it, it ends Expired. Not tied to a token's life: the token is
    /// issued when the person approves, after the plan is worked out again.
    /// </summary>
    public static readonly TimeSpan ActionCap = TimeSpan.FromDays(7);
    public const string ExpiredResult = "expired: not decided within 7 days";
    public const string RestartedResult = "ended: the app restarted";
    public const int MaxPendingPairings = 6;
    public const int MaxPendingPerClient = 20;

    /// <summary>The longest argument text a destructive request takes: its plan shows every argument that runs, in full.</summary>
    public const int MaxArgumentChars = 8 * 1024;

    /// <summary>How long a finished request stays readable by its client (request_status).</summary>
    private static readonly TimeSpan KeepFinished = TimeSpan.FromHours(1);

    /// <summary>How long after a pairing's life an approved key nobody collected is kept before the pairing is undone.</summary>
    private static readonly TimeSpan CollectGrace = TimeSpan.FromMinutes(1);

    /// <summary>The destructive tools bound to the commit their plan showed: a branch or team branch that moved since is a new request.</summary>
    private static readonly string[] ShaBound = ["git_merge_team", "git_push_branch", "git_sync_branch"];

    private const string CancelledWhileRunning = "failed: cancelled while running (it may have partly run; check before asking again)";

    private const string CodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    /// <summary>The script tools, onto the scripts and the app's scripts.* / triggers.* calls.</summary>
    private readonly ScriptChatTools _scripts = new(bus, route);
    private readonly ConfirmationBook _book = new(clock);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Pairing> _pairings = [];
    private readonly Dictionary<string, Request> _requests = [];
    /// <summary>Approved runs under way (by request id), each on its own task with the service's lifetime token.</summary>
    private readonly Dictionary<string, Task<ActionStatus>> _runs = [];
    private readonly CancellationTokenSource _life = new();
    private int _disposed;

    /// <summary>Raised with a client's name when it is revoked (its open sessions are closed by the endpoint).</summary>
    public event Action<string>? Revoked;

    private sealed class Pairing(string id, string name, CompanionLevel level, string code, DateTimeOffset expires)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public CompanionLevel Level { get; } = level;
        public string Code { get; } = code;
        public DateTimeOffset Expires { get; } = expires;
        public PairingOutcome? Outcome { get; set; }
        public bool Handed { get; set; }
        /// <summary>The client row an approval made (an uncollected one is undone by this id, never by name).</summary>
        public long? ClientId { get; set; }
        public TaskCompletionSource Decided { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Request(string id, long clientId, string client, string tool, JsonObject args, string plan, string? listKey, string? bound, string conversation, DateTimeOffset asked)
    {
        public string Id { get; } = id;
        /// <summary>The client row that made it: a later client of the same name is another client (never sees or decides it).</summary>
        public long ClientId { get; } = clientId;
        public string Client { get; } = client;
        public string Tool { get; } = tool;
        public JsonObject Args { get; } = args;
        public string Plan { get; } = plan;
        /// <summary>
        /// For a plan that is a Concierge list: the key the list was worked out from (never its token). At approval the list is
        /// worked out again; it runs only under the same key, with the token issued then.
        /// </summary>
        public string? ListKey { get; } = listKey;
        /// <summary>For <see cref="ShaBound"/> tools: the commit the plan showed.</summary>
        public string? Bound { get; } = bound;
        public string Conversation { get; } = conversation;
        /// <summary>When the request was made (companion.list "asked").</summary>
        public DateTimeOffset Asked { get; } = asked;
        public DateTimeOffset Expires => Asked + ActionCap;
        /// <summary>What it acts on: a newer pending request of the same client, tool and target replaces it.</summary>
        public string Target { get; } = TargetOf(tool, args);
        public ActionState State { get; set; } = ActionState.Pending;
        public string? Result { get; set; }
        public string? NextId { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>A destructive call made ready: either an answer at once (nothing to do), or the plan to approve.</summary>
    private sealed record Prepared(string? Immediate, string Plan, string? ListKey, string? Bound);

    /// <summary>The arguments that name what a call acts on (its team, repository and branch, or its item, and the name it acts on).</summary>
    private static readonly string[] TargetArguments = ["branch", "item", "card", "name", "member", "pr", "fix", "deliverable", "backup", "task", "script", "id",
        // integration_action_allow's own target, so allowing two actions are two requests, not one replacing the other.
        "integration", "action"];

    /// <summary>A call's target: the team (any case), the repository (default main) and the identifying arguments.</summary>
    private static string TargetOf(string tool, JsonObject args)
    {
        static string V(JsonNode? n) => n is JsonValue v ? v.ToString().Trim() : "";
        var repo = V(args["repo"]);
        return string.Join('\u001f', [tool, V(args["team"]).ToLowerInvariant(), repo.Length == 0 ? "main" : repo, .. TargetArguments.Select(k => V(args[k]))]);
    }

    private DateTimeOffset Now => _clock.GetUtcNow();

    private void Changed() => events.Publish(ChangedEvent, null);

    private static string NewId(string prefix) => prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    [GeneratedRegex("confirm\\s*=\\s*\"?[0-9a-fA-F]{16}\"?")]
    private static partial Regex ConfirmArgument();

    [GeneratedRegex("\\b[0-9a-f]{16}\\b")]
    private static partial Regex TokenLike();

    /// <summary>
    /// Every text a client or the window sees: scrubbed of secrets, and never a confirmation token or the Concierge's
    /// "call again with confirm" instruction (the companion's yes is the person's click, never a token).
    /// </summary>
    private static string ClientSafe(string text) =>
        ConfirmArgument().Replace(ConciergeReadTools.Scrub(text), "(the person approves this in the Yawble window)");

    /// <summary>
    /// Text on the request path (plans, request results, the window's list): as <see cref="ClientSafe"/>, and any standalone
    /// 16-hex string, the shape of a confirmation token, is withheld too. Read and act results are left as they are.
    /// </summary>
    private static string RequestSafe(string text) => TokenLike().Replace(ClientSafe(text), "[withheld]");

    private bool IsActive(long clientId) => clients.List().Any(c => c.Id == clientId && c.RevokedAt is null);

    [GeneratedRegex(@"^[a-z_]{1,64}\z")]
    private static partial Regex ToolName();

    /// <summary>The audit method of a client's call: the tool name only when it is well formed (it comes from the client).</summary>
    private static string AuditMethod(string tool) => tool is not null && ToolName().IsMatch(tool) ? "companion." + tool : "companion.(unknown)";

    // ------------------------------------------------------------------ the control endpoint's checks

    /// <summary>The active client whose key this is (the control endpoint's auth); null for a wrong key or a revoked or unknown name.</summary>
    public CompanionClient? Authenticate(string name, string presentedKey) => clients.Authenticate(name, presentedKey);

    /// <summary>Whether this exact client row is still active (not revoked, not replaced by a later pairing of the name).</summary>
    public bool IsActive(CompanionClient client) => clients.List().Any(c => c.Id == client.Id && c.Name == client.Name && c.RevokedAt is null);

    // ------------------------------------------------------------------ calls

    /// <summary>One tool call of an authenticated client.</summary>
    public async Task<CompanionResult> CallAsync(CompanionClient client, string tool, JsonObject args, CancellationToken ct)
    {
        var name = client.Name;
        var actor = Actor.ExternalClient(name);
        var method = AuditMethod(tool);
        args = args.DeepClone().AsObject();
        await TeamNames.NameUidAsync(bus, args, ct); // a team named by its uid is the team by that name
        CompanionResult Refused(string text)
        {
            audit.Record(actor, method, SafeParams(args), text);
            return new CompanionResult(text, true);
        }
        // A revoked client is refused even on a connection that is still open.
        if (!clients.List().Any(c => c.Id == client.Id && c.Name == name && c.RevokedAt is null))
            return Refused("refused: this client was revoked in the app; pair it again to use it");

        var needs = CompanionTools.LevelOf(tool, args);
        // A malformed name is never echoed into the audit (it comes from the client).
        if (needs is null) return Refused(method == "companion.(unknown)" ? "refused: that is not a tool yawble-companion offers" : $"refused: {tool} is not offered to yawble-companion");
        if (needs > client.Level)
            return Refused($"refused: {tool} needs the {CompanionLevels.Name(needs.Value)} level; this client was paired for {CompanionLevels.Name(client.Level)}");

        using var acting = Actor.Use(actor);
        try
        {
            var result = ScriptChatTools.Handles(tool) ? await ScriptCallAsync(client, tool, args, needs.Value, ct)
                : needs == CompanionLevel.Destructive ? await RequestAsync(client, tool, args, ct) : await ReadOrActAsync(client, tool, args, ct);
            return result with { Text = needs == CompanionLevel.Destructive ? RequestSafe(result.Text) : ClientSafe(result.Text) };
        }
        catch (Exception e) when (e is ArgumentException or RpcException or BusRefusal)
        {
            var raw = (e is RpcException r ? $"refused ({r.Code}): {r.Message}" : e is BusRefusal b ? $"refused ({b.Code}): {b.Message}" : e.Message);
            var text = needs == CompanionLevel.Destructive ? RequestSafe(raw) : ClientSafe(raw);
            if (needs != CompanionLevel.Read) audit.Record(actor, method, SafeParams(args), text.StartsWith("refused", StringComparison.Ordinal) ? text : "refused: " + text);
            return new CompanionResult(text, true);
        }
    }

    private async Task<CompanionResult> ReadOrActAsync(CompanionClient client, string tool, JsonObject args, CancellationToken ct)
    {
        var name = client.Name;
        switch (tool)
        {
            case "request_status":
            {
                var id = CompanionTools.Text(args, "id") ?? throw new ArgumentException("'id' is required");
                var s = StatusOf(client.Id, id) ?? throw new ArgumentException(NoSuchRequest(id));
                return new CompanionResult(Describe(s), false);
            }
            case "request_cancel":
            {
                var id = CompanionTools.Text(args, "id") ?? throw new ArgumentException("'id' is required");
                if (Cancel(client, id) is { } s) return new CompanionResult(Describe(s), false);
                // A program run this client asked for that waits its turn (its run number): taken out of the queue.
                if (QueuedRunNumber(id) is { } runId && HostTasks is { } hostTasks)
                {
                    if (!hostTasks.CancelQueued(runId, Tasks.HostTaskService.CancelledByAgent, ConciergeHostTasks.CompanionPrefix + name))
                        throw new ArgumentException($"run {runId} is not a run of a program this client asked for that still waits its turn (a run that started is left to finish)");
                    audit.Record(Actor.ExternalClient(name), "companion.request_cancel", SafeParams(args), $"queued run {runId} cancelled by the client");
                    return new CompanionResult($"cancelled: run {runId} was taken out of the queue and will not run ({Tasks.HostTaskService.CancelledByAgent}).", false);
                }
                throw new ArgumentException(NoSuchRequest(id));
            }
            case "backups_list":
            {
                var list = (await route("ops.backups", null, ct) as JsonArray ?? []).OfType<JsonObject>().ToList();
                if (list.Count == 0) return new CompanionResult("There are no backups yet.", false);
                return new CompanionResult(string.Join('\n', list.Select(b => $"- {b["name"]} ({b["reason"]}, {b["time"]}, {b["size"]} bytes)")), false);
            }
            case CompanionTools.NetworkList:
            {
                var team = await TeamAsync(args, ct);
                return new CompanionResult(NetworkListText(team.Name, await route("policy.teamHosts", new JsonObject { ["teamId"] = team.Id }, ct)), false);
            }
            case CompanionTools.NetworkRemove:
            {
                var team = await TeamAsync(args, ct);
                var host = CompanionTools.Text(args, "host") ?? throw new ArgumentException("'host' is required");
                var after = await route("policy.removeTeamHost", new JsonObject { ["teamId"] = team.Id, ["host"] = host }, ct);
                return new CompanionResult($"ok: {host.Trim().ToLowerInvariant()} is off {team.Name}'s list.\n" + NetworkListText(team.Name, after), false);
            }
            case "tell" or "answer":
                foreach (var p in CompanionTools.ChatOnlyParameters) args.Remove(p); // never offered: no chat to attach from or wake
                break;
        }
        // byPerson: the person paired this client and granted its level; remote: reads keep to Cloud Link parity, and every
        // local-only tool would be refused here even if the level gate were bypassed. No conversation id: an external client
        // has no chat, so no watch is made for it and no chat attachment can be forwarded.
        // program_request is a local-only tool (it asks for a program on this computer), and the client is on this computer:
        // it runs as a local call, and only raises a request the person answers under the bell.
        var local = tool == ConciergeHostTasks.RequestTool;
        var turn = new ConciergeTurn("external:" + name, byPerson: true, remote: !local);
        var tools = new ConciergeTools(bus, store, route, () => null, null, _clock, actionsFor(turn, _book), remote: !local, turn, Actor.ExternalClient(name), companion: true);
        var (text, isError) = await tools.CallToolAsync(tool, args, ct);
        // Every act call is audited. The Concierge's action tools audit themselves (concierge.<tool>); the rest are its older
        // tools, which go to the app's operations without passing the dispatcher's audit, so they are recorded here.
        if (CompanionTools.Act.Contains(tool) && !ConciergeActions.ToolNames.Contains(tool))
            audit.Record(Actor.ExternalClient(name), "companion." + tool, SafeParams(args), isError ? "refused: " + ClientSafe(text) : "ok");
        return new CompanionResult(text, isError);
    }

    /// <summary>
    /// A script tool. A call the person must say yes to (creating a script, a save that has something to save, a live run,
    /// a trigger turned on, a change of settings, an API action to allow) becomes a request with the plan <see cref="ScriptChatTools.YesNeededAsync"/>
    /// gives, bound to its key: approved, it runs only if the same call still means the same thing (the same working files
    /// for a save), else it is a new request. Every other call runs now (a read, a working-file change, a Test run, a
    /// trigger saved off); changes are audited.
    /// </summary>
    private async Task<CompanionResult> ScriptCallAsync(CompanionClient client, string tool, JsonObject args, CompanionLevel needs, CancellationToken ct)
    {
        args.Remove("confirm"); // a client never supplies a yes
        if (await _scripts.YesNeededAsync(tool, args, ct) is { } yes)
            return await RequestAsync(client, tool, args, ct, yes);
        var text = await _scripts.CallAsync(tool, args, ct);
        if (needs != CompanionLevel.Read) audit.Record(Actor.ExternalClient(client.Name), "companion." + tool, SafeParams(args), "ok");
        return new CompanionResult(text, false);
    }

    /// <summary>A destructive call: never run now. The exact plan becomes a request the window approves or denies.</summary>
    /// <param name="yes">For a script tool: the plan and key its call needs a yes for.</param>
    private async Task<CompanionResult> RequestAsync(CompanionClient client, string tool, JsonObject args, CancellationToken ct, ScriptToolYes? yes = null)
    {
        var name = client.Name;
        args.Remove("confirm"); // a client never supplies a yes
        foreach (var (key, value) in args)
            if (key != "value" && value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > MaxArgumentChars)
                throw new ArgumentException($"refused: '{key}' is longer than 8 KB ({s.Length} characters); the person must be able to read in full what they approve, so shorten it");
        // Checked before the window is asked: a plan with a blank where a required value goes would only fail once approved.
        if (CompanionTools.MissingRequired(tool, args) is { } missing) throw new ArgumentException($"'{missing}' is required");
        var target = TargetOf(tool, args);
        lock (_gate)
        {
            Sweep();
            RefuseOverCap(client.Id, tool, target);
        }
        var id = NewId("r");
        var conversation = $"external:{name}:{id}";
        var asked = Now;
        var prepared = yes is not null ? new Prepared(null, yes.Plan, null, yes.Key) : await PrepareAsync(name, tool, args, conversation, ct);
        if (prepared.Immediate is { } immediate) return new CompanionResult(immediate, false);
        var request = new Request(id, client.Id, name, tool, args, RequestSafe(prepared.Plan), prepared.ListKey, prepared.Bound, conversation, asked);
        List<Request> replaced;
        lock (_gate)
        {
            // Revoked while the plan was being made: nothing is stored.
            if (!IsActive(client.Id)) throw new ArgumentException("refused: this client was revoked in the app; pair it again to use it");
            // Checked again: other calls of this client may have stored theirs while this plan was made.
            Sweep();
            RefuseOverCap(client.Id, tool, target);
            // The newer request of the same tool and target is the one the person decides: the older one ends, pointing at it.
            replaced = Replaceable(client.Id, tool, target).ToList();
            foreach (var old in replaced)
            {
                old.NextId = id;
                Finish(old, ActionState.Changed, $"replaced by {id}");
            }
            _requests[id] = request;
        }
        foreach (var old in replaced)
            audit.Record(Actor.ExternalClient(name), "companion." + tool, SafeParams(old.Args), $"replaced (request {old.Id}) by request {id}");
        audit.Record(Actor.ExternalClient(name), "companion." + tool, SafeParams(args), $"awaiting the person's approval (request {id})");
        Changed();
        return new CompanionResult($"NOT DONE: waiting for the person's approval in the Yawble window (request {id}): {request.Plan}", false, id);
    }

    /// <summary>
    /// For an approved script request: the new request when the same call now needs a yes to something else (the working
    /// files changed since the plan was shown, another version is saved); null when it still means what was shown, or needs
    /// no yes now (nothing is left to save, or the files fail their check: the call then answers that and changes nothing).
    /// </summary>
    private async Task<Request?> ScriptChangedAsync(Request r, CancellationToken ct) =>
        await _scripts.YesNeededAsync(r.Tool, r.Args, ct) is { } yes && yes.Key != r.Bound
            ? new Request(NewId("r"), r.ClientId, r.Client, r.Tool, r.Args.DeepClone().AsObject(), RequestSafe(yes.Plan), null, yes.Key, r.Conversation, Now)
            : null;

    /// <summary>Under the gate: this client's pending requests a new one of this tool and target replaces.</summary>
    private IEnumerable<Request> Replaceable(long clientId, string tool, string target) =>
        _requests.Values.Where(r => r.ClientId == clientId && r.State == ActionState.Pending && r.Tool == tool && r.Target == target);

    /// <summary>
    /// Under the gate: a client may have at most <see cref="MaxPendingPerClient"/> requests waiting (the ones a new request of
    /// this tool and target replaces do not count: they end when it is stored).
    /// </summary>
    private void RefuseOverCap(long clientId, string tool, string target)
    {
        var waiting = _requests.Values.Count(r => r.ClientId == clientId && r.State == ActionState.Pending) - Replaceable(clientId, tool, target).Count();
        if (waiting >= MaxPendingPerClient)
            throw new ArgumentException($"refused: the limit of {MaxPendingPerClient} waiting requests per client is reached: this client already has {MaxPendingPerClient} waiting for the person; a place frees when one is decided or expires, or when you cancel one with request_cancel");
    }

    /// <summary>
    /// The client withdraws its own pending request: it ends Denied ("cancelled by the client") and nothing runs. A request already
    /// decided or running is left as it is (its status is answered). Null for another client's or an unknown id.
    /// </summary>
    public ActionStatus? Cancel(CompanionClient client, string id)
    {
        ActionStatus s;
        Request r;
        lock (_gate)
        {
            Sweep();
            if (!_requests.TryGetValue(id, out var found) || found.ClientId != client.Id) return null;
            r = found;
            if (r.State != ActionState.Pending) return StatusOf(r);
            Finish(r, ActionState.Denied, "cancelled by the client");
            s = StatusOf(r);
        }
        audit.Record(Actor.ExternalClient(r.Client), "companion." + r.Tool, SafeParams(r.Args), $"cancelled by the client (request {id})");
        Changed();
        return s;
    }

    /// <summary>The host tasks, where request_cancel takes a queued run of this client's out of the queue (null: none on this computer).</summary>
    public Tasks.HostTaskService? HostTasks { get; set; }

    /// <summary>A host task run's number as request_cancel takes it: "42" or "run 42". Null: not one.</summary>
    internal static long? QueuedRunNumber(string id)
    {
        var text = id.Trim();
        if (text.StartsWith("run", StringComparison.OrdinalIgnoreCase)) text = text[3..].Trim();
        return long.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    /// <summary>What a client is told for a request id it does not have (requests are in memory: a restart ends them).</summary>
    public static string NoSuchRequest(string id) =>
        $"there is no request '{id}' of this client. Requests are kept in memory: one made before the app last started has {RestartedResult}; ask again if it is still needed";

    /// <summary>
    /// The plan (and, for a self-confirming tool, the key its list was worked out from; for a SHA-bound one, the commit shown).
    /// The list's token is withdrawn at once: the token that runs is issued when the person approves.
    /// </summary>
    private async Task<Prepared> PrepareAsync(string name, string tool, JsonObject args, string conversation, CancellationToken ct)
    {
        if (CompanionTools.SelfConfirming.Contains(tool))
        {
            // The Concierge's own confirm flow makes the exact list, in the companion's book. Local: the list is only looked at
            // here; the yes is the person's click.
            var planTurn = new ConciergeTurn(conversation, byPerson: true, remote: false);
            var (text, isError) = await ConciergeCallAsync(tool, args, planTurn, Actor.ExternalClient(name), ct);
            var issued = TakeIssued(planTurn);
            if (isError) throw new ArgumentException(text);
            if (text.StartsWith("nothing to do", StringComparison.Ordinal)) return new Prepared(text, "", null, null);
            if (issued.Count != 1) throw new ArgumentException($"refused: {tool} did not make a list to approve");
            return new Prepared(null, issued[0].Plan, issued[0].Key, null);
        }
        var plan = CompanionTools.Describe(tool, args, tool == "git_pr_open" && NoPullRequests(args));
        string? bound = null;
        switch (tool)
        {
            case "git_merge_team":
            {
                var (more, nothing, sha) = await MergePlanAsync(args, ct);
                if (nothing) return new Prepared("nothing to do: " + more, "", null, null);
                plan += " " + more;
                bound = sha ?? "unknown";
                break;
            }
            case "git_push_branch" or "git_sync_branch":
            {
                var sha = await BranchTipAsync(args, ct);
                plan += sha is not null ? $" Its tip now: {sha}."
                    : $" Its tip is not pinned: whatever it holds when you approve is {(tool == "git_push_branch" ? "pushed" : "synced")}.";
                bound = sha ?? "unknown";
                break;
            }
            case CompanionTools.NetworkAllow:
            {
                var team = await TeamAsync(args, ct);
                var host = (CompanionTools.Text(args, "host") ?? throw new ArgumentException("'host' is required")).ToLowerInvariant();
                // Checked before the person is asked: a host the floor refuses would only fail after their click.
                if (Policy.FloorRules.HostProblem(host) is { } problem) throw new ArgumentException($"'{host}' cannot be allowed: {problem}");
                var hosts = await route("policy.teamHosts", new JsonObject { ["teamId"] = team.Id }, ct) as JsonObject;
                if ((hosts?["hosts"] as JsonArray ?? []).Any(h => h?["host"]?.GetValue<string>() == host))
                    return new Prepared($"nothing to do: {host} is already on {team.Name}'s network allow list.", "", null, null);
                break;
            }
            case "backup_restore":
            {
                var backup = CompanionTools.Text(args, "backup") ?? throw new ArgumentException("'backup' is required");
                var list = await route("ops.backups", null, ct) as JsonArray ?? [];
                if (!list.OfType<JsonObject>().Any(b => b["name"]?.GetValue<string>() == backup))
                    throw new ArgumentException($"there is no backup '{backup}' (backups_list shows them)");
                break;
            }
        }
        return new Prepared(null, plan, null, bound);
    }

    /// <summary>A Concierge list issued in a turn of the companion's book: its token, the exact list and the key it was worked out from.</summary>
    private sealed record Listed(string Token, string Plan, string Key);

    /// <summary>The lists issued in <paramref name="turn"/> (their tokens still redeemable).</summary>
    private List<Listed> Issued(ConciergeTurn turn) =>
        [.. _book.IssuedIn(turn).Select(i => _book.KeyOf(i.Token) is { } key ? new Listed(i.Token, i.Plan, key) : null).OfType<Listed>()];

    /// <summary>As <see cref="Issued"/>, with every token withdrawn: a request keeps a list's key, never its token.</summary>
    private List<Listed> TakeIssued(ConciergeTurn turn)
    {
        var issued = Issued(turn);
        foreach (var i in issued) _book.Withdraw(i.Token);
        return issued;
    }

    /// <summary>One of the Concierge's tools, local, in <paramref name="turn"/> of the companion's book.</summary>
    private Task<(string Text, bool IsError)> ConciergeCallAsync(string tool, JsonObject args, ConciergeTurn turn, Actor actor, CancellationToken ct) =>
        new ConciergeTools(bus, store, route, () => null, null, _clock, actionsFor(turn, _book), remote: false, turn, actor).CallToolAsync(tool, args, ct);

    /// <summary>A team's network allow list (policy.teamHosts' answer) in lines.</summary>
    private static string NetworkListText(string team, JsonNode? answer)
    {
        var hosts = (answer?["hosts"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        return hosts.Count == 0
            ? $"{team}'s network allow list is empty: its runs reach only the app-wide list."
            : $"{team}'s network allow list:\n" + string.Join('\n', hosts.Select(h => $"- {h["host"]} (added by {h["addedBy"]}{(h["addedVia"] is { } via ? $" via {via}" : "")}, {h["addedAt"]})"));
    }

    private async Task<TeamSummary> TeamAsync(JsonObject args, CancellationToken ct)
    {
        var name = CompanionTools.Text(args, "team") ?? throw new ArgumentException("'team' is required");
        var teams = await bus.TeamsAsync(ct);
        return TeamNames.Find(teams, t => t.Name, name)
               ?? throw new ArgumentException(TeamNames.NotFound(name, teams.Select(t => t.Name)));
    }

    /// <summary>Whether the call's repository (team and repo, by name) is set to Pull requests: never.</summary>
    private bool NoPullRequests(JsonObject args) =>
        CompanionTools.Text(args, "team") is { } team && bus.Repos?.NoPullRequests(team, CompanionTools.Text(args, "repo")) == true;

    private async Task<JsonObject> GitStatusAsync(JsonObject args, CancellationToken ct)
    {
        var team = await TeamAsync(args, ct);
        return await route("git.status", new JsonObject { ["teamId"] = team.Id, ["repo"] = CompanionTools.Text(args, "repo") }, ct) as JsonObject ?? [];
    }

    /// <summary>What merging the team branch would do now (git.status), whether there is nothing to merge, and the team branch's commit.</summary>
    private async Task<(string Text, bool Nothing, string? Sha)> MergePlanAsync(JsonObject args, CancellationToken ct)
    {
        var team = await TeamAsync(args, ct);
        var s = await GitStatusAsync(args, ct);
        string S(string k) => s[k]?.ToString() ?? "?";
        var branch = S("teamBranch");
        var into = S("baseBranch");
        var sha = s["teamSha"]?.ToString();
        return S("merge") switch
        {
            "none" => ($"{team.Name} has no team branch yet.", true, sha),
            "up-to-date" => ($"{into} already has everything on {branch}.", true, sha),
            "conflict" => ($"{branch} does not merge cleanly into {into} (conflicts in {string.Join(", ", (s["conflictFiles"] as JsonArray ?? []).Select(f => f?.ToString()))}); nothing would change. Ask the team to bring it current first.", true, sha),
            var how => ($"Now: {branch} at {sha ?? "?"} is {S("teamAheadOfBase")} commit(s) ahead of {into} and {S("teamBehindBase")} behind; it lands as {(how == "fast-forward" ? "a fast-forward" : "a merge commit")}" +
                        (s["origin"] is JsonValue ? " and is pushed to origin." : "."), false, sha),
        };
    }

    /// <summary>The tip of a team-made branch (a member's or the team branch) as git.status reports it; null when it does not list it.</summary>
    private async Task<string?> BranchTipAsync(JsonObject args, CancellationToken ct)
    {
        var branch = CompanionTools.Text(args, "branch");
        if (branch is null) return null;
        JsonObject s;
        try { s = await GitStatusAsync(args, ct); }
        catch (RpcException) { return null; } // no repository to read: the run itself says why
        if (s["teamBranch"]?.ToString() == branch) return s["teamSha"]?.ToString();
        return (s["members"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(m => m["branch"]?.ToString() == branch)?["sha"]?.ToString();
    }

    /// <summary>The commit a SHA-bound tool would act on now.</summary>
    private async Task<string> BoundNowAsync(Request r, CancellationToken ct) => r.Tool == "git_merge_team"
        ? (await MergePlanAsync(r.Args, ct)).Sha ?? "unknown"
        : await BranchTipAsync(r.Args, ct) ?? "unknown";

    // ------------------------------------------------------------------ the window's decisions

    private static string RefuseUnlessWindow() =>
        Actor.Current?.Via == Actor.App ? Actor.Current.User ?? Actor.LocalUser
            : throw new RpcException("forbidden", "only the person at the app's window on this computer can decide this");

    /// <summary>
    /// The person's Approve or Deny of a request. Runs it at most once, exactly as stored. An approval answers Running at once
    /// (the window's connection serves one call at a time, so it must not wait for the run): the run goes on by itself, on its
    /// own task with this service's lifetime token (never the window call's), and <see cref="ChangedEvent"/> announces its end.
    /// </summary>
    /// <param name="ct">The window call's token: it only stops a decision not yet made, never a run.</param>
    public Task<ActionStatus> DecideActionAsync(string id, bool approve, CancellationToken ct)
    {
        var approver = RefuseUnlessWindow();
        ct.ThrowIfCancellationRequested();
        ActionStatus answer;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) throw new RpcException("unavailable", "the app is closing; nothing was run");
            Sweep();
            if (!_requests.TryGetValue(id, out var r)) throw new RpcException("not_found", $"there is no request '{id}'");
            if (r.State != ActionState.Pending) return Task.FromResult(StatusOf(r)); // decided already, or running now
            if (!IsActive(r.ClientId))
            {
                Finish(r, ActionState.Denied, "voided: the client was revoked");
                audit.Record(Actor.ExternalClient(r.Client), "companion." + r.Tool, SafeParams(r.Args), $"voided (request {id}): the client was revoked");
            }
            else if (!approve)
            {
                Finish(r, ActionState.Denied, "denied by the person");
                audit.Record(Actor.ExternalClient(r.Client), "companion." + r.Tool, SafeParams(r.Args), $"denied by {approver} (request {id})");
            }
            else
            {
                r.State = ActionState.Running;
                var life = _life.Token;
                _runs[id] = Task.Run(() => RunApprovedAsync(r, approver, life), CancellationToken.None);
            }
            answer = StatusOf(r);
        }
        Changed();
        return Task.FromResult(answer);
    }

    /// <summary>The window's read of one request (companion.actionStatus): decides and runs nothing; null for an unknown id.</summary>
    public ActionStatus? StatusForWindow(string id)
    {
        RefuseUnlessWindow();
        lock (_gate)
        {
            Sweep();
            return _requests.TryGetValue(id, out var r) ? StatusOf(r) : null;
        }
    }

    /// <summary>For tests: the approved run of this request (kept while the request is), which ends with its final status.</summary>
    internal Task<ActionStatus>? RunOf(string id)
    {
        lock (_gate) return _runs.GetValueOrDefault(id);
    }

    /// <summary>
    /// An approved request's run. Never throws: any exception (a cancellation included) finishes the request Failed, and every
    /// end is audited and announced.
    /// </summary>
    private async Task<ActionStatus> RunApprovedAsync(Request r, string approver, CancellationToken ct)
    {
        var id = r.Id;
        var actor = Actor.ExternalClient(r.Client) with { ApprovedBy = approver };
        var state = ActionState.Failed;
        var result = "failed: the run stopped before it finished";
        Request? next = null;
        var reallyChanged = false;
        try
        {
            using (Actor.Use(actor))
            {
                if ((ScriptChatTools.Handles(r.Tool) ? await ScriptChangedAsync(r, ct) : null) is { } changed)
                {
                    // What was shown is not what the call would do now: approving the old plan must not run it. Shown again instead.
                    next = changed;
                    state = ActionState.Changed;
                    reallyChanged = true;
                }
                else if (ShaBound.Contains(r.Tool) && await BoundNowAsync(r, ct) != r.Bound)
                {
                    // What was shown moved since: approving the old plan must not act on the new commit. Shown again instead.
                    var prepared = await PrepareAsync(r.Client, r.Tool, r.Args, r.Conversation, ct);
                    if (prepared.Immediate is { } immediate)
                    {
                        state = ActionState.Done;
                        result = RequestSafe(immediate);
                    }
                    else
                    {
                        next = new Request(NewId("r"), r.ClientId, r.Client, r.Tool, r.Args.DeepClone().AsObject(), RequestSafe(prepared.Plan), prepared.ListKey, prepared.Bound, r.Conversation, Now);
                        state = ActionState.Changed;
                        reallyChanged = true;
                    }
                }
                else
                {
                    string? token = null;
                    (string Text, bool IsError)? planned = null;
                    if (r.ListKey is not null)
                    {
                        // The token is issued now, however long the request waited: the list is worked out again, and it runs
                        // only if it is the list that was shown (the same key). For a tool whose list is a second step
                        // (team_env_set replace, doctor_fix), this is its first call again: with nothing left that needs a
                        // second yes, it does what the first approval asked for, and no list is made.
                        var planTurn = new ConciergeTurn(r.Conversation, byPerson: true, remote: false);
                        var call = await ConciergeCallAsync(r.Tool, r.Args.DeepClone().AsObject(), planTurn, actor, ct);
                        var fresh = Issued(planTurn);
                        if (fresh is [var same] && same.Key == r.ListKey) token = same.Token;
                        else
                        {
                            foreach (var f in fresh) _book.Withdraw(f.Token);
                            if (fresh is [var other, ..])
                            {
                                // What was shown is not what would run now: approving the old list must not run the new one.
                                next = new Request(NewId("r"), r.ClientId, r.Client, r.Tool, r.Args.DeepClone().AsObject(), RequestSafe(other.Plan), other.Key, null, r.Conversation, Now);
                                state = ActionState.Changed;
                                reallyChanged = true;
                            }
                            else planned = call; // nothing to do now, refused, or (a second-step tool) done as first approved
                        }
                    }
                    if (planned is { } p)
                    {
                        result = RequestSafe(p.Text);
                        state = p.IsError ? ActionState.Failed : ActionState.Done;
                    }
                    else if (next is null)
                    {
                        // A later turn than the plan's: the token issued there is redeemed here.
                        var turn = new ConciergeTurn(r.Conversation, byPerson: true, remote: false);
                        var (text, isError) = await ExecuteAsync(r, token, turn, actor, ct);
                        result = RequestSafe(text);
                        state = isError ? ActionState.Failed : ActionState.Done;
                        // The run issued a new list (it changed since it was worked out, or a second step needs its own yes): a new request.
                        if (TakeIssued(turn) is [var issued, ..])
                        {
                            next = new Request(NewId("r"), r.ClientId, r.Client, r.Tool, r.Args.DeepClone().AsObject(), RequestSafe(issued.Plan), issued.Key, null, r.Conversation, Now);
                            state = ActionState.Changed;
                            // Redeeming a shown list gave a new one: it changed. Without a list, this was the first look of a
                            // tool whose second step needs its own yes (team_env_set replace, doctor_fix): nothing changed.
                            reallyChanged = r.ListKey is not null;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            next = null;
            state = ActionState.Failed;
            // Stopped by the app closing, mid-run: some of it may have happened.
            result = ct.IsCancellationRequested ? CancelledWhileRunning : "failed: cancelled before it finished";
        }
        catch (Exception e)
        {
            next = null;
            state = ActionState.Failed;
            result = RequestSafe("failed: " + (e is RpcException x ? $"refused ({x.Code}): {x.Message}" : e.Message));
        }

        ActionStatus final;
        lock (_gate)
        {
            try
            {
                if (next is not null)
                {
                    // Attached only while the very client row that asked is active (a re-paired name is another client).
                    bool active;
                    try { active = IsActive(r.ClientId); }
                    catch (Exception) { active = false; } // cannot tell (a database error): treated as voided
                    if (active)
                    {
                        _requests[next.Id] = next;
                        r.NextId = next.Id;
                        result = reallyChanged ? $"the list changed before approval; request {next.Id} shows the new list"
                            : $"needs another approval; request {next.Id} shows exactly what it will do";
                    }
                    else
                    {
                        next = null;
                        state = ActionState.Denied;
                        result = "voided: the client was revoked, or whether it still is could not be checked";
                    }
                }
            }
            finally
            {
                // Always: a request is never left Running.
                Finish(r, state, result);
                final = StatusOf(r);
            }
        }
        try
        {
            audit.Record(actor, "companion." + r.Tool, SafeParams(r.Args), $"approved by {approver} (request {id}): " + state switch
            {
                ActionState.Changed => reallyChanged ? $"the list changed; new request {r.NextId}" : $"needs another approval; new request {r.NextId}",
                ActionState.Done => "done",
                ActionState.Denied => "voided: the client was revoked",
                _ => result.StartsWith("failed", StringComparison.Ordinal) ? result : "failed: " + result,
            });
        }
        catch (Exception e)
        {
            // The request is finished either way; a run on its own task must never fault unobserved.
            Console.Error.WriteLine($"companion: the audit of request {id} could not be written ({e.GetType().Name})");
        }
        Changed();
        return final;
    }

    /// <summary>Cancels approved runs still under way (each ends Failed, audited) and waits for them; later approvals are refused.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        Task[] runs;
        lock (_gate) runs = [.. _runs.Values];
        await _life.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(runs).ConfigureAwait(false); // never faults: each run catches everything
    }

    /// <param name="token">For a list: the token issued at this approval.</param>
    private async Task<(string Text, bool IsError)> ExecuteAsync(Request r, string? token, ConciergeTurn turn, Actor actor, CancellationToken ct)
    {
        // Under the approved actor: the scripts.* calls pass only with the person's approval it carries.
        if (ScriptChatTools.Handles(r.Tool)) return (await _scripts.CallAsync(r.Tool, r.Args.DeepClone().AsObject(), ct), false);
        switch (r.Tool)
        {
            case "git_merge_team":
            {
                var team = await TeamAsync(r.Args, ct);
                var m = await route("git.merge", new JsonObject { ["teamId"] = team.Id, ["repo"] = CompanionTools.Text(r.Args, "repo") }, ct) as JsonObject ?? [];
                var outcome = m["outcome"]?.ToString() ?? "";
                var message = m["message"]?.ToString() ?? "";
                return outcome is "fast-forward" or "merged" or "up-to-date" ? ($"ok: {message}", false) : ($"not done ({outcome}): {message}", true);
            }
            case CompanionTools.NetworkAllow:
            {
                var team = await TeamAsync(r.Args, ct);
                var host = (CompanionTools.Text(r.Args, "host") ?? throw new ArgumentException("'host' is required")).ToLowerInvariant();
                var after = await route("policy.addTeamHost", new JsonObject { ["teamId"] = team.Id, ["host"] = host }, ct);
                return ($"ok: every agent and script of {team.Name} may reach {host} from their next run.\n" + NetworkListText(team.Name, after), false);
            }
            case "backup_restore":
            {
                var backup = CompanionTools.Text(r.Args, "backup") ?? throw new ArgumentException("'backup' is required");
                await route("ops.restore", new JsonObject { ["backup"] = backup, ["confirm"] = true }, ct);
                return ($"ok: backup {backup} is staged; it replaces the app's data when the app restarts.", false);
            }
            default:
            {
                var args = r.Args.DeepClone().AsObject();
                if (token is not null) args["confirm"] = token;
                return await ConciergeCallAsync(r.Tool, args, turn, actor, ct);
            }
        }
    }

    private void Finish(Request r, ActionState state, string? result)
    {
        r.State = state;
        r.Result = result;
        r.FinishedAt = Now;
        r.Finished.TrySetResult();
    }

    /// <summary>Ends what passed <see cref="ActionCap"/> undecided; forgets finished requests after a while. Under the gate.</summary>
    private void Sweep()
    {
        var now = Now;
        foreach (var r in _requests.Values.Where(r => r.State == ActionState.Pending && r.Expires <= now).ToList())
            Finish(r, ActionState.Expired, ExpiredResult);
        foreach (var r in _requests.Values.Where(r => r.FinishedAt is { } at && at + KeepFinished <= now).ToList())
        {
            _requests.Remove(r.Id);
            _runs.Remove(r.Id);
        }
        foreach (var p in _pairings.Values.Where(p => p.Outcome is null && p.Expires <= now).ToList())
        {
            p.Outcome = new PairingOutcome(false, null, null, "expired: the pairing was not approved within five minutes");
            p.Decided.TrySetResult();
        }
        // Approved, but the waiting client never collected its key: undone, so the key (dropped here) can never be used and the name is free.
        foreach (var p in _pairings.Values.Where(p => p.Outcome is { Approved: true } && !p.Handed && p.Expires + CollectGrace <= now).ToList())
        {
            p.Outcome = new PairingOutcome(false, null, null, "expired: the approved pairing was not collected");
            // By the row this pairing made, never by name: a later client of the same name is not touched.
            if (p.ClientId is { } clientId && clients.RevokeId(clientId))
            {
                audit.Record(new Actor(Actor.Host, Actor.LocalUser), "companion.revoke", new JsonObject { ["name"] = p.Name }, "undone: the approved pairing's key was not collected");
                var name = p.Name;
                // Raised off the lock (a handler may call back in).
                ThreadPool.QueueUserWorkItem(_ => Revoked?.Invoke(name));
            }
        }
        foreach (var p in _pairings.Values.Where(p => p.Outcome is not null && p.Expires + KeepFinished <= now).ToList()) _pairings.Remove(p.Id);
    }

    private static ActionStatus StatusOf(Request r) => new(r.Id, r.State, r.Plan, r.Result, r.NextId);

    /// <summary>By the client row's id, never its name: a later client of the same name is another client.</summary>
    private ActionStatus? StatusOf(long clientId, string id)
    {
        lock (_gate)
        {
            Sweep();
            return _requests.TryGetValue(id, out var r) && r.ClientId == clientId ? StatusOf(r) : null;
        }
    }

    /// <summary>Where a request of this client stands; null for another client's (a re-paired name's included) or an unknown id.</summary>
    public ActionStatus? Status(CompanionClient client, string id) => StatusOf(client.Id, id);

    /// <summary>Waits up to <paramref name="max"/> for a request of this client to be decided and, if approved, to finish running.</summary>
    public async Task<ActionStatus?> WaitAsync(CompanionClient client, string id, TimeSpan max, CancellationToken ct)
    {
        Request? r;
        lock (_gate) r = _requests.GetValueOrDefault(id) is { } found && found.ClientId == client.Id ? found : null;
        if (r is null) return null;
        var until = DateTime.UtcNow + max;
        while (StatusOf(client.Id, id) is { State: ActionState.Pending or ActionState.Running } && DateTime.UtcNow < until)
        {
            var left = until - DateTime.UtcNow;
            await Task.WhenAny(r.Finished.Task, Task.Delay(left < TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250), ct));
            ct.ThrowIfCancellationRequested();
        }
        return StatusOf(client.Id, id);
    }

    /// <summary>For tests only: whether a pairing still holds a plain key.</summary>
    internal bool HoldsKey(string id)
    {
        lock (_gate)
        {
            Sweep();
            return _pairings.GetValueOrDefault(id)?.Outcome?.Key is not null;
        }
    }

    /// <summary>For tests only: the key a request's list was worked out from (a request never holds a token).</summary>
    internal string? ListKeyOf(string id)
    {
        lock (_gate) return _requests.GetValueOrDefault(id)?.ListKey;
    }

    /// <summary>For tests only: the companion's own confirmation book.</summary>
    internal ConfirmationBook Book => _book;

    private static string Describe(ActionStatus s) =>
        $"request {s.Id}: {s.State.ToString().ToLowerInvariant()}" +
        (s.State == ActionState.Pending ? " (waiting for the person to approve or deny it in the Yawble window; it stays pending until they do, you cancel it with request_cancel, or the app restarts)"
            : s.State == ActionState.Running ? " (approved; running now)" : "") +
        $"\nplan: {s.Plan}" + (s.Result is { } res ? $"\nresult: {res}" : "") + (s.NextId is { } n ? $"\nthe new request is {n}" : "");

    // ------------------------------------------------------------------ pairing

    /// <summary>A client asks to pair: the window shows the name, level and code; the client shows the same code.</summary>
    public PairingTicket BeginPairing(string name, CompanionLevel level)
    {
        if (!CompanionClientStore.ValidName(name)) throw new RpcException("bad_params", "a client name is lowercase letters, digits and '-', 1 to 32 characters");
        if (!Enum.IsDefined(level)) throw new RpcException("bad_params", "the level is read, act or destructive");
        Pairing p;
        lock (_gate)
        {
            Sweep();
            var pending = _pairings.Values.Where(x => x.Outcome is null).ToList();
            if (pending.Any(x => x.Name == name) || clients.List().Any(c => c.Name == name && c.RevokedAt is null))
                throw new RpcException("exists", $"a client named '{name}' is already paired or waiting; revoke it in the app's Settings first");
            if (pending.Count >= MaxPendingPairings) throw new RpcException("busy", $"the pending-pairings limit is reached: {MaxPendingPairings} pairings already wait for the person; a place frees when one is decided or expires, within {(int)PairingLife.TotalMinutes} minutes");
            var code = new string(RandomNumberGenerator.GetItems<char>(CodeAlphabet, 6));
            p = new Pairing(NewId("p"), name, level, code, Now + PairingLife);
            _pairings[p.Id] = p;
        }
        Changed();
        return new PairingTicket(p.Id, p.Code, p.Expires);
    }

    /// <summary>Waits for the person's decision (or the pairing's expiry). The key is handed to the first waiter only, then forgotten.</summary>
    public async Task<PairingOutcome> WaitPairingAsync(string id, CancellationToken ct)
    {
        Pairing? p;
        lock (_gate) p = _pairings.GetValueOrDefault(id);
        if (p is null) return new PairingOutcome(false, null, null, "unknown pairing");
        while (true)
        {
            lock (_gate)
            {
                Sweep();
                if (p.Outcome is { } o)
                {
                    if (p.Handed) return new PairingOutcome(false, null, null, "already answered");
                    p.Handed = true;
                    p.Outcome = o with { Key = null }; // the plain key now exists only with the client
                    return o;
                }
            }
            // Re-checked at least every quarter second, so an expiry on the clock is noticed.
            await Task.WhenAny(p.Decided.Task, Task.Delay(TimeSpan.FromMilliseconds(250), ct));
            ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// The control endpoint took this approved pairing's key but could not write it to its client: nobody holds the key, so
    /// the row the approval made is revoked (by its id, never by name), audited and announced, and the name may pair again.
    /// </summary>
    public bool PairingUndelivered(string id)
    {
        string name;
        lock (_gate)
        {
            if (!_pairings.TryGetValue(id, out var p) || p.Outcome is not { Approved: true } || !p.Handed || p.ClientId is not { } clientId) return false;
            p.ClientId = null;
            p.Outcome = new PairingOutcome(false, null, null, "undone: the key could not be delivered to the client");
            if (!clients.RevokeId(clientId)) return false;
            audit.Record(new Actor(Actor.Host, Actor.LocalUser), "companion.revoke", new JsonObject { ["name"] = p.Name }, "undone: the approved pairing's key could not be delivered");
            name = p.Name;
        }
        Revoked?.Invoke(name);
        Changed();
        return true;
    }

    /// <summary>The person's decision on a pairing, from the window. The level may only be lowered.</summary>
    public void DecidePairing(string id, bool approve, CompanionLevel? level)
    {
        var by = RefuseUnlessWindow();
        var decider = Actor.Current ?? Actor.Window;
        lock (_gate)
        {
            Sweep();
            if (!_pairings.TryGetValue(id, out var p) || p.Outcome is not null) throw new RpcException("not_found", $"there is no pairing '{id}' waiting");
            if (!approve) p.Outcome = new PairingOutcome(false, null, null, "denied by the person");
            else
            {
                var granted = level ?? p.Level;
                if (!Enum.IsDefined(granted) || granted > p.Level) throw new RpcException("bad_params", "a pairing's level can only be lowered, never raised");
                try
                {
                    var c = clients.Add(p.Name, granted, by, out var key);
                    Supersede(p.Name);
                    p.ClientId = c.Id;
                    p.Outcome = new PairingOutcome(true, key, c.Level, "approved");
                }
                catch (InvalidOperationException e) { throw new RpcException("exists", e.Message); }
            }
            audit.Record(decider, "companion.pair", new JsonObject { ["name"] = p.Name },
                approve ? $"approved ({CompanionLevels.Name(p.Outcome.Level!.Value)})" : "denied");
            p.Decided.TrySetResult();
        }
        Changed();
    }

    /// <summary>
    /// An approved pairing of this name nobody collected is settled now (its key dropped), when the name is revoked or paired
    /// again: its client row may be replaced (even under the same id), so its later sweep must not revoke anything. Under the gate.
    /// </summary>
    private void Supersede(string name)
    {
        foreach (var old in _pairings.Values.Where(x => x.Name == name && x.Outcome is { Approved: true } && !x.Handed))
        {
            old.Outcome = new PairingOutcome(false, null, null, "superseded: the client was revoked or paired again");
            old.ClientId = null;
        }
    }

    // ------------------------------------------------------------------ the window's view

    /// <summary>{clients, pairings (pending), actions (pending or running)}: never a key, a hash or a token.</summary>
    public JsonObject ListForWindow()
    {
        var list = new JsonArray();
        foreach (var c in clients.List())
            list.Add(new JsonObject
            {
                ["name"] = c.Name, ["level"] = CompanionLevels.Name(c.Level), ["pairedAt"] = Iso(c.PairedAt), ["pairedBy"] = c.PairedBy,
                ["lastUsedAt"] = c.LastUsedAt is { } u ? Iso(u) : null, ["revokedAt"] = c.RevokedAt is { } r ? Iso(r) : null,
            });
        var pairings = new JsonArray();
        var actions = new JsonArray();
        lock (_gate)
        {
            Sweep();
            foreach (var p in _pairings.Values.Where(p => p.Outcome is null).OrderBy(p => p.Expires))
                pairings.Add(new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["level"] = CompanionLevels.Name(p.Level), ["code"] = p.Code, ["expires"] = Iso(p.Expires) });
            foreach (var r in _requests.Values.Where(r => r.State is ActionState.Pending or ActionState.Running).OrderBy(r => r.Asked))
                actions.Add(new JsonObject
                {
                    ["id"] = r.Id, ["client"] = r.Client, ["tool"] = r.Tool, ["plan"] = r.Plan, ["asked"] = Iso(r.Asked), ["expires"] = Iso(r.Expires),
                    ["state"] = r.State == ActionState.Running ? "running" : "pending",
                });
        }
        return new JsonObject { ["clients"] = list, ["pairings"] = pairings, ["actions"] = actions };
    }

    /// <summary>Pending pairings plus pending action requests (the window's Needs You); a running one waits for nobody.</summary>
    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                Sweep();
                return _pairings.Values.Count(p => p.Outcome is null) + _requests.Values.Count(r => r.State == ActionState.Pending);
            }
        }
    }

    /// <summary>Revokes a client and voids its pending requests (by client row id: every request of a row no longer active).</summary>
    public bool Revoke(string name)
    {
        var revoked = clients.Revoke(name);
        var active = clients.List().Where(c => c.RevokedAt is null).Select(c => c.Id).ToHashSet();
        lock (_gate)
        {
            Supersede(name);
            foreach (var r in _requests.Values.Where(r => r.State == ActionState.Pending && !active.Contains(r.ClientId)).ToList())
                Finish(r, ActionState.Denied, "voided: the client was revoked");
        }
        if (revoked)
        {
            audit.Record(Actor.Current ?? Actor.Window, "companion.revoke", new JsonObject { ["name"] = name }, "ok");
            Revoked?.Invoke(name);
        }
        Changed();
        return revoked;
    }

    private static string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>The identifying parameters only (never an env value, a title, a body or an instruction).</summary>
    private static JsonObject SafeParams(JsonObject args)
    {
        var o = new JsonObject();
        foreach (var k in new[] { "team", "item", "card", "lane", "repo", "branch", "name", "member", "pr", "fix", "deliverable", "backup", "script", "id" })
            if (args[k] is JsonValue v) o[k] = v.ToString();
        return o;
    }
}
