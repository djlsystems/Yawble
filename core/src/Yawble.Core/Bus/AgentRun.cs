using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Bus;

/// <summary>
/// Runs one batch for one member: one agent CLI in one sandbox (or a fake, in tests).
/// The runner calls the bus back through <see cref="RunContext"/>, whose identity comes from the run and never
/// from arguments (the gateway stamps member, run and causation).
/// </summary>
public interface IAgentRunner
{
    Task<RunResult> RunAsync(RunContext run, CancellationToken ct);
}

/// <summary>
/// A run's outcome. FailureClass (timeout, idle, stopped, credential, start_failed) goes into the
/// agent.failed payload in place of "failed"; Details (exit code, kill latency, guardrail events) goes into the
/// agent.completed / agent.failed payload as "run".
/// </summary>
public sealed record RunResult(bool Succeeded, string? Reason = null, string? FailureClass = null, IReadOnlyDictionary<string, object?>? Details = null)
{
    public static RunResult Ok { get; } = new(true);
    public static RunResult Fail(string reason) => new(false, reason);
}

/// <summary>Status of a member in its team, as the status tool reports it.</summary>
/// <param name="DecisionId">The member's newest unanswered needs_decision (message seq); StatusLine then says "Waiting on you: ...".</param>
/// <param name="WaitState">With QueuedInstructions, why they have not started (<see cref="WaitStates"/>: queued, waits-for-run,
/// held, pending); null when none waits.</param>
/// <param name="WaitsFor">With waits-for-run, the member whose run must end first.</param>
public sealed record MemberStatus(string Name, string Role, string State, int? QueuePosition, int QueuedInstructions, string? StatusLine, string? HeavyLease = null,
    long? DecisionId = null, string? WaitState = null, string? WaitsFor = null)
{
    /// <summary>The state of a member that does not run while a host task run it asked for is running or queued (in place of idle).</summary>
    public const string WaitingOnHostRunState = "waiting-on-host-run";

    /// <summary>"waiting on host run 59 (test-ref, 6m)" while a run it asked for is going and it does not run; null otherwise.</summary>
    public string? WaitingOnHostRun { get; init; }

    /// <summary>While queued: the queue waits for memory, not for a slot (null: waiting for a slot as usual).</summary>
    public Scheduling.MemoryWait? MemoryWait { get; init; }

    /// <summary>While queued: the kernel memory watchdog holds every start (null: not held). On the wire as kernelMemoryHold.</summary>
    public Ops.KernelMemoryHold? KernelMemoryHold { get; init; }
}

/// <summary>One run's view of the bus: its batch, and the tools its agent may call.</summary>
public sealed class RunContext
{
    private readonly BusEngine _engine;

    internal RunContext(BusEngine engine, long runId, MemberRef member, IReadOnlyList<Message> items)
    {
        _engine = engine;
        RunId = runId;
        Member = member;
        Items = items;
    }

    public long RunId { get; }
    public MemberRef Member { get; }

    /// <summary>The batch: up to 16 deliveries of one deliverable, oldest first. Item N in the prompt is Items[N-1].</summary>
    public IReadOnlyList<Message> Items { get; }

    /// <summary>The message that woke this run (the first item). Every message the run publishes is caused by it.</summary>
    public long Causation => Items[0].Seq;
    public long Correlation => Items[0].CorrelationId;

    /// <summary>
    /// The member's clone, workspace and branch for this run, set before the runner starts when the core has team
    /// repositories (<see cref="Teams.TeamRepoRunner"/>); null otherwise.
    /// </summary>
    public Teams.MemberCheckout? Checkout { get; internal set; }

    /// <summary>Set on a deliverable's first run when the branch sync before it conflicted: said at the top of the prompt.</summary>
    public string? SyncNote { get; internal set; }

    /// <summary>Why the member's agent does not run (its notice): the run ends with it before the runner is asked. Null for every agent that runs.</summary>
    internal string? AgentDoesNotRun { get; init; }

    /// <summary>What the run reported, carried in its agent.completed / agent.failed notice to the Manager.</summary>
    internal bool HandedBack { get; set; }
    internal List<BlockedItem> Blocked { get; } = [];

    private volatile bool _busToolsServed;
    private volatile bool _busToolsReached;

    /// <summary>
    /// Whether the run's agent reached the bus's MCP tools: null when no MCP bus server was put behind the run (a fake
    /// gateway, a runner that calls the bus directly), false when one was and the agent never listed or called a tool,
    /// true once it did either.
    /// </summary>
    public bool? ReachedBusTools => _busToolsServed ? _busToolsReached : null;

    /// <summary>An MCP bus server now serves this run's tools (its gateway's bus.yawble.internal/mcp).</summary>
    internal void BusToolsServed() => _busToolsServed = true;

    /// <summary>The agent listed the bus's tools or called one.</summary>
    internal void BusToolsReached() => _busToolsReached = true;

    /// <summary>Set when this run declared its deliverable complete: the deliverable's title and the declared text (the pull request's).</summary>
    internal (string Title, string Delivered)? Declared { get; set; }

    /// <summary>
    /// Set (under the gate) when this Manager run's declaration made the deliverable's retrospective due in the run itself: that
    /// deliverable. The run end decides whether it was done (<see cref="RetroDigestRead"/> and a good end) or a retro item takes over.
    /// </summary>
    internal long? RetroDue { get; set; }

    /// <summary>The run read the digest of <see cref="RetroDue"/> after the declaration (under the gate).</summary>
    internal bool RetroDigestRead { get; set; }

    /// <summary>The prompt text for the batch: a single item as is, several as numbered items.</summary>
    public string Prompt => BatchText.Render(Items);

    public Task<Message> TellAsync(string member, string instruction, CancellationToken ct = default) =>
        _engine.TellAsync(this, member, instruction, ct);

    /// <summary>Tell, for a board card (claims a planned card for the member).</summary>
    public Task<Message> TellAsync(string member, string instruction, long? card, CancellationToken ct = default) =>
        _engine.TellAsync(this, member, instruction, ct, card is { } id ? new System.Text.Json.Nodes.JsonObject { ["card"] = id } : null);

    internal BusEngine Engine => _engine;

    /// <summary>The deliverable this run is part of (its first item's).</summary>
    public long Deliverable => Items.Count > 0 ? Items[0].CorrelationId : 0;

    /// <summary>wake_me: be told the note again in this deliverable after <paramref name="minutes"/>.</summary>
    public Task<DateTimeOffset> WakeMeAsync(int minutes, string note, CancellationToken ct = default) =>
        _engine.WakeMeAsync(this, minutes, note, ct);

    /// <summary>
    /// The board card this run was assigned: the card the Manager's tell carried, when the run's instructions name exactly one
    /// card; null when none or several. An omitted card on progress, blocked and handback defaults to it.
    /// </summary>
    public long? Card
    {
        get
        {
            var cards = Items.Where(m => m.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal))
                .Select(m => Yawble.Core.Board.BoardProjector.NamedCardId(ParsePayload(m.Payload)))
                .Where(c => c is not null).Distinct().ToList();
            return cards.Count == 1 ? cards[0] : null;
        }
    }

    private static System.Text.Json.Nodes.JsonObject? ParsePayload(string payload)
    {
        try { return System.Text.Json.Nodes.JsonNode.Parse(payload) as System.Text.Json.Nodes.JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>progress, optionally on a named card (refused when it is not the member's own card of its team); omitted: the run's card.</summary>
    public Task<Message> ProgressAsync(string status, CancellationToken ct = default) => ProgressAsync(status, null, ct);

    public Task<Message> ProgressAsync(string status, long? card, CancellationToken ct = default)
    {
        card ??= Card;
        return _engine.ReportAsync(this, MessageTypes.Progress, card is null ? new { status } : new { status, card }, ct, statusLine: status, card: card);
    }

    public Task<Message> HandbackAsync(string delivered, CancellationToken ct = default) => HandbackAsync(delivered, null, ct);

    public Task<Message> HandbackAsync(string delivered, long? card, CancellationToken ct = default) =>
        _engine.HandbackAsync(this, delivered, card ?? Card, ct);

    public Task<Message> BlockedAsync(string reason, int? item = null, CancellationToken ct = default) => BlockedAsync(reason, item, null, ct);

    public Task<Message> BlockedAsync(string reason, int? item, long? card, CancellationToken ct = default) =>
        _engine.BlockedAsync(this, reason, item, card ?? Card, ct);

    /// <summary>blocked naming the requests the person approves (ids like "host:97", "tool:3", "folder:2", "ask:12"): the block clears when none is pending.</summary>
    public Task<Message> BlockedAsync(string reason, int? item, long? card, IReadOnlyList<string>? requests, CancellationToken ct = default) =>
        _engine.BlockedAsync(this, reason, item, card ?? Card, ct, requests);

    /// <summary>
    /// blocked as the tool makes it: with the one plain sentence for the person (required of a Manager) and the deliverables the
    /// person is asked to close (the Manager's only). Checked as the tool's call is.
    /// </summary>
    public Task<Message> BlockedAsync(string reason, int? item, long? card, IReadOnlyList<string>? requests, string? sentence, IReadOnlyList<long>? closes, CancellationToken ct = default) =>
        _engine.BlockedAsync(this, reason, item, card ?? Card, requests, sentence, closes, ct);

    public Task<Message> NeedsDecisionAsync(string question, CancellationToken ct = default) =>
        _engine.ReportAsync(this, MessageTypes.NeedsDecision, new { question }, ct, statusLine: "needs decision: " + question);

    /// <summary>
    /// A decision with a summary, 2-4 options and details (DecisionAsk); a question-only ask is stored as its question alone.
    /// An option whose action does not apply on this computer is refused and nothing is asked.
    /// </summary>
    public Task<Message> NeedsDecisionAsync(DecisionAsk ask, CancellationToken ct = default)
    {
        ask.RefuseActionsNotFor(_engine.RunsOn);
        return ask.Close is not null ? _engine.AskCloseOverFailAsync(this, ask, ct) // tied to a tester's FAIL
            : ask is { Summary: null, Options: null, Details: null }
                ? NeedsDecisionAsync(ask.Question, ct)
                : _engine.ReportAsync(this, MessageTypes.NeedsDecision, ask.ToPayload(), ct, statusLine: "needs decision: " + ask.Headline);
    }

    public Task<Message> DeliverableCompleteAsync(string delivered, CancellationToken ct = default) =>
        _engine.DeliverableCompleteAsync(this, delivered, null, null, ct);

    /// <summary>
    /// deliverable_complete for another deliverable of the team (the Manager only), on the person's own words that it is
    /// finished: <paramref name="deliverable"/> null, or this run's own, is the plain call and <paramref name="personSaid"/> is not read.
    /// </summary>
    public Task<Message> DeliverableCompleteAsync(string delivered, long? deliverable, string? personSaid, CancellationToken ct = default) =>
        _engine.DeliverableCompleteAsync(this, delivered, deliverable, personSaid, ct);

    /// <summary>
    /// The run's idle watchdog, set by the launcher (null for a fake runner): the heavy-work lease holds it while the
    /// run waits in the lease's queue.
    /// </summary>
    public IRunIdleClock? IdleClock { get; internal set; }

    /// <summary>
    /// The run's time limit and what is left of it, set by the launcher beside <see cref="IdleClock"/> (null for a fake
    /// runner, a probe): the heavy-work lease tells it when the run joins and leaves its queue.
    /// </summary>
    public IRunTime? RunTime { get; internal set; }

    /// <summary>lease: the computer's heavy-work slots (acquire, wait, release, status), with a queue.</summary>
    public Task<string> LeaseAsync(string action, string? what, CancellationToken ct = default) => _engine.LeaseAsync(this, action, what, ct);

    /// <summary>deliverable_show: one of the team's deliverables, every message oldest first (none when it is not the team's).</summary>
    public Task<IReadOnlyList<Message>> DeliverableShowAsync(long correlation, CancellationToken ct = default) =>
        _engine.DeliverableShowAsync(this, correlation, ct);

    public Task<IReadOnlyList<MemberStatus>> StatusAsync(CancellationToken ct = default) =>
        _engine.TeamStatusAsync(Member.TeamId, ct);

    /// <summary>The Manager adds a member to its team (refused for anyone else).</summary>
    public Task<MemberRow> HireAsync(string name, string? cli, string? instructions, CancellationToken ct = default) =>
        _engine.HireAsync(this, name, cli, instructions, ct);

    /// <summary>The Manager hires as a role: required when the team has a hire list, whose row gives the agent, model and job.</summary>
    public Task<MemberRow> HireAsync(string? name, string? cli, string? instructions, string? role, CancellationToken ct = default) =>
        _engine.HireAsync(this, name, cli, instructions, ct, role);

    /// <summary>The agent CLIs the Manager may hire, and whether each can run on this computer now.</summary>
    public Task<IReadOnlyList<AgentChoice>> HiringAsync(CancellationToken ct = default) => _engine.HiringAsync(ct);

    /// <summary>The team's hire list (with each row's agent readiness) and every agent's readiness.</summary>
    public Task<HiringOffer> HiringOfferAsync(CancellationToken ct = default) => _engine.HiringOfferAsync(this, ct);

    /// <summary>The skills offered to this member (skills_list), and one of them by name (skills_get).</summary>
    public IReadOnlyList<Skills.Skill> Skills() => _engine.SkillsFor(Member);

    public Skills.Skill Skill(string name) => _engine.SkillForRun(this, name);

    /// <summary>
    /// The team's lessons (its team_retros skill) for the run's prompt, null when there are none. Reading them
    /// records the version this run saw: team_retros_write is refused once the text changed since (a person's edit).
    /// </summary>
    public string? Lessons() => _engine.LessonsFor(this);

    /// <summary>The team_retros version this run last read (its prompt, skills_get team_retros); null before it read it.</summary>
    internal int? RetrosSeenVersion { get; set; }

    /// <summary>team_retros_write: the Manager writes the whole new text of its own team's team_retros.</summary>
    public Task<string> TeamRetrosWriteAsync(string text, CancellationToken ct = default) => _engine.TeamRetrosWriteAsync(this, text, ct);

    /// <summary>The version of each lesson topic (lessons-&lt;topic&gt;) this run last read or wrote: a write is refused once the topic changed since.</summary>
    internal Dictionary<string, int> LessonTopicsSeen { get; } = new(StringComparer.Ordinal);

    /// <summary>team_lessons_topic_write: the Manager writes (or, with an empty text, removes) one of its team's lesson topics.</summary>
    public Task<string> TeamLessonsTopicWriteAsync(string topic, string? about, string text, CancellationToken ct = default) =>
        _engine.TeamLessonsTopicWriteAsync(this, topic, about, text, ct);

    /// <summary>The member's standing instructions (its job on the team), set by the person or by the Manager's hire.</summary>
    public string Instructions { get; internal set; } = "";

    /// <summary>What the person approved for the team once and for all (0024); given to the Manager's runs only.</summary>
    public IReadOnlyList<string> Approvals { get; internal set; } = [];

    /// <summary>The member's questions to the person in this deliverable that are not answered yet (seq, question).</summary>
    public IReadOnlyList<(long Seq, string Question)> OpenQuestions { get; internal set; } = [];

    /// <summary>The team's bottleneck line (Teams.Bottleneck) when this Manager's run was admitted; null for a member or when there is none.</summary>
    public string? Bottleneck { get; internal set; }

    /// <summary>
    /// For a run of work an earlier run put back to wait for the heavy-work lease (it ended still queued for it): that wait,
    /// from the earlier run's end to this run's start. It is part of this run's lease waits. Null otherwise.
    /// </summary>
    public ActivitySpan? PutBackWait { get; internal set; }
}

/// <summary>A run's idle watchdog as the bus sees it: held while the run waits for the heavy-work lease.</summary>
public interface IRunIdleClock
{
    /// <summary>Stop counting idle time (the run waits for the lease, not for itself).</summary>
    void Hold();

    /// <summary>Count again, from a full window now.</summary>
    void Resume();

    /// <summary>
    /// The run's quiet stretches so far, as of <paramref name="now"/>: each gap of no activity of at least
    /// <see cref="RunActivitySpans.StallAfter"/> (from the last sign of activity to the next one, or to now), and each wait
    /// in the lease's queue. None for a clock that does not keep them.
    /// </summary>
    RunActivitySpans Spans(DateTimeOffset now) => RunActivitySpans.None;
}

/// <summary>
/// One agent run's time limit (compute.wallTimeoutSec) as work time: the time since the run's start minus the time it
/// waited in the heavy-work lease's queue. The run ends when work time reaches <see cref="Limit"/>, or when the time since
/// its start reaches <see cref="Bound"/> (<see cref="RunTimeRules.Bound"/>), waits included. Both are measured in elapsed
/// time (the clock's timestamps), so setting the computer's clock changes neither. Read from the supervisor's thread at
/// every poll: no member takes the bus gate.
/// </summary>
public interface IRunTime
{
    /// <summary>The run's own limit of work time.</summary>
    TimeSpan Limit { get; }

    /// <summary>The longest the run lasts from its start, waits included.</summary>
    TimeSpan Bound { get; }

    /// <summary>The clock time the supervisor started the run's time at, to show; null before. Never measure from it: use <see cref="Elapsed"/>.</summary>
    DateTimeOffset? Started { get; }

    /// <summary>The time that has passed since the run began, waits included; null before it began. A change of the computer's clock does not touch it.</summary>
    TimeSpan? Elapsed { get; }

    /// <summary>The run's time now, every part of it as of the same moment.</summary>
    RunTimeReading Read();

    /// <summary>The supervisor starts the run's time (once; a second call changes nothing).</summary>
    void Begin();

    /// <summary>The run joins the lease's queue (a call while it is queued changes nothing).</summary>
    void QueueJoined();

    /// <summary>The run leaves the lease's queue: it was granted the lease, gave up its place or ended (a call while not queued changes nothing).</summary>
    void QueueLeft();
}

/// <summary>A run's time at one moment.</summary>
/// <param name="Queued">The total time the run has been queued for the lease, a wait still going included.</param>
/// <param name="WorkLeft">Work time left of <see cref="IRunTime.Limit"/>; zero or less when it is reached.</param>
/// <param name="BoundLeft">Time left to <see cref="IRunTime.Bound"/>; zero or less when it is reached.</param>
public readonly record struct RunTimeReading(TimeSpan Queued, TimeSpan WorkLeft, TimeSpan BoundLeft);

/// <summary>The rules every user of a run's time limit shares.</summary>
public static class RunTimeRules
{
    /// <summary>
    /// The longest a run lasts from its start, waits included: the limit, or four times it up to the policy's own ceiling
    /// (<see cref="Policy.FloorRules.TimeoutCeilingSec"/>), whichever is more. The sandbox request's timeout, the gateway token's
    /// life and the doctor's check follow it.
    /// </summary>
    public static TimeSpan Bound(TimeSpan limit)
    {
        var ceiling = TimeSpan.FromSeconds(Policy.FloorRules.TimeoutCeilingSec);
        var four = TimeSpan.FromTicks(limit.Ticks > long.MaxValue / 4 ? long.MaxValue : limit.Ticks * 4);
        var scaled = four < ceiling ? four : ceiling;
        return limit > scaled ? limit : scaled;
    }

    public static TimeSpan Bound(int limitSec) => Bound(TimeSpan.FromSeconds(limitSec));
}

/// <summary>A stretch of a run's time, start to end.</summary>
public sealed record ActivitySpan(DateTimeOffset Start, DateTimeOffset End);

/// <summary>A run's stalls (no activity for at least <see cref="StallAfter"/>) and its waits for the heavy-work lease.</summary>
public sealed record RunActivitySpans(IReadOnlyList<ActivitySpan> Stalls, IReadOnlyList<ActivitySpan> Holds)
{
    /// <summary>How long a run may show no sign of activity before that time counts as Stalled.</summary>
    public static readonly TimeSpan StallAfter = TimeSpan.FromMinutes(10);

    public static RunActivitySpans None { get; } = new([], []);
}

/// <summary>
/// A run working now, and its quiet stretches so far (the board's live Stalled and Waiting-for-a-slot bands). Or a
/// member waiting in the run queue now for work in <paramref name="Deliverable"/>: <paramref name="QueuedSince"/> is when it
/// joined (no run row exists before admission), so that wait is Waiting for a slot live; its Spans are none.
/// </summary>
public sealed record LiveRunActivity(string Team, string Member, long Deliverable, RunActivitySpans Spans, DateTimeOffset? QueuedSince = null);

/// <summary>An item of a batch the member gave up on with blocked (item is null when it gave up the whole run).</summary>
public sealed record BlockedItem(int? Item, string? Instruction, string Reason);

/// <summary>
/// The prompt text of a batch. Instructions show their text; the notices a Manager is woken by
/// (a hand-back, a run that completed or failed, with the items its member blocked) are shown as one sentence each,
/// naming the member, so a Manager woken by several at once reads them as numbered items.
/// </summary>
public static class BatchText
{
    public static string InstructionPayload(string text) => JsonSerializer.Serialize(new { text });

    /// <summary>An instruction with more than its text: the board card it is for (card), or what a note to the Manager
    /// is about (about: a card; item: a backlog item).</summary>
    public static string InstructionPayload(string text, System.Text.Json.Nodes.JsonObject? extra)
    {
        if (extra is null) return InstructionPayload(text);
        var o = new System.Text.Json.Nodes.JsonObject { ["text"] = text };
        foreach (var (k, v) in extra) o[k] = v?.DeepClone();
        return o.ToJsonString();
    }

    public static string TextOf(Message message)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(message.Payload);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return $"[{message.Type} from {message.Source}] {message.Payload}";
        }
        string? S(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var who = message.Source == MessageTypes.PersonSource ? "The person"
            : message.Source.Contains('/') ? message.Source[(message.Source.IndexOf('/') + 1)..] : message.Source;

        if (message.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal))
        {
            var card = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("card", out var c) && c.TryGetInt64(out var id) ? id : (long?)null;
            return card is { } n ? $"[card {n}] {S("text") ?? ""}" : S("text") ?? message.Payload;
        }
        switch (message.Type)
        {
            case MessageTypes.Handback:
                return $"{who} handed back: {S("delivered")}";
            case MessageTypes.Progress:
                return $"{who}: {S("status")}";
            case MessageTypes.NeedsDecision:
                return $"{who} asks the person: {S("question")}";
            case MessageTypes.Blocked:
                return $"{who} is blocked{ItemPart(root)}: {S("reason")}";
            case MessageTypes.DeliverableCompleted:
                return $"{who} declared the deliverable complete: {S("delivered")}";
            case MessageTypes.Completed:
            case MessageTypes.Failed:
            {
                var sb = new StringBuilder();
                if (message.Type == MessageTypes.Completed) sb.Append(who).Append("'s run ended.");
                else if (S("failureClass") == FailureClasses.Interrupted)
                    sb.Append(who).Append("'s run was interrupted: the app stopped while it ran, so its work is unfinished. Tell it again if the work is still needed.");
                else if (S("failureClass") == FailureClasses.NotBroughtIn)
                    sb.Append(who).Append("'s run finished, but ").Append(S("reason")).Append('.');
                else if (RateLimitedRun.Is(S("failureClass"), S("reason")))
                {
                    // The member waits until run.retryAfter (the reason names no time). This is not a failed try.
                    sb.Append(who).Append("'s run is rate limited: ").Append(S("reason")).Append(". The member waits until ")
                        .Append(RetryAfterText(root) ?? "the limit resets").Append("; do not tell the member to resume before then.");
                    return sb.ToString();
                }
                else if (Policy.AgentClis.IsRunRefusal(S("failureClass"), S("reason")))
                {
                    // Final: no run of this member starts until the person chooses another agent for it.
                    sb.Append(who).Append(" cannot start: ").Append(S("reason"))
                        .Append(" Only the person can choose another agent for it. Do not give ")
                        .Append(who).Append(" a new card until they have.");
                    return sb.ToString();
                }
                else if (Policy.PolicyStore.IsRefusedStart(S("failureClass"), S("reason")))
                {
                    // The launch was refused. The member stays unable to start until a policy save.
                    sb.Append(who).Append(" cannot start: ").Append(S("reason"))
                        .Append(". Open that member's settings on the Guardrails tab. Do not give ")
                        .Append(who).Append(" a new card until the policy changes.");
                    return sb.ToString();
                }
                else
                {
                    sb.Append(who).Append("'s run failed: ").Append(S("reason")).Append('.');
                    // A usage limit's reason names no time: the agent reads the instant here.
                    if (S("failureClass") == FailureClasses.Rate && RetryAfterText(root) is { } back) sb.Append(" It may run again from ").Append(back).Append('.');
                }
                if (root.TryGetProperty("handedBack", out var hb) && hb.ValueKind == JsonValueKind.False)
                {
                    sb.Append(" It did not hand back.");
                    if (root.TryGetProperty("wake", out var wk) && wk.ValueKind == JsonValueKind.Object)
                        sb.Append(" It is not stuck: it asked to be woken at ").Append(wk.GetProperty("at").GetString())
                          .Append(" to \"").Append(wk.GetProperty("note").GetString()).Append("\". Wait for that; do not tell it again.");
                }
                // The host's push to the team repository's origin after the run (TeamRepoRunner.PushDetail).
                if (root.TryGetProperty("run", out var details) && details.ValueKind == JsonValueKind.Object
                    && details.TryGetProperty("push", out var push) && push.ValueKind == JsonValueKind.Object)
                {
                    string Names(string key) => push.TryGetProperty(key, out var a) && a.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", a.EnumerateArray().Select(x => x.GetString())) : "";
                    var reason = push.TryGetProperty("reason", out var pr) && pr.ValueKind == JsonValueKind.String
                        ? Teams.PushRefusal.Shown(pr.GetString()) : null;
                    switch (push.TryGetProperty("result", out var res) ? res.GetString() : null)
                    {
                        case "Published":
                            sb.Append(" The app pushed ").Append(Names("branches")).Append(" to origin.");
                            break;
                        case "Rejected":
                            var refused = Names("branches");
                            // The branches are named just before: a reason that is all of theirs does not name them again.
                            if (reason is not null && refused.Length > 0 && reason.StartsWith(refused + ": ", StringComparison.Ordinal))
                                reason = reason[(refused.Length + 2)..];
                            sb.Append(" Origin refused ").Append(refused).Append(" (").Append(reason ?? "no reason was recorded")
                                .Append("; never force-pushed, the person must sort it out)");
                            if (Names("published") is { Length: > 0 } went) sb.Append("; pushed ").Append(went);
                            sb.Append('.');
                            break;
                        case "PushFailed":
                            sb.Append(" The push to origin failed (it is tried again after the next run): ").Append(reason ?? "no reason was recorded").Append('.');
                            break;
                    }
                }
                if (root.TryGetProperty("blocked", out var blocked) && blocked.ValueKind == JsonValueKind.Array)
                {
                    foreach (var b in blocked.EnumerateArray())
                    {
                        var reason = b.TryGetProperty("reason", out var r) ? r.GetString() : null;
                        var instruction = b.TryGetProperty("instruction", out var ins) && ins.ValueKind == JsonValueKind.String ? ins.GetString() : null;
                        sb.Append(" Blocked").Append(ItemPart(b));
                        if (instruction is not null) sb.Append(" (\"").Append(Shorten(instruction)).Append("\")");
                        sb.Append(": ").Append(reason).Append('.');
                    }
                }
                return sb.ToString();
            }
            default:
                return $"[{message.Type} from {message.Source}] {message.Payload}";
        }
    }

    /// <summary>run.retryAfter of a failed row as an agent reads it ("2026-06-01 12:05:00 UTC"); null when it has none that parses.</summary>
    private static string? RetryAfterText(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.Object
        && run.TryGetProperty("retryAfter", out var r) && r.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC" : null;

    private static string ItemPart(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("item", out var i) && i.ValueKind == JsonValueKind.Number ? $" on item {i.GetInt32()}" : "";

    private static string Shorten(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 80 ? line : line[..77] + "...";
    }

    public static string Render(IReadOnlyList<Message> items)
    {
        if (items.Count == 1) return TextOf(items[0]);
        var sb = new StringBuilder();
        sb.Append("Instructions sent while you were busy arrive as ONE run with ").Append(items.Count).Append(" numbered items. ")
          .Append("Each item is yours: do it, or give up just that one with blocked and its item number.\n");
        for (var i = 0; i < items.Count; i++) sb.Append('\n').Append(i + 1).Append(". ").Append(TextOf(items[i])).Append('\n');
        return sb.ToString();
    }
}

/// <summary>
/// A transcript rate limit, as distinct from a usage limit. Both record failure class "rate".
/// The transcript's reason says "rate limited"; run.retryAfter is the instant to come back.
/// A usage limit's reason does not say that, and is not held.
/// </summary>
public static class RateLimitedRun
{
    /// <summary>The words a transcript rate limit's reason contains.</summary>
    public const string Marker = "rate limited";

    public static bool Is(string? failureClass, string? reason) =>
        failureClass == FailureClasses.Rate
        && reason is not null
        && reason.Contains(Marker, StringComparison.Ordinal);

    /// <summary>run.retryAfter on a failed row, when it parses.</summary>
    public static bool TryRetryAfter(JsonObject? payload, out DateTimeOffset retryAt)
    {
        retryAt = default;
        if (payload?["run"]?["retryAfter"] is not JsonValue v || !v.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
            return false;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out retryAt);
    }
}

/// <summary>A request for an interactive session: its queue position, and when it is admitted and ends.</summary>
public sealed class SessionTicket
{
    private readonly BusEngine _engine;
    private readonly TaskCompletionSource<bool> _admitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal SessionTicket(BusEngine engine, MemberRef member)
    {
        _engine = engine;
        Member = member;
    }

    public MemberRef Member { get; }

    /// <summary>True once admitted (holds a slot); false if withdrawn before that.</summary>
    public Task<bool> Admission => _admitted.Task;

    /// <summary>Completes when the session has ended and given its slot back (or was withdrawn).</summary>
    public Task Completion => _ended.Task;

    /// <summary>"waiting for a run slot (position N)"; null once admitted or withdrawn.</summary>
    public Task<int?> PositionAsync() => _engine.SessionPositionAsync(this);

    /// <summary>While queued: what the queue waits for when it is memory, not a slot; null otherwise (or once admitted or withdrawn).</summary>
    public Task<Scheduling.MemoryWait?> MemoryWaitAsync() => _engine.SessionMemoryWaitAsync(this);

    /// <summary>While queued: the kernel memory watchdog's hold when it holds every start; null otherwise (or once admitted or withdrawn).</summary>
    public Task<Ops.KernelMemoryHold?> KernelMemoryHoldAsync() => _engine.SessionKernelHoldAsync(this);

    /// <summary>The person closes the window before the session started.</summary>
    public Task WithdrawAsync() => _engine.WithdrawSessionAsync(this);

    /// <summary>Why the session was admitted but never started (a restart of the member's branch began while it waited); null when it started.</summary>
    public string? StartRefusal { get; private set; }

    internal void RefusedToStart(string why) => StartRefusal = why;

    internal void Admitted() => _admitted.TrySetResult(true);

    internal void Withdrawn()
    {
        _admitted.TrySetResult(false);
        _ended.TrySetResult();
    }

    internal void Ended() => _ended.TrySetResult();
}
