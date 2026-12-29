using System.Globalization;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;

namespace Yawble.Core.Concierge;

/// <summary>Something happened to what a chat's plan waits for, so the Concierge gets one turn there.</summary>
/// <param name="CarryOn">The plan ended because a program did not end well: the turn is the one that follows any program's result.</param>
public sealed record PlanNews(string ConversationId, bool CarryOn = false);

/// <summary>
/// What makes a plan's next step due, offers it to the Concierge once, and ends a plan that cannot go on. The plan reads the
/// bus from its own position, so it needs no watch; what a message means for it is saved together with that position.
/// Everything is in the database, so a plan goes on after a restart.
/// </summary>
public sealed partial class ConciergePlans
{
    /// <summary>The bus messages a plan reads: a watch's, and a deliverable the person closed.</summary>
    private static readonly IReadOnlyCollection<string> Types = [.. ConciergeWatcher.Types, MessageTypes.DeliverableClosed];

    /// <summary>The programs of this computer, to follow a step's request and run; null while there are none.</summary>
    public Func<HostTaskService?>? HostTasks { get; set; }

    private readonly Lock _startGate = new();
    private bool _started, _polled;

    private List<PlanRow> ActivePlans() => Plans("p.state = 'active'");

    public bool AnyActive => ActivePlans().Count > 0;

    /// <summary>The deliverable a plan waits for now: the one it was recorded for, or the one its current step started.</summary>
    private static long? Awaited(PlanRow plan) => Current(plan) switch
    {
        { State: "waiting", Deliverable: { } d } => d,
        { State: "pending", N: 1 } when !plan.Due => plan.Deliverable,
        _ => null,
    };

    /// <summary>The deliverable the chat's plan waits for now. Its messages are the plan's to answer with a turn, not a watch's.</summary>
    public long? AwaitedIn(string conversationId) => Active(conversationId) is { } plan ? Awaited(plan) : null;

    /// <summary>Whether any chat's plan waits for this deliverable: then the plan posts what happens in it.</summary>
    public bool AwaitedAnywhere(long deliverable) => ActivePlans().Any(p => Awaited(p) == deliverable);

    // ------------------------------------------------------------------ after a restart

    /// <summary>
    /// Once per process, before anything of a plan is done in it: a step the last process left running ends its plan (it may
    /// have happened), a list whose request was only in memory is due again, and a turn that was cut off is offered again.
    /// </summary>
    public void Start()
    {
        lock (_startGate)
        {
            if (_started) return;
            foreach (var plan in ActivePlans())
            {
                if (Current(plan) is not { } step) continue;
                if (step.State == "running") EndNow(plan, "interrupted", step.N);
                else if (step.State == "asked" && AsksFirst(step.Tool)) AskAgain(plan.Id, step);
            }
            using (var c = Db.Open(store.ConnectionString)) c.Exec("UPDATE concierge_plans SET offer = 0 WHERE state = 'active' AND offer = 1;");
            _started = true;
        }
    }

    /// <summary>A step whose request is gone is due again: its list is prepared again.</summary>
    private void AskAgain(long planId, PlanStepRow step)
    {
        using var c = Db.Open(store.ConnectionString);
        c.Exec("UPDATE concierge_plan_steps SET state = 'pending', request = NULL WHERE plan_id = $p AND n = $n AND state = 'asked' AND request = $r;",
            ("$p", planId), ("$n", step.N), ("$r", step.Request));
    }

    // ------------------------------------------------------------------ one look at everything the plans wait for

    /// <summary>
    /// Ends the plans whose time is over, follows the programs, and reads the bus up to <paramref name="upTo"/>, which the watches
    /// have read already: an update a watch posted is not posted again. Returns the chats that get a turn.
    /// </summary>
    public async Task<IReadOnlyList<PlanNews>> PollAsync(ConciergeWatcher watcher, long upTo, CancellationToken ct)
    {
        var news = new List<PlanNews>();
        var atStart = !_polled;
        foreach (var plan in ActivePlans())
        {
            // A step being done is let finish: its outcome must be known.
            if (TimeOver(plan) && Current(plan) is not { State: "running" }) EndNow(plan, "expired");
            else if (FollowProgram(plan, atStart) is { } n) news.Add(n);
        }

        var waiting = ActivePlans().Where(p => Awaited(p) is not null).ToList();
        if (waiting.Count > 0)
        {
            var (_, messages) = await bus.MessagesSinceAsync(waiting.Min(p => p.SinceSeq), Types, ct);
            var threads = new Dictionary<long, IReadOnlyList<Message>>();
            foreach (var plan in waiting)
                if (await ReadAsync(plan, [.. messages.Where(m => m.Seq > plan.SinceSeq && m.Seq <= upTo)], upTo, atStart, watcher, threads, ct))
                    news.Add(new PlanNews(plan.ConversationId));
        }
        _polled = true;
        return news;
    }

    /// <summary>Takes one plan through the messages about its deliverable, in order, until that has ended. True when the chat gets a turn.</summary>
    private async Task<bool> ReadAsync(PlanRow plan, IReadOnlyList<Message> messages, long upTo, bool atStart, ConciergeWatcher watcher,
        Dictionary<long, IReadOnlyList<Message>> threads, CancellationToken ct)
    {
        var deliverable = Awaited(plan)!.Value;
        var team = Current(plan) is { State: "waiting" } step ? step.Team : plan.Team;
        var at = plan.SinceSeq;
        var turn = false;
        foreach (var m in messages.Where(m => m.CorrelationId == deliverable))
        {
            var declaringEnd = m.Type is MessageTypes.Completed or MessageTypes.Failed && await watcher.EndsDeclaringRunAsync(m, threads, ct)
                               && !await ReopenedAsync(deliverable, m.Seq, ct);
            bool? well = m.Type == MessageTypes.DeliverableClosed ? false
                : ConciergeWatcher.EndsDeliverableWatch(m, declaringEnd) ? m.Type is MessageTypes.DeliverableCompleted or MessageTypes.Completed
                : null;
            var update = ConciergeWatcher.Describe(m, team, declaringEnd);
            var why = m.Type switch
            {
                MessageTypes.DeliverableClosed => $"deliverable {deliverable} was closed",
                MessageTypes.DeliverableExpired => $"deliverable {deliverable} expired",
                _ => $"the run that declared deliverable {deliverable} complete did not end well",
            };
            if (!Happened(plan, deliverable, at, m.Seq, team, update, m.Seq, well, why)) return turn;
            at = m.Seq;
            if (well is not null) return true;
            // Declared complete, and its run is still going: that run's end brings the turn.
            turn |= update is not null && m.Type != MessageTypes.DeliverableCompleted;
        }
        if (at < upTo && !Happened(plan, deliverable, at, upTo, team, null, null, null, "")) return turn;
        if (atStart && await watcher.LostDeclaringEndAsync(deliverable, team, ct) is { } lost && !await ReopenedAsync(deliverable, long.MaxValue, ct)
            && Happened(plan, deliverable, Math.Max(at, upTo), Math.Max(at, upTo), team, ("done", lost), null, true, ""))
            return true;
        return turn;
    }

    /// <summary>Whether the person told the team something more after the deliverable was declared complete, before <paramref name="before"/>: the work goes on.</summary>
    private async Task<bool> ReopenedAsync(long deliverable, long before, CancellationToken ct)
    {
        var thread = await bus.DeliverableThreadAsync(deliverable, ct);
        var declared = thread.LastOrDefault(t => t.Type == MessageTypes.DeliverableCompleted && t.Seq < before);
        return declared is not null && thread.Any(t => t.Seq > declared.Seq && t.Seq < before && t.Source == MessageTypes.PersonSource
                                                       && t.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Moves the plan's position from <paramref name="from"/> to <paramref name="to"/> together with what that means for it: the update
    /// in the chat (unless a watch posted it), and, when the deliverable ended (<paramref name="well"/> is not null), the next step due
    /// or the plan's end. False when the plan has moved meanwhile: then nothing is saved.
    /// </summary>
    private bool Happened(PlanRow plan, long deliverable, long from, long to, string team, (string Kind, string Text)? update, long? seq, bool? well, string why)
    {
        long? said = null;
        (bool Active, long? Posted)? saved = null;
        PlanStepRow? step = null;
        var outcome = well == true ? new Outcome("done") : new Outcome("failed", Why: why);
        using (var c = Db.Open(store.ConnectionString))
        {
            var moved = c.InTransaction(tx =>
            {
                if (Plans(c, tx, "p.id = $id AND p.state = 'active' AND p.since_seq = $from", ("$id", plan.Id), ("$from", from)).FirstOrDefault() is not { } now
                    || Awaited(now) != deliverable) return false;
                c.Exec(tx, "UPDATE concierge_plans SET since_seq = $to WHERE id = $id;", ("$to", to), ("$id", plan.Id));
                if (update is { } u && c.ScalarLong(tx, """
                        SELECT count(*) FROM concierge_messages WHERE conversation_id = $c AND role = 'update' AND CASE WHEN $seq IS NULL THEN text = $t ELSE seq = $seq END;
                        """, ("$c", now.ConversationId), ("$seq", seq), ("$t", u.Text)) == 0)
                    said = store.AddUpdate(c, tx, now.ConversationId, u.Text, team, u.Kind, seq);
                if (well is null) return true;
                if (Current(now) is { State: "waiting" } waiting)
                {
                    step = waiting;
                    saved = Save(c, tx, now, waiting, "waiting", outcome);
                }
                else if (well.Value)
                {
                    c.Exec(tx, DueNow, ("$p", plan.Id));
                    saved = (true, null);
                }
                else saved = (true, End(c, tx, now, "failed", null, why));
                return true;
            });
            if (!moved) return false;
        }
        if (said is { } id) Posted?.Invoke(plan.ConversationId, id);
        if (saved is not { } s) return true;
        if (step is not null) Saved(plan, step, outcome, s);
        else
        {
            Changed?.Invoke(plan.ConversationId);
            if (s.Posted is { } line) Posted?.Invoke(plan.ConversationId, line);
        }
        return true;
    }

    // ------------------------------------------------------------------ a step that is a program

    /// <summary>Looks at the program of the chat's current step now (its request was answered, its run ended). Null: nothing that brings a turn.</summary>
    public PlanNews? Follow(string conversationId) => Active(conversationId) is { } plan ? FollowProgram(plan, atStart: false) : null;

    /// <summary>
    /// Follows a step's request to its run, and its run to its end, from their own records: a run can be over before its number is
    /// saved with the step, and a wake can be lost. Exit 0 makes the next step due; any other end ends the plan.
    /// </summary>
    /// <param name="atStart">The first look of this process: what the last one left half done is not coming any more.</param>
    private PlanNews? FollowProgram(PlanRow plan, bool atStart)
    {
        if (Current(plan) is not { } step || !IsProgram(step.Tool) || HostTasks?.Invoke()?.Store is not { } programs) return null;
        if (step.State == "asked" && long.TryParse(step.Request, NumberStyles.None, CultureInfo.InvariantCulture, out var asked))
        {
            PlanNews? Ends(string why) => Settle(plan, step, "asked", new Outcome("failed", Why: why)) ? new PlanNews(plan.ConversationId, CarryOn: true) : null;
            var ask = programs.Ask(asked);
            if (ask is null) return Ends("its request is gone (the program or its team was removed)");
            if (ask.State == "pending") return null;
            if (ask.State == "approved")
            {
                // The run is recorded an instant after the answer.
                if (programs.RunOfAsk(asked) is not { } started) return atStart ? Ends("it was allowed, but the app closed before it started") : null;
                return Settle(plan, step, "asked", new Outcome("waiting", RunId: started.Id)) ? Again() : null;
            }
            var note = ask.Note?.Trim() ?? "";
            if (note == HostTaskService.ReplacedNote)
            {
                // What would run changed while it waited: the request that replaces it is the step's, answered or not.
                var fresh = programs.AllAsks().FirstOrDefault(a => a.Id > ask.Id && a.TaskId == ask.TaskId && string.Equals(a.Member, ask.Member, StringComparison.OrdinalIgnoreCase));
                if (fresh is null) return atStart ? Ends("its request went stale, and the app closed before it was asked again") : null;
                return Settle(plan, step, "asked", new Outcome("asked", Request: fresh.Id.ToString(CultureInfo.InvariantCulture))) ? Again() : null;
            }
            const string stale = "stale:";
            if (note.StartsWith(stale, StringComparison.Ordinal)) return Ends($"nothing ran: {note[stale.Length..].Trim()}");
            // The person's own answer is only posted: no turn follows it.
            Settle(plan, step, "asked", new Outcome("failed", Why: "you chose Don't allow"));
            return null;
        }
        if (step is not { State: "waiting", RunId: { } id }) return null;
        var run = programs.Run(id);
        if (run is { State: "running" or "queued" }) return null;
        var well = run is { State: "done", ExitCode: 0, TimedOut: false, KilledBy: null };
        return EndWaiting(plan.Id, step.N, well, run is null ? $"its run {id} is no longer recorded" : $"its run {id}: {HostTaskRunText.Outcome(run)}")
            ? new PlanNews(plan.ConversationId, CarryOn: !well)
            : null;

        PlanNews? Again() => Get(plan.Id) is { State: "active" } now ? FollowProgram(now, atStart) : null;
    }

    /// <summary>
    /// Whether a run was started by a step of a plan of this chat, and whether the plan has taken its end already (then the plan
    /// has said which turn follows, or will as soon as the run's number is saved). Null: the run is no plan's.
    /// </summary>
    public bool? TookRun(string conversationId, long runId)
    {
        if (Active(conversationId) is { } plan && Current(plan) is { State: "running" } step && IsProgram(step.Tool)) return true;
        using var c = Db.Open(store.ConnectionString);
        var rows = c.Query("""
            SELECT s.ended_at IS NOT NULL FROM concierge_plan_steps s JOIN concierge_plans p ON p.id = s.plan_id
            WHERE p.conversation_id = $c AND s.run_id = $r ORDER BY s.plan_id DESC LIMIT 1;
            """, r => r.GetInt64(0) != 0, ("$c", conversationId), ("$r", runId));
        return rows.Count == 0 ? null : rows[0];
    }

    /// <summary>The person chose Don't approve on the request of a step: the plan ends.</summary>
    public void NotApproved(string conversationId, string request)
    {
        if (StepOfRequest(conversationId, request) is ({ State: "active" } plan, { State: "asked" } step))
            Settle(plan, step, "asked", new Outcome("failed", Why: "you chose Don't approve"));
    }

    // ------------------------------------------------------------------ offering a due step, once

    private static bool Offers(PlanRow plan) => plan is { Due: true, Offer: 0, Held: null } && Current(plan) is { State: "pending" };

    /// <summary>The chats whose plan has a due step that no turn was given for yet.</summary>
    public IReadOnlyList<string> ToOffer() => [.. ActivePlans().Where(Offers).Select(p => p.ConversationId)];

    /// <summary>
    /// Takes the chat's due step for the turn that starts now; null when there is none to offer (then the turn is no plan's).
    /// More turns in a row than <see cref="ConciergeService.MaxCarryOnTurns"/> end the plan instead.
    /// </summary>
    public PlanRow? Offer(string conversationId)
    {
        Start();
        if (Active(conversationId) is not { } plan || !Offers(plan) || TimeOver(plan)) return null;
        if (plan.Turns >= ConciergeService.MaxCarryOnTurns)
        {
            EndNow(plan, "turns");
            return null;
        }
        using var c = Db.Open(store.ConnectionString);
        return c.Exec("UPDATE concierge_plans SET offer = 1, turns = turns + 1 WHERE id = $p AND state = 'active' AND due = 1 AND offer = 0 AND held IS NULL;", ("$p", plan.Id)) == 1 ? plan : null;
    }

    /// <summary>The words every Update about a step that waits for an agent holds: how a later look finds that one was said.</summary>
    private const string AgentWaitMarker = "The plan then goes on by itself";

    /// <summary>
    /// Whether the chat's newest Update about a step that waits for an agent is newer than the last turn or message of the person:
    /// then this wait was said already, also by an earlier run of the app. A turn (or a message) ends a wait.
    /// </summary>
    public bool AgentWaitSaid(string conversationId)
    {
        using var c = Db.Open(store.ConnectionString);
        return c.ScalarLong("""
            SELECT coalesce((SELECT max(id) FROM concierge_messages WHERE conversation_id = $c AND role = 'update' AND instr(text, $m) > 0), 0)
                 > coalesce((SELECT max(id) FROM concierge_messages WHERE conversation_id = $c AND role IN ('user', 'assistant')), 0);
            """, ("$c", conversationId), ("$m", AgentWaitMarker)) != 0;
    }

    /// <summary>
    /// Says in the chat that its plan's due step waits because no agent can answer, once for this wait. Null when the plan has no
    /// due step to offer (held, stopped, ended, expired, offered already): then there is nothing to say.
    /// </summary>
    /// <param name="reason">The refusal's own words.</param>
    /// <param name="notRunning">The saved agent does not run (choosing another is the way out); false: nothing is ready (sign in, or choose another).</param>
    public long? SayAgentWait(string conversationId, string reason, bool notRunning)
    {
        if (Active(conversationId) is not { } plan || !Offers(plan) || TimeOver(plan) || Current(plan) is not { } step) return null;
        var help = notRunning
            ? "Choose another agent for the Concierge in Settings > Concierge."
            : "Sign in to an agent in Settings > Agents, or choose another agent for the Concierge in Settings > Concierge.";
        var text = $"Step {step.N} of the plan ({Clip(OneLine(step.Team), 40)}: {Clip(OneLine(step.Text), 120)}) is due, but no agent could answer for the Concierge: " +
                   $"{reason.TrimEnd('.', ' ')}. {help} {AgentWaitMarker}, without a message from you, as soon as an agent is ready; the app keeps it until {ConciergeTime.Text(plan.ExpiresAt)}.";
        return store.AddUpdate(conversationId, text, plan.Team, "blocked", null);
    }

    /// <summary>The turn could not start: the step is still to be offered.</summary>
    public void TakeBackOffer(long planId)
    {
        using var c = Db.Open(store.ConnectionString);
        c.Exec("UPDATE concierge_plans SET offer = 0, turns = turns - 1 WHERE id = $p AND offer = 1;", ("$p", planId));
    }

    /// <summary>The plan's turn is over. A step it was given and did not do waits for the person from now on.</summary>
    public void TurnOver(long planId)
    {
        using (var c = Db.Open(store.ConnectionString))
            if (c.Exec("UPDATE concierge_plans SET offer = 2 WHERE id = $p AND offer = 1;", ("$p", planId)) == 0) return;
        if (Get(planId) is { State: "active" } plan) Changed?.Invoke(plan.ConversationId);
    }

    /// <summary>
    /// The person wrote in the chat: the turns in a row count from here again. A message that did not come from the window here
    /// holds the plan, and one from the window releases it.
    /// </summary>
    public void PersonWrote(string conversationId, bool elsewhere)
    {
        var held = elsewhere ? "cloud" : null;
        if (Active(conversationId) is not { } plan) return;
        using (var c = Db.Open(store.ConnectionString)) c.Exec("UPDATE concierge_plans SET turns = 0, held = $h WHERE id = $p;", ("$h", held), ("$p", plan.Id));
        if (plan.Held != held) Changed?.Invoke(conversationId);
    }

    // ------------------------------------------------------------------ what a turn's prompt says of it

    /// <summary>The most one step takes in a prompt: in the plan's own turn, and in any other turn of its chat.</summary>
    private const int StepChars = 250, StepCharsElsewhere = 130;

    /// <summary>
    /// The chat's active plan, or its newest one when that ended after the person last wrote (what follows then is about its
    /// end); null: a prompt says nothing of a plan.
    /// </summary>
    public PlanRow? InPrompt(string conversationId) => Plans("""
        p.conversation_id = $c AND p.id = (SELECT max(n.id) FROM concierge_plans n WHERE n.conversation_id = $c)
        AND (p.state = 'active' OR p.ended_at >= (SELECT max(m.at) FROM concierge_messages m WHERE m.conversation_id = $c AND m.role = 'user'))
        """, ("$c", conversationId)).FirstOrDefault();

    /// <summary>The plan for a turn's prompt: its steps, what holds for it now, and what this turn may do about it.</summary>
    /// <param name="byPerson">The turn of the person's message, which <see cref="PersonWrote"/> has seen.</param>
    /// <param name="runsPlan">The turn the due step was offered to.</param>
    public static string ForPrompt(PlanRow plan, bool byPerson, bool runsPlan)
    {
        if (plan.State == "done") return "The plan the person agreed to is done: every step of it was done. Nothing more follows by itself.";
        if (plan.State != "active")
            return "The plan the person agreed to has ended before all of it was done; its **Update** says why and what was not done. No step of it will be done any more: " +
                   "the person asks for one in a message, or agrees to a new plan.";
        return $"The person agreed to these steps on {ConciergeTime.Text(plan.AgreedAt)}. The app keeps them until {ConciergeTime.Text(plan.ExpiresAt)}, and only plan_next does one, exactly as recorded:\n" +
               $"{Outline(plan, runsPlan ? StepChars : StepCharsElsewhere)}\n{Holds(plan, byPerson, runsPlan)}";
    }

    private static string Holds(PlanRow plan, bool byPerson, bool runsPlan)
    {
        var step = Current(plan);
        if (plan.Held is not null)
            return "The plan is paused: the person's last message came through the Cloud Link. It waits for a message from them in the app's window on this computer; until then no further step is done " +
                   $"and plan_next is refused. Say so.{(step is { State: "asked" } ? $" Their click on request {step.Request} still counts." : "")} They can end the plan with Stop plan.";
        var next = plan.Steps.FirstOrDefault(s => s.State == "pending")?.N;
        var now = step switch
        {
            { State: "running" } => $"Step {step.N} is being done right now.",
            { State: "asked" } when IsProgram(step.Tool) => $"Step {step.N} waits for the person's click on request {step.Request} (the bell, Needs you). A yes in the chat does not answer it.",
            { State: "asked" } when byPerson => $"Step {step.N} waits for the person's click on request {step.Request} in the app's window. If their new message says yes to it, call plan_next: that is their yes.",
            { State: "asked" } => $"Step {step.N} waits for the person's click on request {step.Request} in the app's window, or for a yes in their next message.",
            { State: "pending" } when plan.Due && runsPlan => $"Step {step.N} is due, and this turn is for it.",
            { State: "pending" } when plan.Due && byPerson && plan.Offer == 2 =>
                $"The plan waits for the person's word to do step {step.N}. If their new message says yes to it, call plan_next now; without their yes, do not.",
            { State: "pending" } when plan.Due && byPerson =>
                $"Step {step.N} is due. If their new message says to go on, call plan_next now; if it is about something else, the app gives you a turn for the step after this one.",
            { State: "pending" } when plan.Due => $"The plan waits for the person's word to do step {step.N}: a yes in their next message makes you do it. You cannot do it in this turn.",
            _ => $"It waits for {WaitingFor(plan)}, so no step is due and plan_next is refused now. {(next is null ? "When that has ended well, the plan is done." : $"When that has ended well, the app gives you a turn for step {next}.")}",
        };
        return byPerson ? now + " If they want the plan to end, call plan_stop; if they agree to other steps, plan_record with the whole new list, which replaces this plan." : now;
    }

    /// <summary>The plan's steps with their states, one line of at most <paramref name="max"/> characters each: every step is there, and only its text is cut.</summary>
    public static string Outline(PlanRow plan, int max = StepChars)
    {
        var current = Current(plan)?.N;
        return string.Join("\n", plan.Steps.Select(s =>
        {
            var head = $"{s.N}. {Clip(OneLine(s.Team), 40)}: ";
            var state = s.State switch
            {
                "done" => " (done)",
                "running" => " (being done now)",
                "asked" => " (waits for the person's answer)",
                "waiting" => " (started, not over yet)",
                _ => s.N != current ? " (later)" : plan.Due ? " (due now)" : " (next, not due yet)",
            };
            return head + Clip(s.Text, max - head.Length - state.Length) + state;
        }));
    }
}
