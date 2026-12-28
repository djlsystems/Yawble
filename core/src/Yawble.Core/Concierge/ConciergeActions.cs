using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Concierge;

/// <summary>
/// One Concierge turn, as its tools see it: the conversation it belongs to, whether a message from the person started it
/// (a watch's follow-up review has none), and whether that message came through the Cloud Link. Captured when the turn
/// begins; the tool calls arrive later through the gateway, where no caller is known.
/// </summary>
public sealed class ConciergeTurn(string conversationId, bool byPerson, bool remote, bool carriesOn = false, bool runsPlan = false)
{
    private static long _last;

    public string ConversationId { get; } = conversationId;
    public bool ByPerson { get; } = byPerson;
    public bool Remote { get; } = remote;
    /// <summary>
    /// True for a turn the app started because a program this chat asked for came to its end (or could not run): the
    /// person's last message was written at this computer, and the turn may ask for the next program of what they
    /// asked for. Every other action still waits for a message from the person.
    /// </summary>
    public bool CarriesOn { get; } = carriesOn && !byPerson && !remote && !runsPlan;
    /// <summary>
    /// True for a turn the app started because the next step of the chat's plan is due: plan_next is the only tool in it
    /// that changes something (<see cref="ConciergePlans"/>).
    /// </summary>
    public bool RunsPlan { get; } = runsPlan && !byPerson && !remote;
    /// <summary>Increases with every turn made: a later turn has a larger one.</summary>
    public long Seq { get; private init; } = Interlocked.Increment(ref _last);

    /// <summary>
    /// Set for the one call the person approved in the app's window (<see cref="ConciergeApprovals"/>): the tool and the
    /// key of the list they were shown. That call runs when it still works out to the same key; nothing else does.
    /// </summary>
    public (string Tool, string Key)? Approved { get; init; }

    /// <summary>Set for the one call the app makes for a recorded step of a plan: that tool, for that team, and nothing else.</summary>
    public PlanCall? Step { get; init; }

    /// <summary>This turn, for the app's own call of a plan's step: the same moment, so its list is as old as the turn.</summary>
    public ConciergeTurn ForStep(PlanCall step) => new(ConversationId, ByPerson, Remote, runsPlan: RunsPlan) { Seq = Seq, Step = step };

    /// <summary>
    /// Why this turn may not use a tool that changes something, or null: the one check for "the person did not write", for
    /// every such tool. <paramref name="activePlan"/>: whether the chat has an active plan; a turn that carries on after a
    /// program's result asks for programs of its own only in a chat without one.
    /// </summary>
    public string? Refuses(string tool, Func<bool> activePlan)
    {
        if (Step is { } step) return step.Tool == tool ? null : ConciergeActions.PlanTurnRefusal(tool);
        if (ByPerson) return null;
        if (RunsPlan) return ConciergeActions.PlanTurnRefusal(tool);
        if (!CarriesOn || !ConciergeTools.CarryOn.Contains(tool)) return ConciergeActions.ReviewRefusal(tool);
        return activePlan() ? ConciergeActions.PlanTurnRefusal(tool) : null;
    }

    /// <summary>A stand-in that can never say yes (the app's template actions, before any turn).</summary>
    public static ConciergeTurn None => new("", byPerson: false, remote: true);
}

/// <summary>
/// What the person said yes to. A destructive tool first returns the exact list and a one-use token; it runs only when
/// called again with that token, for the very same list, in a LATER turn of the SAME conversation that a message from the
/// person started (the person's yes is a new chat message, and a turn is one message's answer; a watch's review turn has
/// no message from them, so it cannot say yes for them), and not over the Cloud Link. If the list changed meanwhile, or
/// the token is tried for another tool or in another conversation, it is void and the new list is shown instead.
/// A token lives <see cref="Life"/>. Shared by every turn of the app (a yes arrives in another turn than the list).
/// The book also remembers the request itself: a call of the same tool for the same list in the same conversation finds its
/// pending entry without the token (<see cref="RedeemPending"/>), because an agent may not keep a tool's answer from one turn
/// to the next; the same rules apply as with the token.
/// </summary>
public sealed class ConfirmationBook(TimeProvider? clock = null)
{
    public static readonly TimeSpan Life = TimeSpan.FromMinutes(10);
    public enum Outcome { Ok, Unknown, SameTurn, Changed, OtherConversation, NotThePerson, Remote }

    private sealed record Pending(string Tool, string Key, ConciergeTurn Turn, DateTimeOffset Expires, string Plan = "", string Arguments = "", string? Scope = null);
    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>A token this book issued, with the tool and the exact list it was shown for.</summary>
    public sealed record IssuedConfirmation(string Token, string Tool, string Plan);

    /// <summary>A list waiting for the person's yes in a conversation: its token, tool, the list and the identifying arguments it was made with.</summary>
    public sealed record PendingConfirmation(string Token, string Tool, string Plan, string Arguments, DateTimeOffset Expires);

    /// <param name="plan">The exact list shown to the person for this token (kept so a caller can show it again).</param>
    /// <param name="arguments">The call's identifying arguments, as text (never a secret value), for <see cref="PendingIn"/>.</param>
    /// <param name="scope">What the list is about (<see cref="ScopeOf"/>: its team and repository), so a changed list voids only the
    /// earlier lists of the same scope (<see cref="RedeemPending"/>).</param>
    public string Issue(ConciergeTurn turn, string tool, string key, string? plan = null, string? arguments = null, string? scope = null)
    {
        var now = _clock.GetUtcNow();
        foreach (var old in _pending.Where(p => p.Value.Expires <= now).Select(p => p.Key).ToList()) _pending.TryRemove(old, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        _pending[token] = new Pending(tool, key, turn, now + Life, plan ?? "", arguments ?? "", scope);
        return token;
    }

    /// <summary>The lists of <paramref name="conversationId"/> still waiting for the person's yes (not expired), oldest first.</summary>
    public IReadOnlyList<PendingConfirmation> PendingIn(string conversationId)
    {
        var now = _clock.GetUtcNow();
        if (conversationId.Length == 0) return [];
        return _pending.Where(p => p.Value.Turn.ConversationId == conversationId && p.Value.Expires > now)
            .OrderBy(p => p.Value.Expires).ThenBy(p => p.Value.Turn.Seq)
            .Select(p => new PendingConfirmation(p.Key, p.Value.Tool, p.Value.Plan, p.Value.Arguments, p.Value.Expires)).ToList();
    }

    /// <summary>
    /// A call without a (known) token: the pending entry of this conversation for the same tool and the same list
    /// (<paramref name="key"/>), redeemed under the rules of <see cref="Redeem"/>. Answers the entry's token too (for SameTurn,
    /// NotThePerson and Remote, where it is kept, so the same list is shown with the same token). With no entry for this list,
    /// the entries of this tool from EARLIER turns of the conversation for the same <paramref name="scope"/> (the same team and
    /// repository, <see cref="ScopeOf"/>) are void (their list is no longer the one asked for: Changed). Those of this very turn
    /// are kept (one call per repository in one turn makes several lists), and so are those for another repository or team: their
    /// list did not change, so the person's yes on it still stands. A tool whose arguments name no repository has its team as its
    /// scope. A null scope (a caller that knows none), or an entry issued without one, voids as before: every earlier entry of the tool.
    /// </summary>
    public (Outcome Outcome, string? Token) RedeemPending(ConciergeTurn turn, string tool, string key, string? scope = null)
    {
        if (turn.ConversationId.Length == 0) return (Outcome.Unknown, null);
        var now = _clock.GetUtcNow();
        var mine = _pending.Where(p => p.Value.Turn.ConversationId == turn.ConversationId && p.Value.Tool == tool).ToList();
        foreach (var old in mine.Where(p => p.Value.Expires <= now)) _pending.TryRemove(old.Key, out _);
        mine = mine.Where(p => p.Value.Expires > now).ToList();
        if (mine.Where(p => p.Value.Key == key).OrderByDescending(p => p.Value.Turn.Seq).Select(p => (KeyValuePair<string, Pending>?)p).FirstOrDefault() is not { } match)
        {
            var changed = false;
            foreach (var old in mine.Where(p => !ReferenceEquals(p.Value.Turn, turn) && p.Value.Turn.Seq < turn.Seq && SameScope(p.Value.Scope, scope)))
                changed |= _pending.TryRemove(old.Key, out _);
            return (changed ? Outcome.Changed : Outcome.Unknown, null);
        }
        return (Redeem(turn, tool, key, match.Key), match.Key);
    }

    private static bool SameScope(string? entry, string? call) => entry is null || call is null || entry == call;

    /// <summary>
    /// The scope of a call for <see cref="RedeemPending"/>: its team and repository, as the tools resolve them (the team's name
    /// trimmed and in any case, the repository "main" when none is named).
    /// </summary>
    public static string ScopeOf(string? team, string? repo)
    {
        static string Norm(string? s, string fallback) => string.IsNullOrWhiteSpace(s) ? fallback : s.Trim().ToLowerInvariant();
        return $"team={Norm(team, "")}\nrepo={Norm(repo, "main")}";
    }

    /// <summary>The tokens issued in <paramref name="turn"/> (that very turn) that are still pending and not expired.</summary>
    public IReadOnlyList<IssuedConfirmation> IssuedIn(ConciergeTurn turn)
    {
        var now = _clock.GetUtcNow();
        return _pending.Where(p => ReferenceEquals(p.Value.Turn, turn) && p.Value.Expires > now)
            .Select(p => new IssuedConfirmation(p.Key, p.Value.Tool, p.Value.Plan)).ToList();
    }

    /// <summary>
    /// The key a pending token was issued for (what its list was worked out from), or null for an unknown or expired one. Two
    /// tokens of one tool with the same key are for the same list: the companion compares them to tell whether a plan changed.
    /// </summary>
    public string? KeyOf(string token) =>
        _pending.TryGetValue(token, out var p) && p.Expires > _clock.GetUtcNow() ? p.Key : null;

    /// <summary>Drops a token nobody will redeem (the companion keeps a list's key, not its token, while the person decides).</summary>
    public void Withdraw(string token) => _pending.TryRemove(token, out _);

    public Outcome Redeem(ConciergeTurn turn, string tool, string key, string token)
    {
        if (!_pending.TryGetValue(token, out var p)) return Outcome.Unknown;
        if (p.Expires <= _clock.GetUtcNow()) { _pending.TryRemove(token, out _); return Outcome.Unknown; }
        if (p.Turn.ConversationId != turn.ConversationId) { _pending.TryRemove(token, out _); return Outcome.OtherConversation; }
        if (p.Tool != tool || p.Key != key) { _pending.TryRemove(token, out _); return Outcome.Changed; }
        if (ReferenceEquals(p.Turn, turn) || turn.Seq <= p.Turn.Seq) return Outcome.SameTurn;
        // Kept in these two cases: the person can still say yes in their own next message at the computer.
        if (!turn.ByPerson) return Outcome.NotThePerson;
        if (turn.Remote) return Outcome.Remote;
        return _pending.TryRemove(token, out _) ? Outcome.Ok : Outcome.Unknown;
    }
}

/// <summary>
/// Runs the person's gh on the host (signed in as they are), for at most <see cref="HostProcess.DefaultTimeout"/>: a gh
/// that runs out of time, or whose caller gives up, is stopped. Tests pass a fake instead.
/// </summary>
public static class HostGh
{
    internal static void PrepareEnvironment(IDictionary<string, string?> environment, string program, Integrations.CliLookupHost host)
    {
        Integrations.CliLookup.ExtendChildPath(environment, program, host);
        environment["GH_PROMPT_DISABLED"] = "1";
    }

    public static async Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(Integrations.CliLookup.StartName("gh")) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = workingDirectory };
        PrepareEnvironment(psi.Environment, psi.FileName, Integrations.CliLookupHost.ForThisComputer);
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi) ?? throw new GitException("gh could not be started");
            p.StandardInput.Close();
            var o = p.StandardOutput.ReadToEndAsync(ct);
            var e = p.StandardError.ReadToEndAsync(ct);
            if (!await HostProcess.WaitOrStopAsync(p, HostProcess.DefaultTimeout, ct))
                return new GitResult(-1, "", $"gh {string.Join(' ', args.Take(2))} did not finish within {HostProcess.DefaultTimeout.TotalSeconds:0} s and was stopped; GitHub may be unreachable");
            return new GitResult(p.ExitCode, (await o).Trim(), (await e).Trim());
        }
        catch (System.ComponentModel.Win32Exception) { return new GitResult(-1, "", Integrations.CliLookup.NotFoundSentence("gh", offerChoosing: false)); }
    }
}

/// <summary>
/// The Concierge's ACTION tools, for the person, who asked or accepted a recommendation: backlog and board
/// actions, git actions on a team's repository through the host, and team settings. Kept in its own file; ConciergeTools only
/// offers and routes. Anything destructive or hard to undo shows its exact list first and needs the person's yes (<see cref="ConfirmationBook"/>).
/// Output never carries a secret: env values are never read back or echoed, remote URLs are redacted.
/// </summary>
public sealed class ConciergeActions(
    BusEngine bus,
    Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui,
    Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> board,
    ConciergeGit git,
    Func<TeamSummary, CancellationToken, Task<IReadOnlyList<ActionRepo>>> repos,
    ConfirmationBook book,
    Func<string, IReadOnlyList<string>, CancellationToken, Task<GitResult>>? gh = null,
    AuditLog? audit = null,
    ConciergeTurn? turn = null,
    HostCliRunner? cli = null)
{
    /// <summary>The turn these tools serve: its conversation, whether the person started it, and whether over the Cloud Link.</summary>
    private readonly ConciergeTurn _turn = turn ?? ConciergeTurn.None;

    /// <summary>The book the lists and the person's yes are kept in.</summary>
    private readonly ConfirmationBook _book = book;

    /// <summary>The same actions for a new turn (the person's yes is a later turn than the list); with <paramref name="book"/>,
    /// bound to that book instead of these actions' own (the companion keeps its own, so neither accepts the other's tokens).</summary>
    public ConciergeActions ForTurn(ConciergeTurn turn, ConfirmationBook? book = null) =>
        new(bus, ui, board, git, repos, book ?? _book, gh, audit, turn, cli)
        {
            HostTasks = HostTasks, Approvals = book is null ? Approvals : null, ReleaseCheck = ReleaseCheck, Os = Os, ReleaseSetupHost = ReleaseSetupHost,
        };

    /// <summary>
    /// Where a list that needs the person's yes waits for their click in the app's window; null: it waits for a yes typed
    /// in the chat only. Never set for another book's actions (a companion client's requests are its own).
    /// </summary>
    public ConciergeApprovals? Approvals { get; set; }

    /// <summary>The lists of a conversation waiting for the person's yes (for the prompt: a turn does not keep earlier turns' tool answers).</summary>
    public IReadOnlyList<ConfirmationBook.PendingConfirmation> PendingIn(string conversationId) => _book.PendingIn(conversationId);

    /// <summary>The teams' host tasks (host_task_list / run / status), set by the app when this computer has them; null: none.</summary>
    public ConciergeHostTasks? HostTasks { get; set; }

    /// <summary>
    /// The last step of release_computer_setup: runs the team's check and posts its checklist (team id, platform). Set by
    /// the app (CoreServices.BindActionsToConcierge); null: the setup is not offered.
    /// </summary>
    public Func<string, string, CancellationToken, Task>? ReleaseCheck { get; set; }

    /// <summary>This computer's OS, which gives the release platform (tests set another).</summary>
    public Func<Policy.TargetOs> Os { get; set; } = () => Policy.TargetOsExtensions.Host;

    /// <summary>What release_computer_setup reads and changes; null: the app's own (<see cref="ConciergeReleaseSetup.Host"/>). Tests give a fake.</summary>
    public Tasks.IReleaseSetupHost? ReleaseSetupHost { get; set; }

    /// <summary>The release computer setup for this computer, or null when it is not available here (no host tasks, no check).</summary>
    public Tasks.ReleaseComputerSetup? ReleaseSetup()
    {
        if (ReleaseCheck is not { } check) return null;
        var host = ReleaseSetupHost ?? (HostTasks is { } tasks ? new ConciergeReleaseSetup.Host(bus, ui, tasks.Service, repos) : null);
        return host is null ? null : new Tasks.ReleaseComputerSetup(host, check);
    }

    /// <summary>
    /// What a turn started through the Cloud Link may not do unless its viewer has full access (git deletes and anything
    /// hard to undo). Remote viewers keep the read tools and the backlog and board actions.
    /// </summary>
    public static readonly IReadOnlyList<string> LocalOnly =
    [
        "git_branches_delete", "git_branch_realign", RestartTool, RestoreTool, BackupDeleteTool, "git_prune", "git_push_branch", "git_sync_branch", "git_pr_open", "git_pr_merge", "git_checkout_update",
        "team_archive", "team_delete", "team_env_set", "doctor_fix",
    ];

    /// <summary>Start a member's branch again from the base branch, put the old branch back, and delete a backup.</summary>
    public const string RestartTool = "git_branch_restart", RestoreTool = "git_branch_restore", BackupDeleteTool = "git_branch_backup_delete";

    /// <summary>The refusal a turn not started at this computer's window gets, naming the tool and why.</summary>
    public static string RemoteRefusal(string tool) =>
        $"refused: {tool} is only for the person at this computer, not over the Cloud Link (this conversation's message did not come from the app's window here: " +
        "it came through the Cloud Link, or from somewhere not known to be the person at the computer). " +
        "Nothing was changed and no list was made. Tell the person they can do it on the computer itself, or turn on 'Concierge actions' in Settings › Cloud Link on the computer to allow it from the cloud; " +
        "from here you can still read everything and use the backlog and board actions.";

    /// <summary>The refusal a turn the person did not start (a watch's review of updates) gets for every action.</summary>
    public static string ReviewRefusal(string tool) =>
        $"refused: {tool} was not run: this turn was not started by a message from the person (it reviews updates that arrived), and actions run only when the person asks. " +
        "Nothing was changed. Tell them what you found and recommend the next step; they can ask for it in their next message.";

    /// <summary>The refusal every action but plan_next gets in a turn the app started while the chat has a plan.</summary>
    public static string PlanTurnRefusal(string tool) =>
        $"refused: {tool} was not run: the person did not start this turn, and this chat has a plan they agreed to, so the only thing that may be done is the plan's next step, " +
        "exactly as recorded (plan_next). Nothing was changed. If something else is needed, tell them; they can ask for it in their next message.";

    /// <summary>The activity log these actions write to, if any.</summary>
    internal AuditLog? Audit => audit;

    /// <summary>The Reply in Needs you (bus.replyBlocked) and the bell's x (alerts.dismiss), as the person's own buttons do them.</summary>
    public const string BlockedReplyTool = "blocked_reply", AlertDismissTool = "alert_dismiss";

    public static readonly IReadOnlyList<string> ToolNames =
    [
        "backlog_edit", "backlog_ready", "backlog_dispatch", "backlog_archive", "backlog_restore", "board_move", "board_comment", BlockedReplyTool, AlertDismissTool,
        "git_branches_delete", "git_branch_realign", RestartTool, RestoreTool, BackupDeleteTool, "git_prune", "git_push_branch", "git_sync_branch", "git_pr_open", "git_pr_merge", "git_checkout_update",
        "team_archive", "team_unarchive", "team_delete", "team_env_set", "team_agent_change", "doctor_fix", "folder_request",
    ];

    /// <summary>Null when <paramref name="name"/> is not one of these tools.</summary>
    public async Task<string?> TryCallAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (!ToolNames.Contains(name)) return null;
        string outcome = "ok";
        try
        {
            // Every action needs the person's own message; the local-only ones also need it to come from this computer's window.
            // No tool here is one a turn that carries on may use, so whether the chat has a plan does not matter.
            if (_turn.Refuses(name, () => true) is { } refusal) throw new ArgumentException(refusal);
            if (_turn.Remote && LocalOnly.Contains(name)) throw new ArgumentException(RemoteRefusal(name));
            var text = await CallAsync(name, new RpcArgs(args, ArgErrors.Tool), ct);
            outcome = text.StartsWith("NOT DONE", StringComparison.Ordinal) ? "awaiting the person's yes" : "ok";
            return text;
        }
        catch (Exception e) when (e is ArgumentException or RpcException or BusRefusal)
        {
            outcome = "refused: " + e.Message;
            throw;
        }
        finally
        {
            audit?.Record(Actor.Current ?? new Actor(Actor.Concierge, Actor.LocalUser), "concierge." + name, SafeParams(args), outcome);
        }
    }

    /// <summary>The identifying parameters only (never an env value).</summary>
    private static JsonObject SafeParams(JsonObject args)
    {
        var o = new JsonObject();
        foreach (var k in new[] { "team", "item", "card", "lane", "deliverable", "kind", "id", "repo", "branch", "name", "member", "backup", "pr", "fix" })
            if (args[k] is JsonValue v) o[k] = v.ToString();
        return o;
    }

    private async Task<string> CallAsync(string name, RpcArgs args, CancellationToken ct)
    {
        switch (name)
        {
            case "backlog_edit":
            {
                // Body and team: absent or null keeps the old value, blank text ("") empties the body and clears the team.
                // A blank team is not looked up: there is no team to resolve. Type: absent or null keeps it, else one of the types.
                var id = ItemId(args);
                var body = EditedText(args, "body");
                var type = ConciergeTools.GivenBacklogType(args);
                var team = EditedText(args, "team") is { } t ? (t.Length == 0 ? "" : (await TeamAsync(t, ct)).Name) : null;
                var p = new JsonObject { ["id"] = id, ["title"] = args.OptText("title", trim: false), ["body"] = body, ["team"] = team, ["type"] = type };
                if (p["title"] is null && p["body"] is null && p["team"] is null && p["type"] is null) throw new ArgumentException("give a new title, body, team or type");
                return $"ok: edited {Label(await board("backlog.edit", p, ct))}.";
            }
            case "backlog_ready":
                return $"ok: {Label(await board("backlog.edit", new JsonObject { ["id"] = ItemId(args), ["state"] = "ready" }, ct))} is ready to dispatch.";
            case "backlog_archive":
                return $"ok: archived {Label(await board("backlog.archive", new JsonObject { ["id"] = ItemId(args) }, ct))} (backlog_restore brings it back).";
            case "backlog_restore":
                return $"ok: restored {Label(await board("backlog.restore", new JsonObject { ["id"] = ItemId(args) }, ct))}.";
            case "backlog_dispatch":
            {
                var id = ItemId(args);
                if (args.OptText("new_team", trim: false) is { } fresh)
                {
                    var n = await board("backlog.dispatchNew", new JsonObject { ["id"] = id, ["name"] = fresh, ["managerCli"] = args.OptText("manager_cli", trim: false),
                        ["repoPath"] = args.OptText("repo_path", trim: false), ["repoUrl"] = args.OptText("repo_url", trim: false) }, ct);
                    return $"ok: made team {fresh} and dispatched {Label(n)} to its Manager.";
                }
                var team = await TeamAsync(args.Text("team", trim: false), ct);
                var r = await board("backlog.dispatch", new JsonObject { ["id"] = id, ["teamId"] = team.Id, ["again"] = args.Flag("again", fromText: true) }, ct);
                if (_turn.Step is { } step) step.Deliverable = ConciergeIds.Number(r?["dispatchedDeliverable"]);
                return $"ok: dispatched {Label(r)} to the Manager of {team.Name}. It runs when a slot is free.";
            }
            case "board_move":
            {
                var lane = args.Text("lane", trim: false);
                await board("board.move", new JsonObject { ["id"] = Long(args, "card") ?? throw new ArgumentException("'card' is required"), ["lane"] = lane, ["note"] = args.OptText("note", trim: false) }, ct);
                return $"ok: card {args["card"]} moved to {lane}; the team's Manager is told.";
            }
            case "board_comment":
                await board("board.comment", new JsonObject { ["id"] = Long(args, "card") ?? throw new ArgumentException("'card' is required"), ["text"] = args.Text("text", trim: false) }, ct);
                return $"ok: commented on card {args["card"]}; the team's Manager is told.";
            case BlockedReplyTool:
            {
                var team = await TeamAsync(args.Text("team", trim: false), ct);
                var deliverable = Long(args, "deliverable") ?? throw new ArgumentException("'deliverable' is required");
                var r = await ui("bus.replyBlocked", new JsonObject { ["teamId"] = team.Id, ["deliverable"] = deliverable, ["text"] = args.Text("text", trim: false) }, ct);
                return $"ok: replied in deliverable {deliverable} of {team.Name} (message {r?["seq"]}); its Manager is told.";
            }
            case AlertDismissTool:
            {
                var kind = args.Text("kind", trim: true);
                if (!BusStore.DismissableKinds.Contains(kind))
                    throw new ArgumentException($"refused: a notification of kind '{kind}' cannot be dismissed (only {string.Join(", ", BusStore.DismissableKinds)}); it is answered in the app's window. Nothing was changed.");
                // The id as needs_you says it (a uid, an identifier) or as the bell holds it: the bell's own whole-number form is read.
                var id = NeedsYouIds.Raw(kind, Long(args, "id")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? args.Text("id", trim: true), await bus.TeamKeysForScreenAsync(ct));
                // The bell's own fingerprint, so the dismissal hides the row exactly as its x does (until the row changes).
                var overview = await ui("app.overview", null, ct) as JsonObject;
                var row = (overview?["alerts"] as JsonArray ?? []).OfType<JsonObject>()
                    .FirstOrDefault(a => a["kind"]?.ToString() == kind && a["id"]?.ToString() == id);
                await ui("alerts.dismiss", new JsonObject { ["kind"] = kind, ["id"] = id, ["fingerprint"] = row?["fingerprint"]?.ToString() ?? "" }, ct);
                if (Ui.Routes.OverviewRoutes.IsInfo(kind))
                    return $"ok: removed the {kind} notification {id}, also from the Teams page; it does not come back. Nothing was approved, denied or answered.";
                return kind == "question"
                    ? $"ok: closed question {id} as obsolete (nobody was woken, nothing was answered)."
                    : $"ok: dismissed the {kind} notification {id}; it is hidden until it changes. Nothing was approved, denied or answered.";
            }

            case "git_branches_delete":
            {
                var (team, repo) = await RepoAsync(args, ct);
                // Each deleted branch's commits are recorded, so the commit view still opens them.
                var plan = await git.PlanDeleteAsync(repo, List(args, "branches"), List(args, "unmerged_ok"), args.Flag("remote", fromText: true), ct,
                    deleted: bus.Repos is { } teamRepos ? (b, sha, token) => teamRepos.RecordBranchDeletedAsync(team.Id, team.Name, repo.Path, repo.BaseBranch, b, sha, token) : null);
                return await ConfirmedAsync(name, args, $"Delete these branches in {team.Name}:\n{plan.Text}", plan.Key, plan.Empty, plan.Run, ct);
            }
            case "git_branch_realign":
                return await RealignAsync(args, ct);
            case RestartTool or RestoreTool or BackupDeleteTool:
                return await RestartAsync(name, args, ct);
            case "git_prune":
            {
                var (team, repo) = await RepoAsync(args, ct);
                var plan = await git.PlanPruneAsync(repo, ct);
                return await ConfirmedAsync(name, args, $"Prune in {team.Name}:\n{plan.Text}", plan.Key, plan.Empty, plan.Run, ct);
            }
            case "git_push_branch":
            {
                var (team, repo) = await RepoAsync(args, ct);
                return $"ok: {team.Name}/{repo.Name}: " + await git.PushBranchAsync(repo, args.Text("branch", trim: false), ct);
            }
            case "git_sync_branch":
            {
                var (team, repo) = await RepoAsync(args, ct);
                return $"ok: {team.Name}/{repo.Name}: " + await git.SyncBranchAsync(repo, args.Text("branch", trim: false), ct);
            }
            case "git_pr_open":
            {
                var (team, repo) = await RepoAsync(args, ct);
                var prs = await PullRequestsAsync(team, repo, ct);
                var branch = args.Text("branch", trim: false);
                var r = await prs.OpenAsync(repo.Path, branch, repo.BaseBranch, args.Text("title", trim: false), args.OptText("body", trim: false) ?? "", ct);
                // The person asked for it by hand, so it opens; a repository set to never is only noted.
                var never = bus.Repos?.NoPullRequests(team.Id, repo.Name) == true
                    ? $" (note: {team.Name}'s {NeverLabel(repo.Name)} is set to Pull requests: never; the team merges into {repo.BaseBranch} directly)"
                    : "";
                return $"ok: opened a pull request on {RepoProviders.Label(prs.Kind)} for {branch} into {repo.BaseBranch}: {(never.Length == 0 ? r : r.TrimEnd() + never)}";
            }
            case "git_pr_merge":
            {
                var (team, repo) = await RepoAsync(args, ct);
                var prs = await PullRequestsAsync(team, repo, ct);
                var pr = Long(args, "pr") ?? throw new ArgumentException("'pr' is required");
                var v = await prs.ViewAsync(repo.Path, pr, ct);
                if (!v.Open) throw new ArgumentException($"pull request {pr} is not open; nothing to merge");
                if (v.Base != repo.BaseBranch) throw new ArgumentException($"pull request {pr} targets {v.Base}, not {repo.BaseBranch}; refused");
                var text = $"Merge pull request #{pr} on {RepoProviders.Label(prs.Kind)}: \"{v.Title}\" ({v.Head} into {v.Base}) in {team.Name}. A merged pull request cannot simply be undone.";
                return await ConfirmedAsync(name, args, text, $"{prs.Kind}\n{v.Key}", false, async token =>
                {
                    var merged = "merged: " + await prs.MergeAsync(repo.Path, pr, token);
                    // The merge is done whatever happens to the checkout: its update only adds a line.
                    return merged.TrimEnd() + " " + await CheckoutLineAsync(team, repo, token);
                }, ct);
            }
            case "git_checkout_update":
            {
                var (team, repo) = await RepoAsync(args, ct);
                var teamRepos = bus.Repos ?? throw new ArgumentException("this app has no team repositories");
                var r = await teamRepos.CheckoutUpdateAsync(team.Id, team.Name, repo.Path, repo.BaseBranch, ct);
                if (r.Outcome is "refused" or "fetch-failed") throw new ArgumentException($"{team.Name}/{repo.Name}: checkout not updated: {r.Message}");
                return $"ok: {team.Name}/{repo.Name}: {r.Message}";
            }

            case "team_archive":
            {
                var team = await TeamAsync(args.Text("team", trim: false), ct);
                var text = $"Archive team {team.Name}: {team.Running} running, {team.Queued} queued, {team.MembersText}. It stops taking work and leaves the lists; team_unarchive brings it back.";
                return await ConfirmedAsync(name, args, text, $"{team.Id}:{team.Name}:{team.Running}:{team.Queued}", false, async token =>
                {
                    await ui("teams.archive", new JsonObject { ["teamId"] = team.Id }, token);
                    return $"archived {team.Name}.";
                }, ct);
            }
            case "team_unarchive":
            {
                var team = await TeamAsync(args.Text("team", trim: false), ct);
                await ui("teams.unarchive", new JsonObject { ["teamId"] = team.Id }, ct);
                return $"ok: {team.Name} is back.";
            }
            case "team_delete":
            {
                var team = await TeamAsync(args.Text("team", trim: false), ct);
                var text = $"DELETE team {team.Name} ({team.MembersText}, its messages and cards). This cannot be undone; its repository folder is left on this computer.";
                return await ConfirmedAsync(name, args, text, $"{team.Id}:{team.Name}", false, async token =>
                {
                    await ui("teams.delete", new JsonObject { ["teamId"] = team.Id, ["confirm"] = team.Name }, token);
                    return $"deleted {team.Name}.";
                }, ct);
            }
            case "team_env_set":
                return await EnvSetAsync(args, ct);
            case "doctor_fix":
                return await DoctorFixAsync(args, ct);
            case "team_agent_change":
            {
                var team = await TeamAsync(args.Text("team", trim: false), ct);
                var memberName = args.Text("member", trim: false);
                var member = (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member).FirstOrDefault(m => string.Equals(m.Name, memberName, StringComparison.OrdinalIgnoreCase))
                             ?? throw new ArgumentException($"{team.Name} has no member '{memberName}'");
                var cli = args.OptText("cli", trim: false) ?? member.Cli;
                var model = args.OptText("model", trim: false) ?? (cli == member.Cli ? member.Model : "");
                await ui("members.update", new JsonObject { ["memberId"] = member.Id, ["cli"] = cli, ["instructions"] = member.Instructions, ["model"] = model,
                    ["credential"] = cli == member.Cli ? member.Credential : "default" }, ct);
                return $"ok: {team.Name}/{member.Name} now uses {cli}{(model.Length > 0 ? $" ({model})" : "")}; it applies from its next run.";
            }
            case "folder_request":
            {
                // Only raises the ask: the person answers it in Needs you, and chooses there whom the approval covers.
                var team = await TeamAsync(args.Text("team", trim: false), ct);
                var asks = bus.FolderAsks ?? throw new ArgumentException("folder requests are not available on this computer");
                return await asks.RequestFromConciergeAsync(team.Name, args.OptText("member", trim: false), args.Text("path", trim: false), args.Text("access", trim: false), args.Text("reason", trim: false), ct);
            }
        }
        throw new ArgumentException($"unknown tool: {name}");
    }

    // ------------------------------------------------------------------ confirm flow

    /// <summary>
    /// The same confirmation flow for a tool outside these actions (the script tools, the goal tools): the first call shows
    /// <paramref name="plan"/> with a token; only a call with that token, for the same <paramref name="key"/>, in a later turn of
    /// this conversation started by the person at this computer runs <paramref name="run"/>. Answers "NOT DONE ..." or "ok: ...".
    /// </summary>
    public Task<string> ConfirmAsync(string tool, JsonObject args, string plan, string key, Func<CancellationToken, Task<string>> run, CancellationToken ct) =>
        ConfirmedAsync(tool, new RpcArgs(args, ArgErrors.Tool), plan, key, false, run, ct);

    private async Task<string> ConfirmedAsync(string tool, RpcArgs args, string plan, string key, bool empty, Func<CancellationToken, Task<string>> run, CancellationToken ct)
    {
        if (empty) return "nothing to do:\n" + plan;
        key = Hash(key);
        var scope = ConfirmationBook.ScopeOf(args.OptText("team", trim: false), args.OptText("repo", trim: false));
        string Issue() => _book.Issue(_turn, tool, key, plan, ArgumentsText(args.Object!), scope);
        string Shown(string tool, string plan, string token, string? why) => Show(tool, args, plan, key, token, why);
        if (_turn.Approved is { } approved)
        {
            // The person's click in the window: this very call, for the list they were shown. A list that moved on waits again.
            if (approved.Tool == tool && approved.Key == key) return "ok: " + await run(ct);
            return _turn.Step is null ? Shown(tool, plan, Issue(), ListChanged) : Show(tool, args, plan, key, null, ListChanged);
        }
        // A plan's step only raises the request, whoever's turn it is: no earlier yes, and none in this message, is taken here.
        if (_turn.Step is not null) return Show(tool, args, plan, key, null, null);
        string? why = null;
        if (args.OptText("confirm", trim: false) is { } token)
        {
            switch (_book.Redeem(_turn, tool, key, token))
            {
                case ConfirmationBook.Outcome.Ok:
                    Approvals?.Close(_turn.ConversationId, tool, key);
                    return "ok: " + await run(ct);
                case ConfirmationBook.Outcome.SameTurn:
                    throw new ArgumentException(NotYet);
                case ConfirmationBook.Outcome.NotThePerson:
                    throw new ArgumentException(NotThePerson);
                case ConfirmationBook.Outcome.Remote:
                    throw new ArgumentException(RemoteRefusal(tool));
                case ConfirmationBook.Outcome.Changed:
                    return Shown(tool, plan, Issue(), ListChanged);
                case ConfirmationBook.Outcome.OtherConversation:
                    return Shown(tool, plan, Issue(), "That confirmation was made in another conversation, so it does not apply here (and is void now).");
            }
            why = "That confirmation is unknown or expired.";
        }
        // No token, or one the book does not know (an agent may lose a tool's answer between turns): the book remembers the
        // request, so the same list in this conversation is found by itself, under the same rules as its token.
        var (outcome, pending) = _book.RedeemPending(_turn, tool, key, scope);
        switch (outcome)
        {
            case ConfirmationBook.Outcome.Ok:
                Approvals?.Close(_turn.ConversationId, tool, key);
                return "ok: " + await run(ct);
            case ConfirmationBook.Outcome.SameTurn:
                // Shown again with the same token: calls repeated in one turn never pile up lists.
                return Shown(tool, plan, pending!, null);
            case ConfirmationBook.Outcome.NotThePerson:
                throw new ArgumentException(NotThePerson);
            case ConfirmationBook.Outcome.Remote:
                throw new ArgumentException(RemoteRefusal(tool));
            case ConfirmationBook.Outcome.Changed:
                return Shown(tool, plan, Issue(), ListChanged);
        }
        return Shown(tool, plan, Issue(), why);
    }

    private const string NotYet = "refused: the person has not said yes yet. Show them the list, end your turn, and call again only after they answer yes in chat.";
    private const string NotThePerson = "refused: this turn was not started by a message from the person (it reviews updates that arrived), so it cannot take their yes. " +
                                        "Show them the list again if needed, and call again only after they answer yes in chat.";
    private const string ListChanged = "THE LIST CHANGED since it was shown, so the earlier yes does not apply.";

    /// <summary>
    /// The answer for a list that waits for the person. In a turn the person started at this computer it becomes a request
    /// in the app's window, answered with one click; anywhere else it waits for a yes typed in the chat. A plan's step always
    /// becomes a request in the window, and has no token: the chat's yes to it goes through plan_next.
    /// </summary>
    private string Show(string tool, RpcArgs args, string plan, string key, string? token, string? why)
    {
        if (_turn.Step is { } step)
        {
            if (Approvals is not { } window || _turn.Remote) throw new ArgumentException($"refused: {tool} needs the person's click, and requests cannot be shown in the window now. Nothing was changed.");
            step.Request = window.Request(_turn.ConversationId, tool, args.Object!, plan, key, null, args.OptText("team", trim: false));
            return $"NOT DONE. {(why is null ? "" : why + " ")}A request for the person's approval now waits in the app's window, under the bell and above the chat (request {step.Request}):\n{plan}\n" +
                   "Tell the person in a sentence or two what it will do and that it waits there for their click; then end your turn.";
        }
        if (Approvals is not { } approvals || !_turn.ByPerson || _turn.Remote || _turn.ConversationId.Length == 0) return ShownInChat(tool, plan, token!, why);
        var id = approvals.Request(_turn.ConversationId, tool, args.Object!, plan, key, token, args.OptText("team", trim: false));
        return $"NOT DONE. {(why is null ? "" : why + " ")}A request for the person's approval now waits in the app's window, under the bell and above the chat " +
               $"(request {id}), with Approve and Don't approve:\n{plan}\n" +
               "Tell the person in a sentence or two what it will do and that it waits there for their click. Do not ask them to type yes, and do not show the " +
               "whole list again unless it is short. When they decide, the app posts the outcome in this chat and gives you a turn to carry on with what they " +
               $"asked for, so say what comes next. Do not call {tool} again for this meanwhile (if they type yes anyway, call it again with the same arguments).";
    }

    private static string ShownInChat(string tool, string plan, string token, string? why) =>
        $"NOT DONE. {(why is null ? "" : why + " ")}Show the person exactly this and ask them to say yes in chat:\n{plan}\n" +
        $"The app remembers this request. Only after they answer yes in their NEXT message, call {tool} again with the same arguments (confirm=\"{token}\" if you have it). " +
        "Do not run it before; do not ask for a yes on a different list.";

    /// <summary>The arguments that say what a call is for (never a value such as an env variable's), as "name=value" text, for the prompt's pending list.</summary>
    private static string ArgumentsText(JsonObject args)
    {
        string[] keys = ["team", "repo", "branches", "unmerged_ok", "remote", "member", "backup", "pr", "fix", "name", "item", "card", "id", "remove"];
        var parts = new List<string>();
        foreach (var k in keys)
            if (args[k] is JsonNode n && n.ToString() is { Length: > 0 } s)
                parts.Add($"{k}={(s.Length > 300 ? s[..300] + "…" : s)}");
        return string.Join(", ", parts);
    }

    /// <summary>
    /// Runs one doctor fix (Settings > Health) when the person asks. The first call never runs a fix that removes or archives
    /// (the doctor answers needsConfirm): it shows what it would do with a token, and only the person's yes in a later turn runs it.
    /// </summary>
    private async Task<string> DoctorFixAsync(RpcArgs args, CancellationToken ct)
    {
        var fix = args.Text("fix", trim: false).Trim();
        var probe = await ui("ops.doctorFix", new JsonObject { ["fix"] = fix }, ct) as JsonObject
                    ?? throw new ArgumentException("the health fixes are not available from here; the person can use Settings > Health");
        var message = probe["message"]?.GetValue<string>() ?? "";
        if (probe["needsConfirm"]?.GetValue<bool>() != true)
            return probe["done"]?.GetValue<bool>() == true ? $"ok: {message}" : $"not done: {message}";
        // The yes is bound to exactly what was shown: the fix id plus its targets (the credential keys, the team), sorted, as
        // branch deletes are bound to SHAs. A list that grew or shrank since the yes gives another key, so the yes is void.
        var targets = Targets(probe);
        var plan = $"Run the health fix {fix}: {message}";
        try
        {
            return await ConfirmedAsync("doctor_fix", args, plan, DoctorFixKey(fix, targets, message), false, async token =>
            {
                var p = new JsonObject { ["fix"] = fix, ["confirm"] = true };
                if (targets is not null) p["expect"] = new JsonArray(targets.Select(t => (JsonNode?)t).ToArray());
                var r = await ui("ops.doctorFix", p, token) as JsonObject;
                // The list moved between this call's look and the run (the doctor removed nothing): ask again on the new list.
                if (r?["changed"]?.GetValue<bool>() == true) throw new DoctorListChanged(r);
                return r?["message"]?.GetValue<string>() ?? "the fix ran.";
            }, ct);
        }
        catch (DoctorListChanged changed)
        {
            var text = changed.Result["message"]?.GetValue<string>() ?? "";
            var key = Hash(DoctorFixKey(fix, Targets(changed.Result), text));
            var shown = $"Run the health fix {fix}: {text}";
            return Show("doctor_fix", args, shown, key, _book.Issue(_turn, "doctor_fix", key, shown),
                "THE LIST CHANGED since it was shown, so the earlier yes does not apply.");
        }
    }

    /// <summary>
    /// git_branch_realign: sets the team repository's and origin's copy of a member's branch to its clone's commit (a
    /// forced update). The first call shows old and new commit and a token; the run, after the person's yes, checks they are
    /// still the ones shown. Refused while the member runs or has an interactive session, at either call; the run goes
    /// through the Git dialog's route, which also asks the terminal itself.
    /// </summary>
    private async Task<string> RealignAsync(RpcArgs args, CancellationToken ct)
    {
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        var teamRepos = bus.Repos ?? throw new ArgumentException("this app has no team repositories");
        var memberName = args.Text("member", trim: false);
        var member = (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member).FirstOrDefault(m => string.Equals(m.Name, memberName.Trim(), StringComparison.OrdinalIgnoreCase))
                     ?? throw new ArgumentException($"{team.Name} has no member '{memberName}'");
        var repoName = args.OptText("repo", trim: false);
        Task<string?> Running(CancellationToken token) => bus.MemberBusyWhyAsync(member.Id, token);
        try
        {
            var plan = await teamRepos.GitBranchRealignAsync(team.Id, team.Name, repoName, member.Name, Running, planOnly: true, ct: ct);
            if (!plan.Planned) return "nothing to do: " + plan.Message;
            var text = $"Realign in {team.Name} (a forced update; the old commit is recorded so it can be restored):\n- {plan.Message}";
            var key = $"{team.Id}:{plan.Repo}:{plan.Branch}:{plan.OldSha}:{plan.NewSha}:{plan.OriginOldSha}";
            return await ConfirmedAsync("git_branch_realign", args, text, key, false, async token =>
            {
                var done = await GitRouteAsync("git.branchRealign", new JsonObject
                {
                    ["teamId"] = team.Id, ["repo"] = repoName, ["member"] = member.Name, ["expectOld"] = plan.OldSha ?? "", ["expectNew"] = plan.NewSha,
                }, token);
                return done["message"]?.GetValue<string>() ?? throw new ArgumentException("the realign answered nothing; look at git_tidy_plan for where the branch is now");
            }, ct);
        }
        catch (TeamGitRefusal e)
        {
            throw new ArgumentException("refused: " + e.Message);
        }
    }

    /// <summary>One of the Git dialog's routes; its refusal is this tool's refusal, in its own words.</summary>
    private async Task<JsonObject> GitRouteAsync(string method, JsonObject p, CancellationToken ct)
    {
        try
        {
            return await ui(method, p, ct) as JsonObject ?? throw new ArgumentException($"{method} answered nothing");
        }
        catch (RpcException e)
        {
            throw new ArgumentException("refused: " + e.Message);
        }
    }

    /// <summary>
    /// git_branch_restart, git_branch_restore and git_branch_backup_delete, through the Git dialog's routes (which refuse while the
    /// member runs or its terminal is open). The first call shows the route's whole plan; the person's yes is bound to the route's
    /// token, a hash of every fact in that plan. A plan that changed, at either moment, is shown again and nothing happens.
    /// </summary>
    private async Task<string> RestartAsync(string tool, RpcArgs args, CancellationToken ct)
    {
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        var method = tool switch { RestartTool => "git.branchRestart", RestoreTool => "git.branchRestore", _ => "git.branchBackupDelete" };
        var asked = tool == RestartTool
            ? new JsonObject { ["teamId"] = team.Id, ["repo"] = args.OptText("repo", trim: false), ["member"] = args.Text("member", trim: false) }
            : new JsonObject { ["teamId"] = team.Id, ["backupId"] = args.Text("backup", trim: false) };
        var first = await GitRouteAsync(method, asked.DeepClone().AsObject(), ct);
        var (text, token) = RestartPlanText(tool, team.Name, first);
        try
        {
            return await ConfirmedAsync(tool, args, text, $"{team.Id}:{token}", false, async cancel =>
            {
                var call = asked.DeepClone().AsObject();
                call["confirm"] = token;
                var done = await GitRouteAsync(method, call, cancel);
                if (done["stale"]?.GetValue<bool>() == true) throw new RestartPlanChanged(done);
                var result = done["result"] as JsonObject;
                var message = result?["message"]?.GetValue<string>() ?? throw new ArgumentException($"{method} did not say what it did; look at git_branch_backups");
                return result["finished"]?.GetValue<bool>() == false ? "NOT FINISHED. " + message : message;
            }, ct);
        }
        catch (RestartPlanChanged changed)
        {
            // It moved between this call's look and the action (which did nothing): ask again on the new plan.
            var (now, newToken) = RestartPlanText(tool, team.Name, changed.Answer);
            var key = Hash($"{team.Id}:{newToken}");
            var scope = ConfirmationBook.ScopeOf(args.OptText("team", trim: false), args.OptText("repo", trim: false));
            return Show(tool, args, now, key, _book.Issue(_turn, tool, key, now, ArgumentsText(args.Object!), scope), ListChanged);
        }
    }

    /// <summary>The route's plan as the person is shown it: its own sentences, then the commits it lists. With the route's token.</summary>
    private static (string Text, string Token) RestartPlanText(string tool, string team, JsonObject answer)
    {
        if (answer["plan"] is not JsonObject plan || plan["text"]?.GetValue<string>() is not { } said || answer["token"]?.GetValue<string>() is not { } token)
            throw new ArgumentException("the plan could not be made (check not run). Nothing was changed.");
        var sb = new StringBuilder($"In {team}: {said}");
        var lost = (plan["lostCommits"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (lost.Count > 0)
        {
            sb.Append(tool == RestoreTool ? "\nCommits made since that would no longer be on the branch:" : "\nCommits that would no longer be on the branch:");
            foreach (var c in lost)
            {
                var sha = c["sha"]?.GetValue<string>() ?? "";
                sb.Append($"\n- {sha[..Math.Min(12, sha.Length)]} {PushRefusal.OneLine(ConciergeReadTools.Scrub(c["subject"]?.GetValue<string>() ?? ""), 200)}");
            }
            if (plan["lostCount"]?.GetValue<int>() is { } count && count > lost.Count) sb.Append($"\n- and {count - lost.Count} more");
        }
        return (sb.ToString(), token);
    }

    private sealed class RestartPlanChanged(JsonObject answer) : Exception
    {
        public JsonObject Answer { get; } = answer;
    }

    private static List<string>? Targets(JsonObject r) =>
        r["targets"] is JsonArray a ? a.Select(n => n?.GetValue<string>() ?? "").Order(StringComparer.Ordinal).ToList() : null;

    /// <summary>The fix id plus its canonical targets; without targets (an older doctor), the shown message.</summary>
    private static string DoctorFixKey(string fix, List<string>? targets, string message) =>
        fix + "\n" + (targets is null ? "message:" + message : string.Join("\n", targets));

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private sealed class DoctorListChanged(JsonObject result) : Exception
    {
        public JsonObject Result { get; } = result;
    }

    private async Task<string> EnvSetAsync(RpcArgs args, CancellationToken ct)
    {
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        var name = args.Text("name", trim: false).Trim();
        var remove = args.Flag("remove", fromText: true);
        var value = args.OptStr("value");
        if (!remove && value is null) throw new ArgumentException("'value' is required (or remove: true)");
        var current = await ui("teams.env", new JsonObject { ["teamId"] = team.Id }, ct) as JsonObject ?? [];
        var entries = new JsonArray();
        foreach (var kv in current)
            if (kv.Key != name) entries.Add(new JsonObject { ["name"] = kv.Key, ["value"] = kv.Value?.GetValue<string>() ?? "" });
        if (!remove) entries.Add(new JsonObject { ["name"] = name, ["value"] = value });
        Task<string> Apply(CancellationToken token) => SetEnv(team, entries, name, remove, token);
        // Changing or removing a variable that exists loses its old value (never shown): that asks first. A new one does not.
        if (current.ContainsKey(name))
        {
            var text = remove ? $"Remove environment variable {name} from team {team.Name} (its value is not shown here and is lost)."
                              : $"Replace the value of environment variable {name} of team {team.Name} (the old value is lost; neither is shown here).";
            return await ConfirmedAsync("team_env_set", args, text, $"{team.Id}:{name}:{remove}", false, Apply, ct);
        }
        if (remove) throw new ArgumentException($"{team.Name} has no variable {name}");
        return "ok: " + await Apply(ct);
    }

    private async Task<string> SetEnv(TeamSummary team, JsonArray entries, string name, bool remove, CancellationToken ct)
    {
        await ui("teams.setEnv", new JsonObject { ["teamId"] = team.Id, ["entries"] = entries }, ct);
        return $"{team.Name}: {name} {(remove ? "removed" : "set")} (the value is not shown). It applies from the next run.";
    }

    /// <summary>
    /// The open pull requests of a repository, by head branch ("#7 Title"), through the person's CLI for its provider (gh,
    /// glab or az repos) on the host, run in the team repository (which no agent writes). Null when the provider has no
    /// pull requests here, or its CLI is not available, fails or answers something unreadable; team_git then says the
    /// check did not run.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> OpenPullRequestsAsync(GitRepoTarget repo, CancellationToken ct)
    {
        var kind = ProviderOf(await git.OriginUrlAsync(repo.Path, ct), bus.Repos?.HostSettingOf(repo.Team, repo.Repo));
        return Runner(kind) is { } run && PullRequestProviders.For(kind, run) is { } prs ? await prs.OpenListAsync(repo.Path, ct) : null;
    }

    // ------------------------------------------------------------------ helpers

    private static RepoProviderKind ProviderOf(string? origin, RepoHostSetting? setting) => setting?.Provider ?? RepoProviders.Detect(origin);

    /// <summary>The runner of a provider's CLI: gh as given, the others through the host CLI runner; null: none here.</summary>
    private HostCliRunner? Runner(RepoProviderKind kind) => kind == RepoProviderKind.GitHub
        ? gh is { } g ? (_, path, a, token) => g(path, a, token) : null
        : cli;

    /// <summary>
    /// The pull requests of a repository by its provider (the person's override, or detected from its origin): GitHub
    /// through gh, GitLab through glab, Azure DevOps through az repos. No origin, another provider, or no CLI runner here
    /// is refused with what to do instead.
    /// </summary>
    private async Task<IPullRequestProvider> PullRequestsAsync(TeamSummary team, ActionRepo repo, CancellationToken ct)
    {
        var origin = await git.OriginUrlAsync(repo.Path, ct);
        var setting = bus.Repos?.HostSettingOf(team.Id, repo.Name);
        var kind = ProviderOf(origin, setting);
        if (RepoHost.PullRequestsUnavailable(repo.Name, origin, kind) is { } why) throw new ArgumentException(why);
        var tool = PullRequestProviders.CliOf(kind)!;
        if (Runner(kind) is not { } run)
            throw new ArgumentException($"{tool} is not available on this computer, so pull requests cannot be opened or merged from here; the closest thing: push the branch (git_push_branch) and the person opens it on {RepoProviders.Label(kind)}");
        return PullRequestProviders.For(kind, run)!;
    }

    /// <summary>
    /// After a pull request merged: the host checkout brought up to date with origin, as one line ("Checkout &lt;path&gt;:
    /// &lt;old&gt; -&gt; &lt;new&gt;." or "Checkout not updated: &lt;reason&gt;."). Never throws: the merge already happened.
    /// </summary>
    private async Task<string> CheckoutLineAsync(TeamSummary team, ActionRepo repo, CancellationToken ct)
    {
        if (bus.Repos is not { } teamRepos) return "Checkout not updated: this app has no team repositories.";
        try
        {
            var r = await teamRepos.CheckoutUpdateAsync(team.Id, team.Name, repo.Path, repo.BaseBranch, ct);
            return r.Outcome is "refused" or "fetch-failed" ? $"Checkout not updated: {r.Message}" : r.Message;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return $"Checkout not updated: {PersonGitPush.Redact(e.Message)}";
        }
    }

    private async Task<(TeamSummary Team, ActionRepo Repo)> RepoAsync(RpcArgs args, CancellationToken ct)
    {
        var team = await TeamAsync(args.Text("team", trim: false), ct);
        var list = await repos(team, ct);
        return (team, ConciergeReadTools.RepoNamed(list, args.OptText("repo", trim: false), r => r.Name, team.Name));
    }

    /// <summary>The repository of the team a plan's step names (default the main one), by the name the team has it under; refused when there is none.</summary>
    internal async Task<string> PlanRepoAsync(TeamSummary team, string? repo, CancellationToken ct) =>
        ConciergeReadTools.RepoNamed(await repos(team, ct), repo, r => r.Name, team.Name).Name;

    /// <summary>The member of the team a plan's step names, as the team writes it; refused when there is none.</summary>
    internal async Task<string> PlanMemberAsync(TeamSummary team, string member, CancellationToken ct) =>
        (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member.Name).FirstOrDefault(m => string.Equals(m, member, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"{team.Name} has no member '{member}'.");

    private async Task<TeamSummary> TeamAsync(string name, CancellationToken ct)
    {
        var teams = await bus.TeamsAsync(ct);
        // A plan's step is for the team it was recorded for, by its id: never for another one that has its name now.
        return (_turn.Step is { } step ? teams.FirstOrDefault(t => t.Id == step.TeamId) : TeamNames.Find(teams, t => t.Name, name))
               ?? throw new ArgumentException(TeamNames.NotFound(name, teams.Select(t => t.Name)));
    }

    /// <summary>
    /// A field backlog_edit can empty: null when it is absent or null (keep the old value), "" when it is text of spaces only,
    /// else the text as it came. Another type is refused.
    /// </summary>
    private static string? EditedText(RpcArgs args, string key) => args[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? "" : s,
        _ => throw new ArgumentException($"'{key}' must be text"),
    };

    private static long ItemId(RpcArgs args)
    {
        var raw = args.Text("item", trim: false).Trim().TrimStart('B', 'b');
        return long.TryParse(raw, out var id) ? id : throw new ArgumentException("'item' is a backlog label such as B006");
    }

    /// <summary>A repository after "team's": "main repository" for the main one, else its name.</summary>
    private static string NeverLabel(string repo) =>
        string.Equals(repo, TeamRepos.MainRepoName, StringComparison.OrdinalIgnoreCase) ? "main repository" : repo;

    private static string Label(JsonNode? item) => item?["label"]?.GetValue<string>() ?? "the item";

    private static long? Long(RpcArgs args, string name) => ConciergeIds.Long(args, name);

    /// <summary>A list given as a JSON array or as comma/space separated text.</summary>
    private static IReadOnlyList<string> List(RpcArgs args, string name) => args[name] switch
    {
        JsonArray a => a.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList(),
        JsonValue v when v.TryGetValue<string>(out var s) => s.Split([',', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        _ => [],
    };

    // ------------------------------------------------------------------ the tool list

    public static JsonArray Tools() =>
    [
        Tool("backlog_edit", "Edit a backlog item (title, body, type and/or the team it is meant for), when the person asks.",
            ("item", "string", "The item, e.g. B006.", true), ("title", "string", "New title.", false),
            ("body", "string", "New body (the whole text). \"\" empties the spec; leave it out to keep the body.", false),
            ("team", "string", "Team it is meant for. \"\" removes the team; leave it out to keep it.", false),
            ConciergeTools.BacklogTypeParameter("New type; leave it out to keep it.", false)),
        Tool("backlog_ready", "Mark a backlog item ready to dispatch, when the person says it is ready.", ("item", "string", "The item, e.g. B006.", true)),
        Tool("backlog_dispatch", "Dispatch a ready backlog item to a team's Manager (or to a brand-new team with new_team), when the person asks or accepts. It starts paid agent work.",
            ("item", "string", "The item.", true), ("team", "string", "The team to dispatch to.", false),
            ("again", "boolean", "true to dispatch again though it is in flight (only on purpose).", false),
            ("new_team", "string", "Instead: make a team with this name and dispatch there.", false), ("manager_cli", "string", "new_team: the Manager's CLI (default: the saved default Manager, Settings > Teams).", false),
            ("repo_path", "string", "new_team: repository folder (a git repository, or an empty folder the app makes one in).", false), ("repo_url", "string", "new_team: repository address to clone.", false)),
        Tool("backlog_archive", "Archive a backlog item (reversible with backlog_restore).", ("item", "string", "The item.", true)),
        Tool("backlog_restore", "Bring an archived backlog item back.", ("item", "string", "The item.", true)),
        Tool("board_move", "Move a board card to a lane (todo, in-progress, blocked, done); the team's Manager is told.",
            ("card", "integer", "The card's number.", true), ("lane", "string", "todo, in-progress, blocked or done.", true), ("note", "string", "Why (optional).", false)),
        Tool("board_comment", "Comment on a board card; the team's Manager is told.", ("card", "integer", "The card's number.", true), ("text", "string", "The comment.", true)),
        Tool(BlockedReplyTool, "Reply for the person to a deliverable blocked on them (the Reply in Needs you): tells the team's Manager in that deliverable. Only with the person's own words, after their yes.",
            ("team", "string", "The team's name.", true), ("deliverable", "integer", "The deliverable's number.", true), ("text", "string", "The reply, as the person gave it.", true)),
        Tool(AlertDismissTool, "Dismiss a bell notification (the bell's x), only a kind the bell lets the person dismiss: it is hidden until it changes and nothing is approved, denied or answered (a question is closed as obsolete). " +
                               "Approvals, network, tool, folder and host-run requests are answered only in the app's window, never here. When the person asks.",
            ("kind", "string", "The notification's kind, from needs_you.", true), ("id", "string", "The notification's id, from needs_you.", true)),
        Tool("git_branches_delete", "Delete branches of a team's repository (local, and on origin with remote). DESTRUCTIVE: the first call (no confirm) changes nothing and returns the exact list and a token: make it in the same turn as git_tidy_plan, show that list to the person and end your turn; " +
                                    "only after they say yes in their next message, call again with the same arguments (and the token). " +
                                    "Each deleted branch's SHA is recorded. Never deletes the base branch, a branch checked out anywhere, or an unmerged branch unless it is named in unmerged_ok. " +
                                    "A branch contained in the base (every commit already has an equivalent there, git_tidy_plan's contained) counts as merged and needs no unmerged_ok; its plan line shows the proof.",
            ("team", "string", "The team.", true), ("repo", "string", "Repository name (default main).", false),
            ("branches", "string", "Branch names, comma separated; omit for every merged branch.", false), ("unmerged_ok", "string", "Unmerged branches the person explicitly named for deletion.", false),
            ("remote", "boolean", "Also delete the same branches on origin.", false), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("git_branch_realign", "Set the team repository's and origin's copy of a member's branch to what the member's clone has (a forced update, for a branch git_tidy_plan lists as moved: the clone was reset or rebased). " +
                                   "DESTRUCTIVE: the first call (no confirm) changes nothing and returns the old and new commit and a token; show it to the person and end your turn; " +
                                   "only after they say yes in their next message, call again with the same arguments (and the token). " +
                                   "The old commit is recorded so it can be restored. Refused while the member runs or its terminal is open.",
            ("team", "string", "The team.", true), ("member", "string", "The member whose clone's branch is the new commit.", true),
            ("repo", "string", "Repository name (default main).", false), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool(RestartTool, "Start a member's branch again from the base branch, when the person asks: for a branch origin refuses because of a secret in an old commit, or one whose history is not wanted any more. " +
                          "The member's clone is moved whole into a backup, the team's copy and origin's copy are set to the base, and the member gets a new clone. " +
                          "DESTRUCTIVE: the first call (no confirm) changes nothing and returns the whole plan and a token; show it to the person and end your turn; " +
                          "only after they say yes in their next message, call again with the same arguments (and the token). " +
                          "When the plan changed meanwhile, nothing happens and the new plan is shown. Files that were not committed are kept in the backup only. " +
                          "Refused while the member runs or its terminal is open. An answer that says NOT FINISHED stopped halfway: pass its words on as they are, and never say the app finishes it at once.",
            ("team", "string", "The team.", true), ("member", "string", "The member whose branch starts again.", true),
            ("repo", "string", "Repository name (default main).", false), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool(RestoreTool, "Put a member's old branch back from a backup git_branch_restart made (git_branch_backups lists them; only one that can be put back), when the person asks. " +
                          "What the member has now goes into a backup of its own. Shows its whole plan first and needs the person's yes like git_branch_restart. " +
                          "Refused while the member runs or its terminal is open. An answer that says NOT FINISHED stopped halfway: pass its words on as they are.",
            ("team", "string", "The team.", true), ("backup", "string", "The backup's id, from git_branch_backups.", true), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool(BackupDeleteTool, "Delete one backup of a restarted branch for good (git_branch_backups lists them; only one that can be deleted), when the person asks: its old clone and old commits are gone, and the branch cannot be put back from it. " +
                               "Shows what goes and its size first and needs the person's yes like git_branch_restart.",
            ("team", "string", "The team.", true), ("backup", "string", "The backup's id, from git_branch_backups.", true), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("git_prune", "Forget remote-tracking branches origin no longer has. Lists them first and needs the person's yes like git_branches_delete.",
            ("team", "string", "The team.", true), ("repo", "string", "Repository name (default main).", false), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("git_push_branch", "Push one branch to origin (never forced), when the person asks.",
            ("team", "string", "The team.", true), ("branch", "string", "The branch.", true), ("repo", "string", "Repository name (default main).", false)),
        Tool("git_sync_branch", "Bring a member's or team branch current with the base branch (a merge commit; a conflict changes nothing; a checked-out branch is refused).",
            ("team", "string", "The team.", true), ("branch", "string", "The branch.", true), ("repo", "string", "Repository name (default main).", false)),
        Tool("git_pr_open", "Open a pull request (a merge request on GitLab) for a branch into the base branch, on the repository's provider: GitHub through gh, GitLab through glab, Azure DevOps through az repos, each signed in on this computer. Other hosts (Bitbucket, Gitea, plain git) are refused with what to do instead.",
            ("team", "string", "The team.", true), ("branch", "string", "The branch.", true), ("title", "string", "Title.", true), ("body", "string", "Description.", false), ("repo", "string", "Repository name (default main).", false)),
        Tool("git_pr_merge", "Merge an open pull request (into the base branch only) on the repository's provider: GitHub (gh), GitLab (glab) or Azure DevOps (az repos). Needs the person's yes: the first call shows the pull request and returns a token.",
            ("team", "string", "The team.", true), ("pr", "integer", "The pull request's number.", true), ("repo", "string", "Repository name (default main).", false), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("git_checkout_update", "Bring the team repository's checkout on this computer up to date with origin's base branch: fetch, then a fast-forward only, which never loses work. It needs no token and runs at once. " +
                                    "Refused, with nothing changed, when there is no origin, another branch is checked out, there are uncommitted changes, or the local base branch has commits origin lacks. " +
                                    "git_pr_merge already does this; use it after a pull request was merged on the provider's website, before a host task that builds or deploys from the checkout.",
            ("team", "string", "The team.", true), ("repo", "string", "Repository name (default main).", false)),
        Tool("team_archive", "Archive a team. Needs the person's yes (first call shows it, returns a token).", ("team", "string", "The team.", true), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("team_unarchive", "Bring an archived team back.", ("team", "string", "The team.", true)),
        Tool("team_delete", "DELETE a team for good. Needs the person's yes (first call shows it, returns a token).", ("team", "string", "The team.", true), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("team_env_set", "Set (or remove) one environment variable for a team's agents. Values are never shown back. Replacing or removing an existing one needs the person's yes.",
            ("team", "string", "The team.", true), ("name", "string", "The variable's name.", true), ("value", "string", "The value (as the person gave it).", false),
            ("remove", "boolean", "true to remove it.", false), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("doctor_fix", "Run one fix the health check offers (see the doctor tool; use the fix's id), only when the person asks. A fix that removes or archives something needs the person's yes: the first call returns the plan and a token; call again with the token only after they say yes in their next message. A fix that just opens a screen tells the person where to click.",
            ("fix", "string", "The fix's id, as the doctor lists it.", true), ("confirm", "string", "The token, after the person's yes.", false)),
        Tool("team_agent_change", "Change which agent CLI (and model) a team member uses; it applies from its next run.",
            ("team", "string", "The team.", true), ("member", "string", "The member's name.", true), ("cli", "string", "claude, grok, codex, copilot or yawble-agent.", false), ("model", "string", "Model (optional).", false)),
        Tool("folder_request", "Ask the person to give a team's member read or read-write access to a folder on this computer outside its own folders (a data folder a script reads or writes, an output folder). It only raises the request: the person approves or denies it in Needs you, and chooses there whether it covers that member, every member of the team, or all teams. Folders that may never be granted are refused at once with the reason. Calling it again for a folder already granted says so. Never tell the person to edit settings or the policy by hand for this.",
            ("team", "string", "The team.", true), ("member", "string", "The member that needs the folder (a script's member, an agent); the team's Manager when left out.", false),
            ("path", "string", "The folder's full absolute path.", true), ("access", "string", "read or readwrite.", true), ("reason", "string", "One line on what the folder is needed for.", true)),
    ];

    // ------------------------------------------------------------------ the app's wiring

    /// <summary>The actions on a TeamRepos-backed app: a team's main repository and its writable extras, with each member's clone folders.</summary>
    public static ConciergeActions ForApp(BusEngine bus, TeamRepos teamRepos, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui,
        Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> board, AuditLog? audit = null) =>
        new(bus, ui, board, new ConciergeGit(teamRepos.Git, teamRepos.Pusher), async (team, ct) =>
        {
            var members = (await bus.AgentCardsAsync(team.Id, ct)).Select(c => c.Member.Name).ToList();
            var list = new List<ActionRepo>();
            // Every team's clones of the repository count for what is checked out, not only this team's.
            List<string> With(string repoPath, IEnumerable<string> own) => own.Concat(teamRepos.RepoUsers(repoPath).Select(u => u.ClonePath)).Distinct().ToList();
            if (teamRepos.RepoOf(team.Id) is { } main)
                list.Add(new ActionRepo("main", main.Path, main.BaseBranch, With(main.Path, members.Select(m => Path.Combine(teamRepos.MemberRoot(team.Name, m), "repo"))),
                    b => teamRepos.UnfinishedRestartOfBranch(team.Id, b)));
            foreach (var e in teamRepos.ExtrasOf(team.Id))
                list.Add(new ActionRepo(e.Name, e.Path, e.BaseBranch, With(e.Path, members.Select(m => teamRepos.ExtraClonePath(team.Name, m, e.Name))),
                    b => teamRepos.UnfinishedRestartOfBranch(team.Id, b)));
            return list;
        }, Shared, HostGh.RunAsync, audit, ConciergeTurn.None, PullRequestProviders.RunOnHostAsync);

    /// <summary>One book for the whole app: the person's yes arrives in a later turn than the list.</summary>
    public static ConfirmationBook Shared { get; } = new();
}
