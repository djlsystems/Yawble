using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;

namespace Yawble.Core.Concierge;

/// <summary>
/// The one call the app makes for a step of a plan: the tool and the team it is for, both as recorded. The call writes here
/// what it started, so the plan knows what to wait for without reading the answer's words.
/// </summary>
public sealed class PlanCall(string tool, long teamId)
{
    public string Tool { get; } = tool;
    public long TeamId { get; } = teamId;
    /// <summary>The deliverable a tell or a dispatch started.</summary>
    public long? Deliverable { get; set; }
    /// <summary>What asking for a program came to.</summary>
    public TaskRequestResult? Program { get; set; }
    /// <summary>The request in the window that waits for the person's click on a list.</summary>
    public string? Request { get; set; }
}

/// <summary>
/// Doing one recorded step, safely. A step goes from pending to running in one conditional update before its call, so two
/// calls at once, or a stop just before, never make it twice; what the call came to is saved right after it.
/// </summary>
public sealed partial class ConciergePlans
{
    /// <summary>Makes a step's call through the Concierge's own tools: the call and its arguments, with the team's name now.</summary>
    public delegate Task<(string Text, bool IsError)> StepCall(PlanCall call, JsonObject args);

    /// <summary>Where the steps are recorded for the activity log; null: nowhere (tests).</summary>
    public Func<AuditLog?>? Audit { get; set; }

    /// <summary>A plan ended while this step waited for the person's answer: its request is taken back.</summary>
    public Action<PlanStepRow>? Withdraw { get; set; }

    private const string AuditMethod = "concierge.plan.step";

    private static bool IsProgram(string tool) => tool is ConciergeHostTasks.RunTool or ConciergeHostTasks.RequestTool;

    /// <summary>The tools whose list the person answers before anything happens.</summary>
    private static bool AsksFirst(string tool) => tool is "git_branches_delete" or "git_branch_realign" or "git_prune";

    /// <summary>The first step that is not done; null for none.</summary>
    private static PlanStepRow? Current(PlanRow plan) => plan.Steps.FirstOrDefault(s => s.State != "done");

    /// <summary>What the plan waits for now, for the person.</summary>
    internal static string WaitingFor(PlanRow plan) => Current(plan) switch
    {
        { State: "running" } s => $"step {s.N} to finish",
        { State: "asked" } s => $"your click on request {s.Request}",
        { State: "waiting", Deliverable: { } d } s => $"{s.Team} to finish deliverable {d}",
        { State: "waiting" } s => $"run {s.RunId} of {s.Team} to finish",
        { } s when plan is { Due: true, Offer: 2 } => $"your word to do step {s.N}",
        { } s when plan.Due => $"the Concierge to do step {s.N}",
        _ => $"{plan.Team} to finish deliverable {plan.Deliverable}",
    };

    private bool TimeOver(PlanRow plan) => string.CompareOrdinal(plan.ExpiresAt, Iso(_clock.GetUtcNow())) <= 0;

    // ------------------------------------------------------------------ what lets a step go

    /// <summary>The next step may be done, and no turn was given for it yet.</summary>
    private const string DueNow = "UPDATE concierge_plans SET due = 1, offer = 0 WHERE id = $p AND state = 'active' AND due = 0;";

    /// <summary>What the plan waited for has ended well: its next step may be done now. False when the plan is not active.</summary>
    public bool MakeDue(long planId)
    {
        using var c = Db.Open(store.ConnectionString);
        if (c.Exec(DueNow, ("$p", planId)) == 0) return false;
        Changed?.Invoke(Get(planId)!.ConversationId);
        return true;
    }

    /// <summary>
    /// What a waiting step started (its deliverable, its run) has ended: well, and the next step is due or the plan is done;
    /// or not, and the plan ends as failed. False when that step no longer waits.
    /// </summary>
    public bool EndWaiting(long planId, int n, bool well, string? why = null)
    {
        if (Get(planId) is not { } plan || plan.Steps.FirstOrDefault(s => s.N == n) is not { } step) return false;
        return Settle(plan, step, "waiting", well ? new Outcome("done") : new Outcome("failed", Why: why ?? "what the step started did not end well"));
    }

    // ------------------------------------------------------------------ plan_next

    /// <summary>
    /// Does the chat's next step if it is due and everything is still as the person agreed. <paramref name="personMessage"/> is the
    /// person's message that started the turn, null in a plan's own turn: only a message later than a request counts as a yes to it.
    /// </summary>
    public async Task<string> NextAsync(string conversationId, long? personMessage, ConciergeActions? actions, StepCall call, CancellationToken ct)
    {
        Start();
        var plan = Active(conversationId) ?? throw new ArgumentException("this chat has no plan, so there is no next step.");
        var step = Current(plan) ?? throw new ArgumentException("every step of this chat's plan is done.");
        if (plan.Held is not null)
            throw Refuse(plan, step, "the plan is paused", "the plan is paused, because the person's last message came through the Cloud Link. Their next message in the app's window releases it.");
        if (TimeOver(plan)) throw Over(plan, step);
        if (step.State == "asked")
        {
            if (Answered(plan, step, personMessage, actions) is { } said) return said;
            // The request is gone (it lived in memory only): the list is prepared and asked again.
            plan = Active(conversationId) ?? throw Moved();
            step = Current(plan) ?? throw Moved();
        }
        if (step.State == "running") throw new ArgumentException($"refused: step {step.N} is being done right now. Nothing was started twice.");
        if (step.State != "pending" || !plan.Due)
            throw Refuse(plan, step, "not due yet", $"step {step.N} is not due yet: the plan waits for {WaitingFor(plan)}. Nothing was changed.");

        var (args, needs) = await StillAsAgreedAsync(plan, step, actions, ct);
        if (AsksFirst(step.Tool) && actions?.Approvals is null)
            throw Refuse(plan, step, "no window to ask in", $"step {step.N} needs the person's click, and requests cannot be shown in the window now. Nothing was changed.");
        if (!Claim(plan.Id, step.N, "pending", null, needs)) throw Moved();
        Changed?.Invoke(conversationId);
        var (text, isError) = await MakeAsync(plan, step, args, call);
        return isError ? throw new ArgumentException(text) : text;
    }

    private static ArgumentException Moved() => new("refused: the plan changed just now (it was stopped, or its step was taken already). Nothing was done by this call.");

    /// <summary>
    /// A step whose list waits for the person. Their later message is their yes, and it is the same as the click: the request
    /// is approved, once, and runs as an approved one. Null when the request is gone and the step is pending again.
    /// </summary>
    private string? Answered(PlanRow plan, PlanStepRow step, long? personMessage, ConciergeActions? actions)
    {
        if (IsProgram(step.Tool))
            throw new ArgumentException($"step {step.N} waits for the person's answer on request {step.Request} (the bell, Needs you). A yes in the chat does not answer it. Nothing was changed.");
        var approvals = actions?.Approvals;
        switch (approvals?.Get(step.Request!)?.State)
        {
            case ConciergeApprovals.State.Pending:
                if (personMessage is not { } message || message <= (step.AskedAfter ?? long.MaxValue))
                    throw new ArgumentException($"step {step.N} waits for the person's click on request {step.Request} in the app's window, or for a yes in their next message. Nothing was changed.");
                approvals.Decide(step.Request!, approve: true, Actor.Current?.User ?? Actor.LocalUser);
                return $"ok: the person's yes is taken for request {step.Request}: step {step.N} runs now. The app posts its outcome in this chat; tell them so and end your turn.";
            case ConciergeApprovals.State.Running:
                throw new ArgumentException($"step {step.N} was approved and is being done right now. Nothing was started twice.");
            case ConciergeApprovals.State.Denied:
                throw new ArgumentException($"the person did not approve step {step.N}. Nothing was changed; do not ask for it again.");
        }
        AskAgain(plan.Id, step);
        return null;
    }

    /// <summary>
    /// The checks right before a call, on everything as it is now. A team that is archived makes the plan wait (it can come back
    /// until the time is over); anything that is no longer what the person agreed to ends the plan.
    /// </summary>
    private async Task<(JsonObject Args, string? Needs)> StillAsAgreedAsync(PlanRow plan, PlanStepRow step, ConciergeActions? actions, CancellationToken ct)
    {
        var teams = await bus.TeamsAsync(ct);
        var team = TeamOf(plan, step, teams);
        var args = JsonNode.Parse(step.Args)!.AsObject();
        args["team"] = team.Name;
        PlanStepRow now;
        try
        {
            now = await StepAsync(step.N, new JsonObject { ["tool"] = step.Tool, ["args"] = args.DeepClone() }, teams, actions, ct, team);
        }
        catch (Exception e) when (e is ArgumentException or RpcException or BusRefusal)
        {
            throw Fail(plan, step, e is LooksLikeARelease ? "it looks like a release or a deploy now" : "it can no longer be done as agreed", e.Message);
        }
        if (IsProgram(step.Tool) && now.Detail != step.Detail)
            throw Fail(plan, step, "the program changed since the person agreed", "what this program does is no longer what the person was shown when they agreed (its command, its folder or its secrets changed)");
        return (args, now.Needs);
    }

    /// <summary>The step's team by its id, whatever it is called now; never another team that has taken its name.</summary>
    private TeamSummary TeamOf(PlanRow plan, PlanStepRow step, IReadOnlyList<TeamSummary> teams)
    {
        var team = teams.FirstOrDefault(t => t.Id == step.TeamId) ?? throw Fail(plan, step, "its team was deleted", $"the team it was for ({step.Team}) is no longer on this computer");
        if (team.Archived) throw Refuse(plan, step, "its team is archived", $"{team.Name} is archived, so step {step.N} waits until the team is back or the plan's time is over. Nothing was changed.");
        return team;
    }

    // ------------------------------------------------------------------ the approved call

    /// <summary>The step a request in the window was raised for, with its plan; null when it was raised for none.</summary>
    public (PlanRow Plan, PlanStepRow Step)? StepOfRequest(string conversationId, string request)
    {
        var plan = Plans("p.conversation_id = $c AND EXISTS (SELECT 1 FROM concierge_plan_steps s WHERE s.plan_id = p.id AND s.request = $r)", ("$c", conversationId), ("$r", request)).LastOrDefault();
        return plan is null ? null : (plan, plan.Steps.First(s => s.Request == request));
    }

    /// <summary>Runs the list of a step the person approved: once, and only while its plan is active.</summary>
    public async Task<(string Text, bool IsError)> ApprovedAsync(PlanRow plan, PlanStepRow step, StepCall call, CancellationToken ct)
    {
        try
        {
            if (plan.State == "active" && TimeOver(plan)) throw Over(plan, step);
            var team = TeamOf(plan, step, await bus.TeamsAsync(ct));
            if (!Claim(plan.Id, step.N, "asked", step.Request, step.Needs)) throw Moved();
            Changed?.Invoke(plan.ConversationId);
            var args = JsonNode.Parse(step.Args)!.AsObject();
            args["team"] = team.Name;
            return await MakeAsync(plan, step, args, call);
        }
        catch (ArgumentException e)
        {
            return (e.Message, true);
        }
    }

    // ------------------------------------------------------------------ the call and its outcome

    /// <summary>Takes the step for one call: false when anyone else took it, or the plan ended, is paused, is not due or is out of time.</summary>
    private bool Claim(long planId, int n, string from, string? request, string? needs)
    {
        var now = Iso(_clock.GetUtcNow());
        using var c = Db.Open(store.ConnectionString);
        return c.Exec("""
            UPDATE concierge_plan_steps SET state = 'running', started_at = $now, needs = $needs, request = NULL
            WHERE plan_id = $p AND n = $n AND state = $from AND request IS $r
              AND NOT EXISTS (SELECT 1 FROM concierge_plan_steps b WHERE b.plan_id = $p AND b.n < $n AND b.state <> 'done')
              AND EXISTS (SELECT 1 FROM concierge_plans p WHERE p.id = $p AND p.state = 'active' AND p.due = 1 AND p.expires_at > $now AND (p.held IS NULL OR $from = 'asked'));
            """, ("$now", now), ("$needs", needs), ("$p", planId), ("$n", n), ("$from", from), ("$r", request)) == 1;
    }

    /// <summary>Makes a taken step's call and saves what it came to. The call is not given up with the turn: its outcome must be known.</summary>
    private async Task<(string Text, bool IsError)> MakeAsync(PlanRow plan, PlanStepRow step, JsonObject args, StepCall make)
    {
        var call = new PlanCall(step.Tool, step.TeamId);
        string text;
        bool isError;
        try
        {
            (text, isError) = await make(call, args);
        }
        catch (Exception e)
        {
            (text, isError) = ("failed: " + e.Message, true);
        }
        var outcome = OutcomeOf(step, call, text, isError);
        // The chat was deleted while the call ran, and the step with it: nothing may wait for a click for it.
        if (!Settle(plan, step, "running", outcome) && outcome.State == "asked") Withdraw?.Invoke(step with { Request = outcome.Request, State = "asked" });
        var after = Get(plan.Id);
        var next = after switch
        {
            null => "",
            { State: "active" } when outcome.State == "pending" => $" Step {step.N} was not done: call plan_next again once that request is answered.",
            { State: "active" } when outcome.State == "asked" => $" Step {step.N} of the plan waits for it.",
            { State: "active", Due: true } when Current(after) is { State: "pending" } s => $" Step {step.N} is done; step {s.N} is due now.",
            { State: "active" } => $" The plan now waits for {WaitingFor(after)}.",
            { State: "done" } => " That was the plan's last step.",
            { State: "failed" } => " The plan has ended.",
            _ => " The plan was ended while this step ran, so no further step follows.",
        };
        return (text + next, outcome.State is "failed" or "pending");
    }

    /// <summary>What a call came to: the step's new state, or "failed", with what it waits for. <paramref name="Why"/> is for the person, never for the activity log.</summary>
    private sealed record Outcome(string State, long? Deliverable = null, long? RunId = null, string? Request = null, string? Why = null);

    private static Outcome OutcomeOf(PlanStepRow step, PlanCall call, string text, bool isError)
    {
        if (isError) return new Outcome("failed", Why: text);
        if (call.Program is { } program)
            return program.Kind switch
            {
                RequestKind.Started or RequestKind.Queued => new Outcome("waiting", RunId: program.RunId),
                RequestKind.Asked => new Outcome("asked", Request: program.AskId?.ToString(CultureInfo.InvariantCulture)),
                // An earlier pass on the same inputs answers for it: nothing runs, so nothing would ever report back.
                RequestKind.Reused => new Outcome("done", RunId: program.RunId),
                // Another request for the same program waits. Its answer, and maybe its values, are not this step's.
                RequestKind.AlreadyWaiting => new Outcome("pending"),
                _ => new Outcome("failed", Why: text),
            };
        if (call.Request is { } request) return new Outcome("asked", Request: request);
        if (step.Tool is "tell" or "backlog_dispatch")
            return call.Deliverable is { } d ? new Outcome("waiting", Deliverable: d) : new Outcome("failed", Why: "the app did not learn which deliverable it started, so it cannot follow it");
        return new Outcome("done");
    }

    /// <summary>
    /// Saves an outcome, for a step still in the state <paramref name="from"/>, together with what it means for the plan. A plan
    /// that ended meanwhile stays ended; the step's own outcome is kept all the same.
    /// </summary>
    private bool Settle(PlanRow plan, PlanStepRow step, string from, Outcome o)
    {
        (bool Active, long? Posted)? saved;
        using (var c = Db.Open(store.ConnectionString)) saved = c.InTransaction(tx => Save(c, tx, plan, step, from, o));
        if (saved is not { } s) return false;
        Saved(plan, step, o, s);
        return true;
    }

    /// <summary><see cref="Settle"/>'s writes, in the caller's transaction: whether the plan is still active, and the line its end posted. Null: the step is in another state now.</summary>
    private (bool Active, long? Posted)? Save(SqliteConnection c, SqliteTransaction tx, PlanRow plan, PlanStepRow step, string from, Outcome o)
    {
        // A step that failed keeps its state: it may have partly happened, and the plan's end says so.
        if (c.Exec(tx, """
            UPDATE concierge_plan_steps SET state = $s, deliverable = coalesce($d, deliverable), run_id = coalesce($run, run_id), request = $r,
                asked_after = CASE WHEN $s = 'asked' THEN (SELECT max(m.id) FROM concierge_messages m WHERE m.conversation_id = $c AND m.role = 'user') END,
                ended_at = CASE WHEN $o IN ('done', 'failed') THEN $now END
            WHERE plan_id = $p AND n = $n AND state = $from;
            """, ("$s", o.State == "failed" ? from : o.State), ("$o", o.State), ("$d", o.Deliverable), ("$run", o.RunId), ("$r", o.Request), ("$c", plan.ConversationId),
            ("$now", Iso(_clock.GetUtcNow())), ("$p", plan.Id), ("$n", step.N), ("$from", from)) == 0) return null;
        if (Plans(c, tx, "p.id = $id AND p.state = 'active'", ("$id", plan.Id)).FirstOrDefault() is not { } now) return (false, null);
        if (o.State == "failed") return (true, End(c, tx, now, "failed", step.N, o.Why));
        if (o.State == "done" && Current(now) is null) return (true, End(c, tx, now, "done"));
        // A step that could not be asked for stays the one that was offered; after any other outcome the next due step is a new one.
        c.Exec(tx, "UPDATE concierge_plans SET due = $due, offer = CASE WHEN $o = 'pending' THEN offer ELSE 0 END WHERE id = $p;",
            ("$due", o.State == "waiting" ? 0 : 1), ("$o", o.State), ("$p", plan.Id));
        return (true, null);
    }

    /// <summary>After an outcome is saved: the activity log and the windows are told.</summary>
    private void Saved(PlanRow plan, PlanStepRow step, Outcome o, (bool Active, long? Posted) saved)
    {
        Record(plan, step, o.State switch
        {
            "asked" => $"asked: waits for the person on request {o.Request}",
            "waiting" => o.Deliverable is { } d ? $"started: deliverable {d}" : $"started: run {o.RunId}",
            "pending" => "refused: another request for the same program waits",
            var s => s,
        });
        Changed?.Invoke(plan.ConversationId);
        if (saved.Posted is { } id) Posted?.Invoke(plan.ConversationId, id);
        // The plan was stopped while the list was made: nothing may wait for a click for it.
        if (!saved.Active && o.State == "asked") Withdraw?.Invoke(step with { Request = o.Request, State = "asked" });
    }

    // ------------------------------------------------------------------ refusing and ending

    private static ArgumentException Refuse(string text) => new("refused: " + text);

    /// <summary>The step is not done now and the plan goes on waiting. <paramref name="log"/> is a fixed text of ours: the activity log never gets a value or a tell's words.</summary>
    private ArgumentException Refuse(PlanRow plan, PlanStepRow step, string log, string text)
    {
        Record(plan, step, "refused: " + log);
        return Refuse(text);
    }

    /// <summary>The step cannot be done as agreed, before any call: the plan ends.</summary>
    private ArgumentException Fail(PlanRow plan, PlanStepRow step, string log, string why)
    {
        Record(plan, step, "refused: " + log);
        EndNow(plan, "failed", step.N, why);
        return Refuse($"step {step.N} was not done and the plan has ended: {why.TrimEnd('.')}. The person has to agree to a new plan or ask for the step themselves.");
    }

    private ArgumentException Over(PlanRow plan, PlanStepRow step)
    {
        Record(plan, step, "refused: the plan's time is over");
        EndNow(plan, "expired");
        return Refuse("the plan's time is over, so it has ended. Nothing was changed.");
    }

    /// <summary>Ends an active plan with its line in the chat. False when it had already ended.</summary>
    private bool EndNow(PlanRow plan, string state, int? failed = null, string? why = null)
    {
        PlanRow? ended = null;
        long posted = 0;
        using (var c = Db.Open(store.ConnectionString))
            c.InTransaction(tx =>
            {
                if (Plans(c, tx, "p.id = $id AND p.conversation_id = $c AND p.state = 'active'", ("$id", plan.Id), ("$c", plan.ConversationId)).FirstOrDefault() is not { } now) return;
                posted = End(c, tx, now, state, failed, why);
                ended = now;
            });
        if (ended is null) return false;
        Ended(ended, posted);
        return true;
    }

    /// <summary>After an end is saved: the windows are told, and a request that waited for the plan is taken back.</summary>
    private void Ended(PlanRow plan, long posted)
    {
        Changed?.Invoke(plan.ConversationId);
        Posted?.Invoke(plan.ConversationId, posted);
        foreach (var asked in plan.Steps.Where(s => s.State == "asked")) Withdraw?.Invoke(asked);
    }

    // ------------------------------------------------------------------ the activity log

    /// <summary>One record of a step: which plan and step, the tool, the team, what it is aimed at, and the message the person agreed with.</summary>
    private void Record(PlanRow plan, PlanStepRow step, string outcome) => Audit?.Invoke()?.Record(
        new Actor(Actor.Concierge, Actor.Current?.User ?? Actor.LocalUser), AuditMethod, new JsonObject
        {
            ["team"] = step.Team,
            ["conversationId"] = plan.ConversationId,
            ["planId"] = plan.Id,
            ["planStep"] = step.N,
            ["planTool"] = step.Tool,
            ["planTarget"] = TargetOf(step),
            ["agreedAt"] = plan.AgreedAt,
        }, outcome);

    /// <summary>What a step is aimed at, in a few words that are never a tell's text, a program's arguments or its values.</summary>
    private static string TargetOf(PlanStepRow step)
    {
        var args = JsonNode.Parse(step.Args)!.AsObject();
        string Text(string key) => args[key]?.ToString() ?? "";
        return step.Tool switch
        {
            "tell" => "its Manager",
            "backlog_dispatch" => Text("item"),
            ConciergeHostTasks.RunTool => Text("task"),
            ConciergeHostTasks.RequestTool => Text("program").Split('/', '\\')[^1],
            "git_branch_realign" => $"{Text("repo")}, {Text("member")}",
            "git_branches_delete" => $"{Text("repo")}, {(args["branches"] is JsonArray b ? $"{b.Count} named" : "every merged branch")}",
            "team_pause" or "team_resume" => "the team",
            _ => Text("repo"),
        };
    }

    // ------------------------------------------------------------------ a direct call of a step

    /// <summary>
    /// The number of the unfinished step a direct call would do, or null: the same tool, team and arguments. What only words the
    /// request or forces it (the reason, again, runAnyway) does not make it another call.
    /// </summary>
    public async Task<int?> StepLikeAsync(string conversationId, string tool, JsonObject args, ConciergeActions? actions, CancellationToken ct)
    {
        if (!StepTools.Contains(tool) || Active(conversationId) is not { } plan) return null;
        var open = plan.Steps.Where(s => s.State != "done" && s.Tool == tool).ToList();
        if (open.Count == 0) return null;
        var given = args.DeepClone().AsObject();
        // What a tool leaves unread (an empty value, an argument it does not have) does not make it another call either.
        foreach (var key in given.Where(kv => kv.Key is "confirm" or "runAnyway" || kv.Value is null || (kv.Value is JsonValue v && v.ToString().Trim().Length == 0)
                     || (!IsProgram(tool) && kv.Key is not ("team" or "instruction" or "item" or "new_team" or "repo" or "member" or "branches" or "unmerged_ok" or "remote")))
                     .Select(kv => kv.Key).ToList())
            given.Remove(key);
        PlanStepRow asked;
        try { asked = await StepAsync(0, new JsonObject { ["tool"] = tool, ["args"] = given }, await bus.TeamsAsync(ct), actions, ct); }
        catch (Exception e) when (e is ArgumentException or RpcException or BusRefusal) { return null; } // no step can be recorded like this
        static string Core(string json)
        {
            var o = JsonNode.Parse(json)!.AsObject();
            foreach (var key in new[] { "reason", "again", "follow_up", "name" }) o.Remove(key);
            if (o["instruction"] is { } text) o["instruction"] = text.ToString().Trim();
            return o.ToJsonString();
        }
        return open.FirstOrDefault(s => s.TeamId == asked.TeamId && Core(s.Args) == Core(asked.Args))?.N;
    }

    // ------------------------------------------------------------------ what the person checks

    /// <summary>
    /// The text with every character that is not seen, or that turns the reading order, written out (\u202E): the person checks
    /// the whole call by reading it, so nothing in it may hide. Line breaks and tabs stay.
    /// </summary>
    internal static string Visible(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue; // a Windows line break
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                var code = char.ConvertToUtf32(text[i], text[i + 1]);
                if (CharUnicodeInfo.GetUnicodeCategory(code) == UnicodeCategory.Format || code is >= 0xE0000 and <= 0xE0FFF) sb.Append($"\\U{code:X8}");
                else sb.Append(text, i, 2);
                i++;
                continue;
            }
            var ch = text[i];
            if (ch is '\n' or '\t' || !Hidden(ch)) sb.Append(ch);
            else sb.Append($"\\u{(int)ch:X4}");
        }
        return sb.ToString();
    }

    private static bool Hidden(char ch) =>
        char.GetUnicodeCategory(ch) is UnicodeCategory.Format or UnicodeCategory.Control or UnicodeCategory.Surrogate or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        // Letters and marks that draw nothing: fillers, the joiner, the empty braille cell, and the variation selectors an emoji does not use.
        || (int)ch is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or 0x2800 or 0x3164 or 0xFFA0 or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0E);
}
