using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Scheduling;
using Yawble.Core.Triggers;
using static Yawble.Core.Bus.MessageFields;
using static Yawble.Core.Bus.BusFacts;

namespace Yawble.Core.Bus;

public sealed class BusOptions
{
    /// <summary>app.maxConcurrentAgents, read at every admission. The core passes Scheduling.PolicyRunLimit (the global policy).</summary>
    public Func<int> MaxConcurrentAgents { get; init; } = () => RunScheduler.DefaultMaxConcurrentAgents;

    /// <summary>app.heavyWorkAtOnce: how many runs may hold the heavy-work lease at once (1-16), read at every lease call.</summary>
    public Func<int> HeavyWorkAtOnce { get; init; } = () => 1;

    /// <summary>
    /// The memory budget's start gate, asked at an admission that has a free slot. While a budget is set it lets one run
    /// start per memory measure. The default never holds a run back.
    /// </summary>
    public Scheduling.RunMemoryGate MemoryGate { get; init; } = Scheduling.RunMemoryGate.Open;

    /// <summary>
    /// The kernel memory hold (Scheduling.KernelHoldGate), asked at every admission with a queued entry: while it answers
    /// a hold, nothing queued starts. The default never holds.
    /// </summary>
    public Func<Ops.KernelMemoryHold?> KernelHold { get; init; } = Scheduling.KernelHoldGate.Open;

    /// <summary>The causation depth limit. 0 turns it off.</summary>
    public int DepthLimit { get; init; } = 200;

    /// <summary>Tell a deliverable's owner, once, when its run ends with the deliverable open and nobody working it (on by default).</summary>
    public bool IdleOffer { get; init; } = true;

    /// <summary>
    /// The stall watcher: an open deliverable with nothing in motion for the grace period gets a nudge for its Manager, then
    /// is raised to the person (<see cref="DeliverableStallWatch"/>). Off by default; the core's bus (BusHost) turns it on.
    /// </summary>
    public bool StallWatch { get; init; }

    /// <summary>Queue a retro item for the team's Manager when a deliverable_complete is accepted (on by default).</summary>
    public bool Retros { get; init; } = true;

    /// <summary>The completed deliverables that bring a test-health review (the team settings hold no per-team value for it).</summary>
    public int TestHealthReviewEvery { get; init; } = BusEngine.DefaultTestHealthReviewEvery;

    /// <summary>Whether the team has a test run record, for the review. Null: asks the host's task store.</summary>
    public Func<long, bool>? HasTestRuns { get; init; }

    /// <summary>How long an open deliverable runs before an eventful stretch of it gets a checkpoint retro item (and between two).</summary>
    public TimeSpan RetroCheckpointEvery { get; init; } = BusEngine.DefaultCheckpointEvery;

    /// <summary>The most deliveries of one deliverable in one run.</summary>
    public int BatchLimit { get; init; } = 16;

    /// <summary>The pump is woken in process after every commit; this poll is only the safety net.</summary>
    public TimeSpan SafetyPoll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A run that ends before its agent started (<see cref="FailureClasses.NotStarted"/>) is tried again this many times,
    /// <see cref="NotStartedRetryDelay"/> apart, before it is reported failed. Its deliveries stay queued in between, so a
    /// Manager's own run cannot leave its deliverable with nobody working it.
    /// </summary>
    public int NotStartedRetries { get; init; } = 2;

    public TimeSpan NotStartedRetryDelay { get; init; } = TimeSpan.FromSeconds(20);

    public Action<string>? Log { get; init; }

    /// <summary>
    /// Seals the teams' environment values in the database, with its key in the computer's credential store. The core
    /// always gives one. Without one (a bus in a test of something else) the values are stored as given.
    /// </summary>
    public Teams.TeamEnvVault? EnvVault { get; init; }

    /// <summary>A hold of the bus gate at least this long is reported in the Diagnostics log, with who held it.</summary>
    public TimeSpan SlowGateHold { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// The longest a screen's read waits for the gate to take the engine's state as it is now. A read that meets a
    /// longer hold answers from the state at the gate's last release.
    /// </summary>
    public TimeSpan ScreenGateWait { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>At most one slow-hold line is written in this time; the next line says how many it stands for.</summary>
    public TimeSpan SlowGateReportEvery { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The agent CLIs on this computer and whether each can run now (the Agents dialog's detection), for the Manager's
    /// <c>hiring</c> tool. Null in tests and when the core has no detector: then every preset is offered unchecked.
    /// </summary>
    public Func<CancellationToken, Task<IReadOnlyList<AgentChoice>>>? AvailableAgents { get; init; }

    /// <summary>The team repositories (the Git dialog's actions). Null in a core without an app data folder.</summary>
    public Teams.TeamRepos? Repos { get; init; }

    /// <summary>The skills agents load with skills_list / skills_get. Null: only the manager and member role texts.</summary>
    public Skills.SkillCatalog? Skills { get; init; }
}

/// <summary>One agent CLI the Manager may hire: its preset id, whether it can run here now, and why not.</summary>
public sealed record AgentChoice(string Cli, bool Ready, string Detail);

/// <summary>
/// The bus and the member runtimes for every team, in one process.
///
/// One gate serialises every state change, so the pump, the scheduler, run endings and tool calls never
/// interleave. Runners execute outside the gate and call back in through <see cref="RunContext"/>.
/// The reads the screens poll do not run under it: they take a copy of the in-memory state and read the database on
/// a read-only connection of their own.
///
/// Delivery: the pump writes a pending delivery in the same transaction that moves the cursor;
/// a member with undelivered work enters the global run_queue; the scheduler admits the oldest entry whenever a
/// slot is free; admission takes a batch of up to 16 deliveries of the oldest deliverable and marks them started.
/// A restart reports every run left open as interrupted (at most once after a run starts) and re-offers
/// deliveries that never started (at least once until then). The queue is a table, so it keeps its order.
/// </summary>
public sealed partial class BusEngine : IAsyncDisposable
{
    private readonly BusStore _store;
    private readonly IAgentRunner _runner;
    private readonly BusOptions _options;

    /// <summary>The team repositories (the Git dialog). Null in a core without an app data folder.</summary>
    public Teams.TeamRepos? Repos => _options.Repos;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<long, ActiveRun> _active = [];

    /// <summary>Members whose last run did not start its agent: their deliveries wait until this wait is over, then go again.</summary>
    private readonly Dictionary<long, ElapsedWait> _notStartedUntil = [];

    /// <summary>What the pump's own waits are measured on: a run's next try, the stall check (tests set their own).</summary>
    internal TimeProvider ElapsedClock
    {
        get => _stall.ElapsedClock;
        set => _stall.ElapsedClock = value;
    }

    /// <summary>
    /// Members whose run ended while queued for the heavy-work lease, with the instructions (seqs) put back on their queue:
    /// those wait until a lease place is free (none queued, a place not held), oldest first, one member per free place.
    /// Other work for the member goes at once. Since: when the run ended; Deliverable: the run's. Under the gate; in memory
    /// (a restart lets them go).
    /// </summary>
    private readonly List<(long MemberId, string Subscriber, HashSet<long> Seqs, DateTimeOffset Since, long Deliverable)> _leaseWaiters = [];

    /// <summary>
    /// Members let go from <see cref="_leaseWaiters"/> into the run queue: since when their put-back work waited and in which
    /// deliverable, for their next run there (RunContext.PutBackWait). Taken by that member's next admission. Under the gate.
    /// </summary>
    private readonly Dictionary<long, (DateTimeOffset Since, long Deliverable)> _putBackWaits = [];

    /// <summary>The lease places an acquire would be given at once now: none while anyone waits in its queue.</summary>
    private int LeasePlacesFree() =>
        _lease.Queue.Count > 0 ? 0 : Math.Max(1, _lease.HeavyAtOnceRead) - _lease.Holders.Count;

    /// <summary>Each member's status line. Written under the gate; a screen's read takes a member's line without it.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _statusLines = new();
    private Task? _pump;
    private volatile bool _stopping;

    private sealed record ActiveRun(RunContext Context, CancellationTokenSource Cancel, Task Task);

    public BusEngine(BusStore store, IAgentRunner runner, BusOptions? options = null)
    {
        _store = store;
        _runner = runner;
        _options = options ?? new BusOptions();
        _callLimits = new AgentCallLimits(_store.Clock, _options.Repos, () => Integrations, () => Audit);
        _expiry = new DeliverableExpirySweep(_store, Publish, () => LiveRuns, Log, GateIsHeld, StopRunsOfEnded) { Expired = RetroAfterEndUnderGate };
        _stall = new DeliverableStallWatch(_store, Publish, TeamStallFacts, Log, GateIsHeld, _options.DepthLimit) { PendingRequests = PendingRequestIds, DeliverableWorked = DeliverableWorked };
        _lease = new HeavyLease(_store.Clock, _options.HeavyWorkAtOnce, runId => _active.ContainsKey(runId),
            (key, member) => new RunContext(this, key, member, []), GateIsHeld);
        _triggers = new TriggerSweep(_store, Publish, Signal, IsBusy, Log, _options.Repos, () => ScriptMembers, GateIsHeld)
        {
            AgentKeys = AgentKeys,
            Ask = RaiseDecision,
        };
        _hiring = new HiringRules(_store, CheckCli, () => NameRandom);
        _reads = new BusReadModel(_options, () => Board, memberId => _statusLines.GetValueOrDefault(memberId));
        Screens = new BusScreens(this, _reads, new DeliverablesPageReader(_options, () => Board));
    }

    // ------------------------------------------------------------------ lifecycle

    /// <summary>Recovers from the last process (interrupted runs, re-offered deliveries), then starts the pump.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        IReadOnlyList<(MemberRef, long)> cutOffDeclarations = [];
        await WithGate(() =>
        {
            NormalizeTeamNames();
            SeedStatusLines();
            RepairCursorsPastTheEnd(); // before Recover appends and before the first pump
            cutOffDeclarations = Recover();
            ResumeDrains();
            Pump();
            Schedule();
        }, ct);
        _pump = Task.Run(PumpLoopAsync, CancellationToken.None);
        await QueueRetrosOfCutOffRunsAsync(cutOffDeclarations, ct);
    }

    /// <summary>
    /// Stops the pump and cancels every run WITHOUT recording an outcome, as a process exit would. Runs left open
    /// are reported interrupted by the next <see cref="StartAsync"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        await _stop.CancelAsync();
        Task[] tasks;
        await _gate.WaitAsync();
        try
        {
            foreach (var run in _active.Values) await run.Cancel.CancelAsync();
            tasks = [.. _active.Values.Select(r => r.Task), .. StopSessionsForShutdown(), .. _pump is null ? [] : new[] { _pump }];
        }
        finally
        {
            ReleaseGate();
        }
        try
        {
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
            // A runner that ignores cancellation must not keep the core from stopping.
        }
        // A screen's read in flight ends first: the store closes its reader's connection too.
        await Screens.WhenNoReadRunsAsync(_store.Dispose);
    }

    /// <summary>
    /// The status lines live in memory; after a restart each member's card shows its last report from the log again,
    /// worded as the live code words it (<see cref="StatusLineOf"/>). One bounded query per member.
    /// </summary>
    private void SeedStatusLines()
    {
        foreach (var member in _store.AllMembers())
        {
            if (_statusLines.ContainsKey(member.Id)) continue;
            if (_store.LastStatusReport(member) is { } report && StatusLineOf(report) is { Length: > 0 } line) _statusLines[member.Id] = line;
        }
    }

    /// <summary>The status line a message of <see cref="BusStore.StatusLineTypes"/> set when it was published.</summary>
    internal static string? StatusLineOf(Message m)
    {
        string? Field(string name)
        {
            try
            {
                using var doc = JsonDocument.Parse(m.Payload);
                return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(name, out var v)
                    && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return m.Type switch
        {
            MessageTypes.Handback => Field("delivered") is { } d ? "handed back: " + d : null,
            MessageTypes.Blocked => Field("reason") is { } r ? "blocked: " + r : null,
            MessageTypes.Progress => Field("status"),
            MessageTypes.NeedsDecision => Field("question") is { } q ? "needs decision: " + q : null,
            MessageTypes.DeliverableCompleted => Field("delivered") is { } d ? "declared complete: " + d : null,
            _ => null,
        };
    }

    /// <summary>Marks the runs left running interrupted; returns the deliverables a cut-off Manager run had declared complete.</summary>
    private List<(MemberRef, long)> Recover()
    {
        var interrupted = new List<(MemberRef, Message)>();
        var declared = new List<(MemberRef, long)>();
        foreach (var run in _store.Runs("running"))
        {
            var member = _store.Member(run.MemberId);
            if (member is { Role: MemberRole.Manager }) declared.AddRange(_store.DeclaredBy(run, member.Qualified).Select(d => (member, d)));
            _store.InTransaction(() =>
            {
                const string reason = "interrupted: the core stopped while this run was running";
                _store.EndRun(run.Id, "interrupted", reason);
                var failed = _store.Append(new NewMessage(MessageTypes.Failed,
                    JsonSerializer.Serialize(new { runId = run.Id, items = run.Items, reason, failureClass = FailureClasses.Interrupted }),
                    member?.Qualified ?? MessageTypes.HostSource, run.CausationSeq));
                _store.RemovePendingOfRun(run.Id);
                _store.SetFailureClass(run.Id, FailureClasses.Interrupted);
                if (member is not null) interrupted.Add((member, failed));
            });
            Log($"run {(member is null ? run.Id.ToString() : Shown(member.TeamId, Teams.IdentKind.BusRun, run.Id))} of {member?.Qualified} marked interrupted");
        }
        WakeCutOffManagers(interrupted);
        RecoverSessions();
        return declared;
    }

    // ------------------------------------------------------------------ teams (the UI's operations)

    public async Task<long> CreateTeamAsync(string name, string managerName = "Manager", CancellationToken ct = default)
    {
        MemberRow? manager = null;
        name = TeamNames.Normalize(name);
        var id = await WithGate(() => _store.InTransaction(() =>
        {
            RefuseWhileFolderGoes(name);
            RefuseBranchPartTaken(name, null);
            var team = _store.CreateTeam(name);
            Teams.TeamRepos.KeepBranchPart(name, null);
            var m = AddMember(team, managerName, MemberRole.Manager, "claude");
            manager = _store.MemberRows(memberId: m.Id).Single();
            return team;
        }), ct);
        LogFirstAgent(manager!, Agents.Profiles.AgentChangeLog.HowTeamCreate);
        return id;
    }

    public async Task<MemberRef> AddMemberAsync(string team, string name, string cli = "claude", CancellationToken ct = default)
    {
        var m = await WithGate(() => _store.InTransaction(() => AddMember(TeamId(team), name, MemberRole.Member, cli, Teams.MemberNameList.GivenNameOf(name))), ct);
        LogFirstAgent(_store.MemberRows(memberId: m.Id).Single(), HowNow());
        return m;
    }

    /// <summary>
    /// The id of the team of this name. One row read; a name the database's own comparison does not match (it folds
    /// the case of ASCII letters only) is looked for among the members' teams.
    /// </summary>
    private long TeamId(string team) => BusFacts.TeamId(_store, team);

    private MemberRef AddMember(long teamId, string name, MemberRole role, string cli, string? givenName = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/')) throw new BusRefusal("bad_name", "a member name is non-empty and has no '/'");
        var member = _store.AddMember(teamId, name.Trim(), role, cli, role == MemberRole.Manager ? null : givenName);
        _store.Subscribe(member.Qualified, MessageTypes.Instruction(member));
        if (role == MemberRole.Manager)
        {
            foreach (var type in MessageTypes.ManagerWatches) _store.Subscribe(member.Qualified, type);
        }
        _store.InitCursor(member.Qualified);
        return member;
    }

    /// <summary>
    /// The person tells a member of a team. With no causation this roots a new deliverable (depth 0); with one (a
    /// needs_decision answer) it joins that deliverable.
    /// </summary>
    public Task<Message> PersonTellAsync(string team, string member, string text, long? causation = null, CancellationToken ct = default,
        System.Text.Json.Nodes.JsonObject? extra = null) =>
        WithGate(() =>
        {
            var target = _store.Member(team, member) ?? throw new BusRefusal("no_such_member", $"'{team}' has no member named '{member}'");
            if (_store.Team(target.TeamId) is { Archived: true } archived)
                throw ArchivedRefusal(archived.Name);
            RefuseIfCannotStart(target);
            if (causation is { } cause) CheckDepth(cause);
            return Publish(new NewMessage(MessageTypes.Instruction(target), BatchText.InstructionPayload(text, extra), MessageTypes.PersonSource, causation));
        }, ct);

    /// <summary>The decisions an answer is being given to right now, guarded by the gate.</summary>
    private readonly HashSet<long> _answering = [];

    public const string AnsweredAlready = "that question is answered already or is not this team's";

    /// <summary>
    /// The person's answer to <paramref name="team"/>'s open decision <paramref name="decision"/> (asked by
    /// <paramref name="member"/>). Under the gate, every check that can refuse runs first (the member, an archived team, the
    /// depth limit, the decision still open and not being answered by another call) and the decision is claimed; only then
    /// <paramref name="beforePublish"/> runs (it may change the text, e.g. saved images, and applies a decision action), and
    /// the answer is published under the gate after the same checks again. A second answer while the first is claimed is
    /// refused as answered already, so an action is applied and a reply sent once. <paramref name="beforePublish"/> runs
    /// outside the gate because an action is the setting's own call, which takes the gate itself.
    /// </summary>
    /// <remarks><paramref name="action"/> is the picked option's action; for
    /// <see cref="DecisionActions.CloseOverFail"/> the answer records the person's yes (<c>closeOverFail</c>, from the question).
    /// An old question (its deliverable has ended) is answered only with <paramref name="reopen"/>: without it the answer is
    /// refused (<see cref="OldDecision.ReopenNeeded"/>, the question the person is to be asked) and nothing is sent; with it
    /// the answer is sent as to an open one, so the deliverable reopens and the asker is woken.</remarks>
    public async Task<Message> PersonAnswerAsync(string team, string member, string text, long decision,
        Func<string, CancellationToken, Task<string>>? beforePublish = null, CancellationToken ct = default, string? action = null, bool reopen = false)
    {
        await WithGate(() =>
        {
            CheckAnswer(team, member, decision, reopen);
            if (!_answering.Add(decision)) throw new BusRefusal("no_such_decision", AnsweredAlready);
        }, ct);
        try
        {
            if (beforePublish is not null) text = await beforePublish(text, ct);
            return await WithGate(() =>
            {
                var target = CheckAnswer(team, member, decision, reopen);
                // An answer to a usage hold's question (other than "leave it") ends that hold, so the asker (often held by it) can act on it.
                ClearHoldAnswered(decision, text);
                return Publish(new NewMessage(MessageTypes.Instruction(target), BatchText.InstructionPayload(text.Trim(), YesOf(action, decision)), MessageTypes.PersonSource, decision));
            }, CancellationToken.None);
        }
        finally
        {
            await WithGate(() => { _answering.Remove(decision); }, CancellationToken.None);
        }
    }

    /// <summary>The person's yes to close over a FAIL, recorded on the answer; null for any other answer.</summary>
    private System.Text.Json.Nodes.JsonObject? YesOf(string? action, long decision)
    {
        if (action != DecisionActions.CloseOverFail || _store.Find(decision) is not { } question
            || DecisionAsk.Read(question.Payload).Close is not { } close) return null;
        var yes = close.ToJson();
        yes["decision"] = decision;
        return new System.Text.Json.Nodes.JsonObject { ["closeOverFail"] = yes };
    }

    private static BusRefusal ArchivedRefusal(string team) =>
        new("archived", $"'{team}' is archived, and an archived team does no work. Nothing was sent. Unarchive it first (it comes back paused), then resume it.");

    /// <summary>
    /// A member whose agent does not run takes no new work until another agent is chosen for it, and one whose start was
    /// refused by the effective policy none until a policy save clears the mark. The tell is refused with that reason and
    /// nothing is queued.
    /// </summary>
    private void RefuseIfCannotStart(MemberRef target)
    {
        RefuseIfAgentDoesNotRun(target);
        if (Policies?.PolicyRefusedStart(target.Id) is not { Length: > 0 } reason) return;
        throw new BusRefusal("policy_refused", reason);
    }

    /// <summary>Refuses, with the agent's notice, a member whose agent does not run (<see cref="AgentClis.RunRefusal(string?)"/>). Under the gate.</summary>
    private void RefuseIfAgentDoesNotRun(MemberRef target)
    {
        if (AgentResolver.RunRefusal(_store.MemberRows(memberId: target.Id).SingleOrDefault()?.Cli) is { } notice)
            throw new BusRefusal("not_offered", notice);
    }

    /// <summary>
    /// Whether the member's newest run ended because its agent does not run: what comes for it then waits, so its work is
    /// not used up by runs that cannot start and nobody is woken again, until another agent is chosen for it.
    /// </summary>
    private bool RefusedForItsAgent(long memberId) =>
        _store.LastRun(memberId) is { } last && Policy.AgentClis.IsRunRefusal(last.FailureClass, last.Reason);

    /// <summary>
    /// The refusals of an answer (under the gate): the member, an archived team, the depth limit, the decision still
    /// unanswered, and an old question's reopen not given.
    /// </summary>
    private MemberRef CheckAnswer(string team, string member, long decision, bool reopen)
    {
        var target = _store.Member(team, member) ?? throw new BusRefusal("no_such_member", $"'{team}' has no member named '{member}'");
        if (_store.Team(target.TeamId) is { Archived: true } archived)
            throw ArchivedRefusal(archived.Name);
        RefuseIfCannotStart(target);
        CheckDepth(decision);
        if (_store.OpenDecisions(team).Any(m => m.Seq == decision)) return target;
        var old = _store.OldDecisions(team).FirstOrDefault(o => o.Question.Seq == decision) ?? throw new BusRefusal("no_such_decision", AnsweredAlready);
        if (!reopen) throw new BusRefusal(OldDecision.ReopenNeeded, old.ReopenQuestion(_store.Clock.GetUtcNow()));
        return target;
    }

    /// <summary>
    /// The person closes a question as obsolete without answering it: a <see cref="MessageTypes.DecisionObsolete"/> row in
    /// the person's name, caused by the question. Nobody subscribes to it, so it wakes nobody, starts no run and reopens
    /// nothing (it is no instruction); it settles the question as an answer does, so it leaves the old questions (and Needs
    /// you, for a question in an open deliverable). Refused (no_such_decision) for a question already answered or closed,
    /// one not this team's, or while an answer to it is being given.
    /// </summary>
    public Task<Message> CloseDecisionObsoleteAsync(string team, long decision, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (_answering.Contains(decision)
                || (!_store.OpenDecisions(team).Any(m => m.Seq == decision) && !_store.OldDecisions(team).Any(o => o.Question.Seq == decision)))
                throw new BusRefusal("no_such_decision", AnsweredAlready);
            return Publish(new NewMessage(MessageTypes.DecisionObsolete,
                JsonSerializer.Serialize(new { text = "Closed as obsolete, not answered.", decision }), MessageTypes.PersonSource, decision));
        }, ct);

    // ------------------------------------------------------------------ the tools, identity from the run

    internal Task<Message> TellAsync(RunContext run, string to, string text, CancellationToken ct, System.Text.Json.Nodes.JsonObject? extra = null) =>
        WithGate(() =>
        {
            EnsureActive(run);
            var target = _store.Member(run.Member.Team, to)
                ?? throw new BusRefusal("no_such_member", $"your team has no member named '{to}'");
            if (target.Id == run.Member.Id) throw new BusRefusal("self", "a member cannot tell itself");
            if (run.Member.Role == MemberRole.Member && target.Role != MemberRole.Manager)
            {
                throw new BusRefusal("not_allowed", "members may tell only the Manager; telling a member is the Manager's");
            }
            RefuseIfCannotStart(target);
            CheckDepth(run.Causation);
            return Publish(new NewMessage(MessageTypes.Instruction(target), BatchText.InstructionPayload(text, extra), run.Member.Qualified, run.Causation));
        }, ct);

    /// <summary>
    /// The system of this computer, so of the teams' runs: "Allow localhost (macOS)" applies only on a Mac. The one place
    /// its setting (teams.localhost), its decision option and the check when an agent asks read it. Tests set it.
    /// </summary>
    public Policy.TargetOs RunsOn { get; set; } = Policy.TargetOsExtensions.Host;

    /// <summary>The board's service (Board/BoardService.cs), for the Manager's board and backlog tools; set at start.</summary>
    public Board.BoardService? Board { get; set; }

    /// <summary>
    /// The policy store on this bus's database. A refused start is marked here, and the saves in that store clear it.
    /// Null in a test that never sets it: tells and the queue behave as before.
    /// </summary>
    public Policy.PolicyStore? Policies { get; set; }

    /// <summary>The refusal text on this member, or null when a policy save has cleared it (or it was never set).</summary>
    public string? PolicyRefusedStart(long memberId) => Policies?.PolicyRefusedStart(memberId);

    /// <summary>The person's integrations (their CLIs under rules), offered to agents as tools; null when not wired.</summary>
    public Integrations.IntegrationService? Integrations { get; set; }

    /// <summary>The network asks (hosts an agent was refused or asked for), behind the request_host tool; null when not wired.</summary>
    public Integrations.NetworkAskService? NetworkAsks { get; set; }

    /// <summary>The host tool asks (tools from the app's catalog an agent asked for), behind the request_tool tool; null when not wired.</summary>
    public Integrations.ToolAskService? ToolAsks { get; set; }

    /// <summary>The folder asks (a folder an agent asked to read or write), behind the request_folder tool; null when not wired.</summary>
    public Integrations.FolderAskService? FolderAsks { get; set; }

    /// <summary>The release setup checklists in Needs you (one per team and platform); null when there are no host tasks.</summary>
    public Tasks.ReleaseSetupChecklist? ReleaseChecklist { get; set; }

    /// <summary>
    /// A report's optional card: refused (nothing stored, no card moved) when the card does not exist, is another team's or is not
    /// this member's. Without a board the projector checks it again when it reads the report.
    /// </summary>
    private void CheckCard(RunContext run, long? card)
    {
        if (card is not { } id || Board?.Store is not { } store) return;
        if (Yawble.Core.Board.BoardProjector.CardRefusal(store.Card(id), run.Member.Team, run.Member.Name) is { } why)
            throw new BusRefusal("wrong_card", $"card {id} was not used: {why}. Name one of your own cards, or leave card out to report on your newest open card.");
    }

    internal Task<Message> HandbackAsync(RunContext run, string delivered, long? card, CancellationToken ct) =>
        WithGate(() =>
        {
            EnsureActive(run);
            CheckCard(run, card);
            if (run.Member.Role == MemberRole.Manager)
            {
                throw new BusRefusal("not_allowed", "the Manager has nobody to hand back to; declare with deliverable_complete");
            }
            if (string.IsNullOrWhiteSpace(delivered)) throw new BusRefusal("empty", "say what you delivered");
            _statusLines[run.Member.Id] = "handed back: " + delivered;
            run.HandedBack = true;
            // The run id ties the hand-back to the run that sent it (Ripe holds it only while that run is active).
            return Publish(new NewMessage(MessageTypes.Handback, JsonSerializer.Serialize(new { delivered, runId = run.RunId, card }), run.Member.Qualified, run.Causation));
        }, ct);

    /// <summary>
    /// blocked: gives up the whole run, or with <paramref name="item"/> just that numbered item of the batch. The
    /// item's instruction is carried in the report and in the run's ending notice, so the Manager sees which card.
    /// </summary>
    internal Task<Message> BlockedAsync(RunContext run, string reason, int? item, long? card, CancellationToken ct, IReadOnlyList<string>? requests = null) =>
        WithGate(() =>
        {
            EnsureActive(run);
            return BlockedUnderGate(run, reason, item, card, requests, null, null);
        }, ct);

    /// <summary>blocked under the gate, the run checked active: the checks of the report, then the report with its sentence and closes (already checked).</summary>
    private Message BlockedUnderGate(RunContext run, string reason, int? item, long? card, IReadOnlyList<string>? requests, string? sentence, IReadOnlyList<long>? closes)
        {
            CheckCard(run, card);
            if (string.IsNullOrWhiteSpace(reason)) throw new BusRefusal("empty", "say why you are blocked");
            if (item is { } n && (n < 1 || n > run.Items.Count))
            {
                throw new BusRefusal("no_such_item", run.Items.Count == 1
                    ? "this run has one instruction, not numbered items: call blocked without item"
                    : $"item must be 1 to {run.Items.Count}, the numbered items of this run");
            }
            string? instruction = item is { } i ? BatchText.TextOf(run.Items[i - 1]) : null;
            run.Blocked.Add(new BlockedItem(item, instruction, reason));
            _statusLines[run.Member.Id] = "blocked: " + reason;
            return Publish(new NewMessage(MessageTypes.Blocked, JsonSerializer.Serialize(new { reason, item, instruction, card, requests = requests is { Count: > 0 } ? requests : null, sentence, closes }), run.Member.Qualified, run.Causation));
        }

    internal Task<Message> ReportAsync(RunContext run, string type, object payload, CancellationToken ct, string statusLine, long? card = null) =>
        WithGate(() =>
        {
            EnsureActive(run);
            CheckCard(run, card);
            if (type == MessageTypes.NeedsDecision)
            {
                var asked = RaiseDecision(run.Member, JsonSerializer.Serialize(payload), run.Causation);
                _statusLines[run.Member.Id] = statusLine;
                return asked;
            }
            _statusLines[run.Member.Id] = statusLine;
            return Publish(new NewMessage(type, JsonSerializer.Serialize(payload), run.Member.Qualified, run.Causation));
        }, ct);

    /// <summary>
    /// Called (under the gate: it must not call back into the bus) once for each question stored and open: the core posts
    /// it as a Concierge Update unless a Concierge watch already covers it.
    /// </summary>
    public Action<RaisedDecision>? DecisionRaised { get; set; }

    public const string NotRaised = "the question was not raised: it would not show in Needs you, so nothing was stored. Hand back blocked with the question instead";

    /// <summary>
    /// Stores a needs_decision (under the gate) and checks that it is open, as every Needs you reader sees it
    /// (<see cref="BusStore.OpenDecisions"/>); one that would not be is rolled back and refused, so the asker is never told
    /// ok for a question the person cannot see. Then <see cref="DecisionRaised"/> runs once.
    /// </summary>
    private Message RaiseDecision(MemberRef member, string payload, long? causation)
    {
        var row = _store.InTransaction(() =>
        {
            var stored = _store.Append(new NewMessage(MessageTypes.NeedsDecision, payload, member.Qualified, causation));
            if (!_store.OpenDecisions(member.Team).Any(m => m.Seq == stored.Seq)) throw new BusRefusal("not_raised", NotRaised);
            return stored;
        });
        Signal();
        try { DecisionRaised?.Invoke(new RaisedDecision(member.TeamId, member.Team, row)); }
        catch (Exception e) { Log($"question {row.Seq} of {member.Qualified}: posting its Concierge update failed: {e.Message}"); }
        return row;
    }

    /// <summary>
    /// The declaration rules: only the member the deliverable's root instruction addressed, or its team's Manager on its behalf, may declare;
    /// only once; and never while other work of the deliverable is running or pending.
    /// </summary>
    internal async Task<Message> DeliverableCompleteAsync(RunContext run, string delivered, long? deliverable, string? personSaid, CancellationToken ct)
    {
        // Before the declaration: does the team branch merge cleanly into the base? A conflict does not stop the
        // declaration; it rides on it, so the work is not reported as ready to land.
        var check = string.IsNullOrWhiteSpace(delivered) ? null : await MergeCheckForAsync(run.Member, ct);
        var completed = await CompleteAsync(run, delivered, check, deliverable, personSaid, ct);
        await RetroAfterDeclarationAsync(run, completed, ct); // the Manager's look back, when the deliverable was eventful
        return completed;
    }

    private async Task<Teams.TeamMergeCheck?> MergeCheckForAsync(MemberRef member, CancellationToken ct)
    {
        if (Repos is not { } repos) return null;
        try { return await repos.MergeCheckAsync(member.TeamId, member.Team, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"team {member.Team}: could not check that its branch merges cleanly: {e.Message}");
            return null;
        }
    }

    private Task<Message> CompleteAsync(RunContext run, string delivered, Teams.TeamMergeCheck? check, long? named, string? personSaid, CancellationToken ct) =>
        WithGate(() =>
        {
            EnsureActive(run);
            if (string.IsNullOrWhiteSpace(delivered)) throw new BusRefusal("empty", "say what was delivered");
            var manager = _store.TeamMembers(run.Member.TeamId).Single(m => m.Role == MemberRole.Manager);
            // Another deliverable of the team: only the Manager, only on the person's own words. Every check below then runs
            // on that deliverable, and the completion lands in its thread. Without one, nothing is different.
            var other = named is { } n && n != run.Correlation;
            var correlation = run.Correlation;
            string? said = null;
            if (other)
            {
                correlation = named!.Value;
                if (run.Member.Id != manager.Id) throw new BusRefusal("not_manager", "only the team's Manager may complete another deliverable than its own");
                if (TeamOf(correlation) != run.Member.TeamId || _store.Find(correlation) is not { } rootOfNamed || rootOfNamed.CorrelationId != correlation)
                    throw new BusRefusal("no_such_deliverable", $"deliverable {correlation} is not this team's");
                RequirePersonSaid(run.Member.Team, personSaid);
                said = PersonWords.Normalize(personSaid);
            }
            var owner = OwnerOf(correlation) ?? manager;
            var onBehalf = owner.Id != run.Member.Id && run.Member.Id == manager.Id && owner.TeamId == run.Member.TeamId;
            if (owner.Id != run.Member.Id && !onBehalf)
            {
                throw new BusRefusal("not_owner",
                    $"this deliverable was addressed to '{owner.Qualified}', so only that member, or its team's Manager on its behalf, may declare it completed");
            }
            if (_store.DeliverableEnded(correlation))
            {
                throw new BusRefusal("already_declared", "this deliverable has already ended (declared complete, or closed by the person); end your turn, do not retry");
            }
            var busy = Busy(run.Member, correlation, watcher: run.Member.Id == manager.Id ? null : manager);
            if (busy.Count != 0)
            {
                throw new BusRefusal("busy", "deliverable completion refused because work is still in flight under this deliverable: " + string.Join("; ", busy));
            }
            // Never over a tester's FAIL, unless the person said yes to closing over it.
            var fails = OutstandingFails(correlation, run.Member);
            var open = fails.Where(f => f.Yes is null).ToList();
            if (open.Count != 0) throw TesterVerdicts.Refusal(open, KeysOfTeamGated(run.Member.TeamId));
            var closedOverFail = fails.Count == 0 ? null
                : fails.Select(f => new FailClosure(f.Card, f.Tester, f.FailLine, f.Yes!.Kind, f.Yes.Reason, f.ToldCard)).ToList();
            // Never with the backlog item's cards left undone or the text itself listing work as left, unless it says "Partially done".
            var partial = CompletionGate.IsPartial(delivered);
            if (!partial && CompletionProblem(correlation, delivered) is { } problem) throw new BusRefusal("work_left", problem);
            _statusLines[run.Member.Id] = "declared complete: " + delivered;
            var conflict = check is { Clean: false } ? check : null;
            if (conflict is not null) delivered += $"\n\nNot ready to land: {conflict.Text}.";
            // The pull request the app opens once this run's work is pushed (Teams.TeamRepoRunner): the first line of the
            // deliverable's instruction as its title, the declared text as its body.
            var title = TitleOf(_store.Find(correlation));
            run.Declared = (title == "(gone)" ? $"Deliverable {correlation}" : title, delivered);
            var declared = Publish(new NewMessage(MessageTypes.DeliverableCompleted,
                JsonSerializer.Serialize(new
                {
                    delivered, declaredBy = run.Member.Qualified, onBehalfOf = onBehalf ? owner.Qualified : null, partial = partial ? true : (bool?)null,
                    mergeConflict = conflict is null ? null : new { into = conflict.BaseBranch, files = conflict.Files },
                    closedOverFail = closedOverFail?.Select(c => new { card = c.Card, tester = c.Tester, failLine = c.FailLine, kind = c.Kind, reason = c.Reason, toldCard = c.ToldCard }),
                    personSaid = said, completedFrom = other ? run.Correlation : (long?)null, runId = other ? run.RunId : (long?)null,
                }),
                run.Member.Qualified, other ? correlation : run.Causation));
            if (!partial) CompleteItemDeliverablesOf(correlation);
            return declared;
        }, ct);

    /// <summary>The deliverable's cards whose latest tester verdict is FAIL (TesterVerdicts.Outstanding).</summary>
    private IReadOnlyList<OutstandingFail> OutstandingFails(long correlation, MemberRef member)
    {
        var thread = _store.Deliverable(correlation);
        return TesterVerdicts.Outstanding(thread, member.Team, TestersOf(member.TeamId), DeliverableCards(correlation, thread));
    }

    /// <summary>The deliverable's card ids: the board's cards of this deliverable, plus every card told in its thread with <c>card</c>.</summary>
    private IReadOnlySet<long> DeliverableCards(long correlation, IReadOnlyList<Message> thread) =>
        TesterVerdicts.CardsOf((Board?.Store.CardsOfDeliverable(correlation) ?? []).Select(c => c.Id), thread);

    /// <summary>The team's testers by name, by the rule BoardProjector.TestersOf uses (Board.TesterRule.IsTester).</summary>
    private IReadOnlySet<string> TestersOf(long teamId) =>
        _store.MemberRows(teamId).Where(Yawble.Core.Board.TesterRule.IsTester).Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A needs_decision tied to a tester's FAIL (<see cref="DecisionAsk.Close"/>). Refused unless the card's
    /// latest tester verdict in this deliverable is a FAIL; otherwise stored like any decision.
    /// </summary>
    internal Task<Message> AskCloseOverFailAsync(RunContext run, DecisionAsk ask, CancellationToken ct) =>
        WithGate(() =>
        {
            EnsureActive(run);
            var close = ask.Close!;
            var fails = OutstandingFails(run.Correlation, run.Member);
            if (!fails.Any(f => f.Card == close.Card))
            {
                throw new BusRefusal("no_fail",
                    $"card {close.Card} has no tester FAIL outstanding in this deliverable, so there is nothing to close over; ask without card and kind");
            }
            var asked = RaiseDecision(run.Member, ask.ToPayload().ToJsonString(), run.Causation);
            _statusLines[run.Member.Id] = "needs decision: " + ask.Headline;
            return asked;
        }, ct);

    internal Task<IReadOnlyList<MemberStatus>> TeamStatusAsync(long teamId, CancellationToken ct) =>
        WithGate(() => TeamStatus(teamId), ct);

    public Task<IReadOnlyList<MemberStatus>> TeamStatusAsync(string team, CancellationToken ct = default) =>
        WithGate(() => TeamStatus(TeamId(team)), ct);

    private IReadOnlyList<MemberStatus> TeamStatus(long teamId)
    {
        var queue = _store.Queue();
        var unstarted = _store.Pending(started: false);
        var held = _store.HeldTeams();
        _lease.TidyLease(_store.Clock.GetUtcNow());
        var members = _store.TeamMembers(teamId);
        var asking = members.Count == 0 ? new Dictionary<string, Message>(StringComparer.OrdinalIgnoreCase) : OpenDecisionByMember(_store, members[0].Team);
        IReadOnlyList<HostRunNow> hostRuns = members.Count == 0 ? [] : [.. _store.HostRunsNow().Where(r => r.TeamId == teamId)];
        var now = _store.Clock.GetUtcNow();
        return members.Select(m =>
        {
            var position = RunScheduler.PositionOf(queue, q => q.MemberId == m.Id);
            var state = _active.Values.Any(a => a.Context.Member.Id == m.Id) ? "running"
                : _sessions.ContainsKey(m.Id) ? "session" : position is not null ? "queued" : "idle";
            // A run of its own going on this computer while it does not run: it waits on it, it is not idle.
            var hostWait = state is "running" or "session" ? null : HostRunWait.Of(hostRuns, m.Qualified);
            if (hostWait is not null && state == "idle") state = MemberStatus.WaitingOnHostRunState;
            var mine = unstarted.Where(p => string.Equals(p.Subscriber, m.Qualified, StringComparison.OrdinalIgnoreCase)).ToList();
            var (waitState, waitsFor) = mine.Count == 0 ? (null, null) : WaitOf(m.Id, m.TeamId, mine, queue, held, LiveRuns);
            var decision = asking.GetValueOrDefault(m.Qualified);
            return new MemberStatus(m.Name, m.Role == MemberRole.Manager ? "manager" : "member", state, position, mine.Count,
                decision is not null ? WaitingLine(decision) : _statusLines.GetValueOrDefault(m.Id),
                _lease.LeaseOf(m.Id) is { } l ? (l.State == "holding" ? $"holds the heavy-work lease for \"{l.What}\"" : $"waiting for the heavy-work lease (position {l.Position})") : null,
                decision?.Seq, waitState, waitsFor) { WaitingOnHostRun = hostWait?.Line(now), MemoryWait = state == "queued" ? _memoryWait : null,
                    KernelMemoryHold = state == "queued" ? _kernelHold : null };
        }).ToArray();
    }

    /// <summary>What a member's card and status say while a question of its waits on the person.</summary>
    public const string WaitingOnYou = "Waiting on you";

    /// <summary>True when nothing is running, queued, undelivered or unpumped. For tests and the UI's "idle".</summary>
    public Task<bool> IsQuiescentAsync(CancellationToken ct = default) =>
        WithGate(() => _active.Count == 0 && _sessions.Count == 0 && _sessionWaiters.Count == 0 && _store.Queue().Count == 0 && _store.Pending(started: false).Count == 0
            && _store.Behind(_store.MaxSeq()).Count == 0, ct);

    // ------------------------------------------------------------------ rules

    private void EnsureActive(RunContext run)
    {
        if (!_active.ContainsKey(run.RunId)) throw new BusRefusal("run_ended", "this run has ended; its tools no longer act");
        EnsureDeliverableNotEnded(run);
    }

    private void CheckDepth(long cause)
    {
        var parent = _store.Find(cause) ?? throw new BusRefusal("no_such_cause", $"message {cause} does not exist");
        if (_options.DepthLimit > 0 && parent.Depth + 1 > _options.DepthLimit)
        {
            throw new BusRefusal("depth_limit",
                $"refused: this would be hop {parent.Depth + 1} of one causation chain, over the limit of {_options.DepthLimit}");
        }
    }

    /// <summary>The member a deliverable's root instruction addressed (its owner); null when none was.</summary>
    private MemberRef? OwnerOf(long correlation) => BusFacts.OwnerOf(_store, correlation);

    /// <summary>What still works a deliverable, from the team's runs and pending deliveries (one sentence each).</summary>
    private List<string> Busy(MemberRef declarer, long correlation, MemberRef? watcher) =>
        BusFacts.Busy(declarer, correlation, watcher, _store.TeamMembers(declarer.TeamId), _store.Pending(), _store, LiveRuns);

    // ------------------------------------------------------------------ the pump

    private async Task PumpLoopAsync()
    {
        while (!_stopping)
        {
            try
            {
                await WithGate(() =>
                {
                    if (_stopping) return;
                    Pass();
                }, _stop.Token);
            }
            catch (OperationCanceledException) when (_stopping)
            {
                break;
            }
            catch (Exception ex)
            {
                // The net under the net: one bad pass must not kill delivery for good.
                Log($"pump pass failed: {ex}");
            }
            try
            {
                using var poll = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                poll.CancelAfter(_options.SafetyPoll);
                await _wake.Reader.ReadAsync(poll.Token);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>
    /// One pass of the pump, under the gate. With nothing published, nothing waiting and no sweep due it reads the end
    /// of the log, the cursors behind it, the undelivered rows and the queue: four statements, whatever the number of
    /// members.
    /// </summary>
    private void Pass()
    {
        _triggers.SweepTriggersIfDue();
        _expiry.SweepExpiryIfDue(); // warn about, and expire, open deliverables nobody works
        SweepRetroCheckpointsIfDue(); // a long open, eventful deliverable gets a checkpoint retro
        Pump();
        if (OfferIdleReminders()) Pump();
        Schedule();
        // Open deliverables nothing moves: a nudge for the Manager, then the person (after the idle offer and the
        // scheduler, so what a run that just ended published is delivered and queued first).
        if (_options.StallWatch && _stall.CheckIfDue())
        {
            Pump();
            Schedule();
        }
        _lease.TidyLease(_store.Clock.GetUtcNow()); // the 30-minute limit, and a raised heavyWorkAtOnce
    }

    /// <summary>Runs one pass of the pump (tests count what a pass reads).</summary>
    internal Task PumpPassAsync(CancellationToken ct = default) => WithGate(Pass, ct);

    private void Signal() => _wake.Writer.TryWrite(true);

    private Message Publish(NewMessage message)
    {
        var row = _store.Append(message);
        Signal();
        return row;
    }

    /// <summary>
    /// Moves every subscriber's cursor to the end of the log, writing its pending deliveries first, in one transaction.
    /// The subscribers behind the end are read in one statement, the messages they have not seen in one statement per
    /// distinct cursor position (one, when every cursor stands at the same place), and the cursors move in one
    /// statement: the cost follows the number of deliveries written, not the number of subscribers.
    /// </summary>
    private void Pump()
    {
        var end = _store.MaxSeq();
        var behind = _store.Behind(end);
        if (behind.Count == 0) return;
        _store.InTransaction(() =>
        {
            var unseen = new Dictionary<long, IReadOnlyList<Message>>();
            foreach (var at in behind.GroupBy(b => b.Position))
            {
                unseen[at.Key] = _store.MessagesAfter(at.Key, end, [.. at.SelectMany(b => b.Types).Distinct(StringComparer.Ordinal)]);
            }
            foreach (var subscriber in behind)
            {
                var types = subscriber.Types.ToHashSet(StringComparer.Ordinal);
                foreach (var message in unseen[subscriber.Position])
                {
                    if (types.Contains(message.Type) && CanDeliver(subscriber.Subscriber, message)) _store.AddPending(subscriber.Subscriber, message.Seq);
                }
            }
            _store.AdvanceCursors(end);
        });
    }

    /// <summary>
    /// Instructions are addressed by type. The global report types wake a subscriber only when the publisher is
    /// another member of the same team: messages never
    /// cross teams, and a Manager is never woken by its own row. A trigger's run that ends under its wake choice
    /// (WakeManagerPolicy) passes over the Manager, the only subscriber of the run-ending types, and so does a member's run
    /// that ended queued for the lease or with a wake set (its row's managerNotWoken).
    /// </summary>
    internal static bool CanDeliver(string subscriber, Message message)
    {
        if (message.Type.StartsWith(MessageTypes.InstructionPrefix, StringComparison.Ordinal)) return true;
        if (string.Equals(message.Source, subscriber, StringComparison.OrdinalIgnoreCase)) return false;
        if (WakeManagerPolicy.PassesOver(message)) return false;
        var team = subscriber[..(subscriber.IndexOf('/') + 1)];
        return message.Source.StartsWith(team, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ the scheduler

    private void Schedule()
    {
        // The queue is read once, and once more only when a member joined it.
        var queue = _store.Queue();
        if (EnqueueEligible(queue)) queue = _store.Queue();
        var limit = _options.MaxConcurrentAgents();
        // Every sandbox holds a slot: member runs, Manager runs and interactive sessions.
        // A member whose folders a reset is clearing keeps its place in the queue until they are cleared.
        IReadOnlyList<BusStore.QueueRow> eligible = [.. queue.Where(q => !_membersResetting.Contains(q.MemberId))];
        // The kernel memory hold: nothing queued starts, not even the one run the memory budget always lets start.
        var hold = eligible.Count > 0 ? _options.KernelHold() : null;
        if (hold is not null && _kernelHold is null) Log($"queued runs wait: {hold.Text}");
        _kernelHold = hold;
        if (hold is not null)
        {
            _memoryWait = null;
            return;
        }
        // The memory budget is read only when a slot is free for a queued entry. A null answer counts a start.
        var gate = _options.MemoryGate;
        var memory = eligible.Count > 0 && SlotsInUse < Math.Max(1, limit) ? gate.TryStart() : null;
        var admitted = RunScheduler.Admit(SlotsInUse, limit, eligible, memory, out var memoryWait);
        // The one run that starts when none goes, although memory said wait, is counted as a start too.
        if (memory is not null && admitted.Count > 0) gate.Started();
        // Each further start is counted by the gate too (a just-started run at an estimate until measured): the burst
        // stops where the budget is reached, and the gate says what the rest wait for.
        if (memory is null)
        {
            for (var i = 1; i < admitted.Count; i++)
            {
                if (gate.TryStart() is not { } held) continue;
                admitted = [.. admitted.Take(i)];
                memoryWait = held;
                break;
            }
        }
        if (memoryWait is not null && _memoryWait is null) Log($"queued runs wait: {memoryWait.Text}");
        _memoryWait = memoryWait;
        foreach (var entry in admitted)
        {
            if (entry.Kind == QueueKinds.Interactive) AdmitSession(entry);
            else Admit(entry);
        }
    }

    /// <summary>
    /// Every member with undelivered work and no run joins the back of the queue, oldest work first. True when a member
    /// joined. <paramref name="queue"/> is the queue as it stands. The undelivered rows carry what is asked of their
    /// messages, and the members and the held teams are read once each, only when work waits: no statement per row or
    /// per member, but the insert of a member that joins. A member a rate or usage hold holds (its own rate limit, or a
    /// usage limit on its agent account in any team or deliverable) is not admitted while the hold lasts; its work stays
    /// queued (the holds are read once per pass, only when a member could join).
    /// </summary>
    private bool EnqueueEligible(IReadOnlyList<BusStore.QueueRow> queue)
    {
        // A member whose only waiting work is retro items comes last, and joins only while nobody else is queued.
        var waiting = _store.Pending(started: false)
            .Where(Ripe)
            .GroupBy(p => p.Subscriber, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Group: g, RetroOnly: g.All(IsRetro)))
            .OrderBy(x => x.RetroOnly).ThenBy(x => x.Group.Min(p => p.Seq))
            .ToList();
        // A member whose put-back work is gone (a reset, a forget) no longer waits for the lease.
        if (_leaseWaiters.Count != 0)
            _leaseWaiters.RemoveAll(w => !waiting.Any(x => string.Equals(x.Group.Key, w.Subscriber, StringComparison.OrdinalIgnoreCase)));
        if (waiting.Count == 0) return false;
        var held = _store.HeldTeams();
        var members = new Dictionary<string, MemberRef>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _store.AllMembers()) members.TryAdd(m.Qualified, m);
        var queued = queue.Select(q => q.MemberId).ToHashSet();
        var joined = false;
        var leasePlaces = _leaseWaiters.Count == 0 ? 0 : LeasePlacesFree();
        var now = _store.Clock.GetUtcNow();
        // The rate and usage holds, read once per pass and only when a member could join (UsageLimitPolicy).
        Func<string, string?>? agentKeys = null;
        List<UsageHold>? holds = null;
        bool HeldForUsageLimit(MemberRef member)
        {
            agentKeys ??= AgentKeys();
            holds ??= [.. UsageHolds.Read(_store, now, agentKeys).Where(h => h.Active)];
            return holds.Count != 0 && holds.Any(h => h.Holds(member.Qualified, agentKeys(member.Qualified)));
        }
        bool HeldForPolicyRefused(MemberRef member) =>
            Policies?.PolicyRefusedStart(member.Id) is { Length: > 0 };
        // The members whose agent does not run, read once per pass and only when a member could join.
        HashSet<long>? doNotRun = null;
        bool HeldForItsAgent(MemberRef member)
        {
            doNotRun ??= [.. _store.MemberRows().Where(m => AgentResolver.RunRefusal(m.Cli) is not null).Select(m => m.Id)];
            return doNotRun.Contains(member.Id) && RefusedForItsAgent(member.Id);
        }
        foreach (var (group, retroOnly) in waiting)
        {
            // A subscriber is "<team>/<name>", the team ending at the first '/'.
            if (!members.TryGetValue(group.Key, out var member) || member.Team.Length != group.Key.IndexOf('/')) continue;
            if (retroOnly && queued.Any(id => id != member.Id)) continue;
            if (Held(member, held)) continue; // a paused or archived team's work waits where it is
            if (_active.Values.Any(a => a.Context.Member.Id == member.Id)) continue;
            if (HasSession(member.Id)) continue; // its instructions wait while a session is open or queued
            if (_membersResetting.Contains(member.Id)) continue; // and while a reset clears its folders
            if (_notStartedUntil.TryGetValue(member.Id, out var until))
            {
                if (!until.Over) continue; // a run that could not start waits a moment before it goes again
                _notStartedUntil.Remove(member.Id);
            }
            if (HeldForUsageLimit(member)) continue; // a rate or usage hold: the work stays queued, unstarted
            if (HeldForPolicyRefused(member)) continue; // a refused policy: no card starts until a policy save
            if (HeldForItsAgent(member)) continue; // its agent does not run: said once, the rest waits for another agent
            var waiter = _leaseWaiters.FindIndex(w => w.MemberId == member.Id);
            if (waiter >= 0 && !queued.Contains(member.Id))
            {
                // Only what was put back waits for the lease; anything newer (a Manager's tell) lets the member go now.
                var onlyPutBack = group.All(p => _leaseWaiters[waiter].Seqs.Contains(p.Seq));
                if (onlyPutBack && leasePlaces <= 0) continue;
                if (onlyPutBack) leasePlaces--;
                _putBackWaits[member.Id] = (_leaseWaiters[waiter].Since, _leaseWaiters[waiter].Deliverable);
                _leaseWaiters.RemoveAt(waiter);
            }
            if (!queued.Add(member.Id)) continue; // a queued member keeps its place
            _store.Enqueue(member.Id);
            joined = true;
        }
        return joined;
    }

    /// <summary>
    /// A hand-back waits for the end of the run that sent it: the host fetches the member's branch back (and pushes)
    /// only after the run, so a Manager woken by the hand-back alone would find the work not yet in the shared view
    /// and spend a run learning to wait. Once the run ends, the hand-back and the run's ending row reach the Manager
    /// together, in one run. Only the run that SENT it holds it (its fetch-back is part of that run), not a later
    /// run of the same member in another deliverable.
    /// </summary>
    private bool Ripe(BusStore.PendingRow row) => HeldBy(row) is null;

    /// <summary>
    /// The active run a hand-back delivery waits for: the run that sent it, while it (and so its fetch-back) has not
    /// ended. Null when the row is no hand-back or is ripe. The hand-back's payload names its run (runId); one from
    /// before carries none and waits for the sender's active run of the same causation (a run's causation is its first item).
    /// After a restart nothing is active, so every unstarted hand-back is ripe (start-up fetched every branch back).
    /// </summary>
    /// <remarks>Read from the row alone (<see cref="BusStore.PendingRow"/> carries the message's type, source, cause and named run).</remarks>
    private RunContext? HeldBy(BusStore.PendingRow row) => BusFacts.HeldBy(row, LiveRuns);

    /// <summary>The active runs as they are now. Under the gate.</summary>
    private IEnumerable<RunContext> LiveRuns => _active.Values.Select(a => a.Context);

    private void Admit(BusStore.QueueRow entry)
    {
        var member = _store.Member(entry.MemberId);
        var admitted = _store.InTransaction(() =>
        {
            _store.Dequeue(entry.Id);
            if (member is null) return ((long, List<BusStore.PendingRow>)?)null;
            var unstarted = DropEndedWork(_store.Pending(member.Qualified, started: false)).Where(Ripe).ToList();
            if (unstarted.Count == 0) return null;
            var first = unstarted.FirstOrDefault(p => !IsRetro(p)) ?? unstarted[0]; // a retro item after any other work
            var batch = unstarted.Where(p => p.Correlation == first.Correlation).Take(Math.Max(1, _options.BatchLimit)).ToList();
            var runId = _store.InsertRun(member.Id, entry.Id, first.Seq, first.Correlation, batch.Count, entry.EnqueuedAt);
            _store.InsertRunItems(runId, [.. batch.Select(p => p.Seq)]);
            foreach (var row in batch) _store.StartPending(member.Qualified, row.Seq, runId);
            return (runId, batch);
        });
        var putBack = _putBackWaits.Remove(entry.MemberId, out var pb) ? pb : ((DateTimeOffset Since, long Deliverable)?)null;
        if (admitted is not var (runId, rows)) return;
        var items = rows.Select(r => _store.Find(r.Seq)!).ToArray();
        var memberRow = _store.MemberRows(memberId: member!.Id).SingleOrDefault();
        var context = new RunContext(this, runId, member, items)
        {
            Instructions = memberRow?.Instructions ?? "",
            AgentDoesNotRun = AgentResolver.RunRefusal(memberRow?.Cli),
            Approvals = member.Role == MemberRole.Manager ? [.. _store.Approvals(member.TeamId).Select(a => a.Text)] : [],
            // What this member already asked the person in this deliverable and is still waiting on: a run woken by
            // something else (a second member's hand-back) must not ask the same thing again.
            OpenQuestions = [.. _store.OpenDecisions(member.Team)
                .Where(q => q.CorrelationId == items[0].CorrelationId && string.Equals(q.Source, member.Qualified, StringComparison.OrdinalIgnoreCase))
                .Select(q => (q.Seq, Text(q, "question") ?? ""))],
            // The Manager is told where work piles up (a tester holding cards while developers sit idle), only when it does.
            Bottleneck = member.Role == MemberRole.Manager ? Teams.Bottleneck.Line(TeamStatus(member.TeamId)) : null,
        };
        // Work put back for the lease that runs again in its deliverable: its wait since the earlier run ended is a lease wait.
        if (putBack is { } waited && waited.Deliverable == context.Correlation)
            context.PutBackWait = new ActivitySpan(waited.Since, _store.Clock.GetUtcNow());
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = Task.Run(async () =>
        {
            await started.Task;
            await ExecuteAsync(context, cancel);
        });
        _active[runId] = new ActiveRun(context, cancel, task);
        started.SetResult();
        // Routine, at debug.
        Logs.Diag.Debug("bus", $"run {runId} admitted: {member!.Qualified}, {items.Length} item(s), deliverable {context.Correlation}",
            ("team", member.Team), ("member", member.Qualified), ("run", runId), ("deliverable", context.Correlation), ("items", items.Length));
    }

    private async Task ExecuteAsync(RunContext run, CancellationTokenSource cancel)
    {
        RunResult? result;
        try
        {
            // An agent that does not run is refused before the runner: no clone is made ready for it, nothing is launched.
            result = run.AgentDoesNotRun is { } notice
                ? new RunResult(false, notice, FailureClasses.StartFailed)
                : await _runner.RunAsync(run, cancel.Token);
        }
        catch (OperationCanceledException) when (_stopping)
        {
            result = null;
        }
        catch (OperationCanceledException) when (StopWasRequested(run.RunId))
        {
            result = new RunResult(false, StopReasonOf(run.RunId), FailureClasses.Stopped);
        }
        catch (Exception ex)
        {
            result = RunResult.Fail("the runner failed: " + ex.Message);
        }
        result = EndedDeliverableResult(run, result);
        await _gate.WaitAsync();
        var taken = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            // Read before the run leaves the lease's queue: whether it was still waiting there when it ended.
            var queuedForLease = _lease.Queue.Any(q => q.Run.RunId == run.RunId);
            _active.Remove(run.RunId);
            _lease.ReleaseLeaseOf(run.RunId);
            _stopRequested.TryRemove(run.RunId, out _);
            if (_stopping || result is null) return; // left open: the next start reports it interrupted
            if (RetryNotStarted(run, result)) return;
            if (!result.Succeeded && result.FailureClass == FailureClasses.Rate) result = SettleLimit(run, result);
            _store.InTransaction(() =>
            {
                _store.EndRun(run.RunId, result.Succeeded ? "completed" : "failed", result.Reason);
                var wakeManager = WakeManagerPolicy.OfRun(run.Items);
                // A member that ends without handing back but asked to be woken in this deliverable is not stuck: say when
                // it comes back. A wake in another deliverable brings it back there, not here.
                var wake = run.Member.Role == MemberRole.Member && !run.HandedBack ? _store.NextWakeOf(run.Member.Id, run.Correlation) : null;
                // The run's stalls and lease waits, for the board's time accounting. The lease waits come from the
                // lease's own queue too (ReleaseLeaseOf above ended a wait still queued), so a run without an idle clock has them.
                var spans = _lease.ActivityOf(run, _store.Clock.GetUtcNow());
                var notWoken = wakeManager is null && result.Succeeded ? ManagerNotWoken(run, wake is not null, queuedForLease) : null;
                var requeued = notWoken == WakeManagerPolicy.QueuedForLease ? run.Items.Select(i => i.Seq).ToArray() : null;
                // A retrospective due in this run: done (recorded here) or the retro item takes over, in this transaction.
                var retroDone = RetroAtRunEnd(run, result.Succeeded);
                _store.Append(new NewMessage(result.Succeeded ? MessageTypes.Completed : MessageTypes.Failed,
                    WakeManagerPolicy.WithChoice(JsonSerializer.Serialize(new
                    {
                        runId = run.RunId,
                        items = run.Items.Count,
                        reason = result.Reason,
                        failureClass = result.Succeeded ? null : result.FailureClass ?? FailureClasses.Failed,
                        run = result.Details,
                        handedBack = run.Member.Role == MemberRole.Member ? run.HandedBack : (bool?)null,
                        wake = wake is null ? null : new { at = wake.DueAt.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture), note = wake.Note },
                        blocked = run.Blocked.Select(b => new { item = b.Item, instruction = b.Instruction, reason = b.Reason }).ToArray(),
                        activity = spans is null || (spans.Stalls.Count == 0 && spans.Holds.Count == 0) ? null : new
                        {
                            stalls = spans.Stalls.Select(s => new { start = Iso(s.Start), end = Iso(s.End) }).ToArray(),
                            holds = spans.Holds.Select(s => new { start = Iso(s.Start), end = Iso(s.End) }).ToArray(),
                        },
                        managerNotWoken = notWoken,
                        requeued,
                        retroDone,
                    }), wakeManager),
                    run.Member.Qualified, run.Causation));
                if (requeued is not null)
                {
                    // Back on the member's own queue, held until a lease place frees (EnqueueEligible).
                    _store.UnstartPendingOfRun(run.RunId);
                    _leaseWaiters.RemoveAll(w => w.MemberId == run.Member.Id);
                    _leaseWaiters.Add((run.Member.Id, run.Member.Qualified, [.. requeued], _store.Clock.GetUtcNow(), run.Correlation));
                    Log($"run {Shown(run.Member.TeamId, Teams.IdentKind.BusRun, run.RunId)} of {run.Member.Qualified} ended queued for the heavy-work lease: its {requeued.Length} item(s) " +
                        "go again when a lease place frees; the Manager is not woken");
                }
                else _store.RemovePendingOfRun(run.RunId);
                if (wakeManager is not null && result.Succeeded) DeclareQuietTriggerDeliverable(run);
                if (!result.Succeeded) _store.SetFailureClass(run.RunId, result.FailureClass ?? FailureClasses.Failed);
            });
            // The mark outlives the run's text: a policy save clears it, and the failed row stays as it was.
            if (!result.Succeeded && Policy.PolicyStore.IsRefusedStart(result.FailureClass, result.Reason))
                Policies?.MarkPolicyRefusedStart(run.Member.Id, result.Reason!);
            // The idle reminder is decided in the next pump pass, after what the run published has been delivered.
            if (result.Succeeded) _endedRuns.Add(run);
            _stall.RunEnded(); // the stall watcher looks at once in the next pass
            Signal();
        }
        finally
        {
            cancel.Dispose();
            GateHeld(nameof(ExecuteAsync), taken);
            ReleaseGate();
        }
    }

    /// <summary>
    /// A run whose agent never started (the host could not get it ready) gives its deliveries back to the member's queue
    /// and goes again after <see cref="BusOptions.NotStartedRetryDelay"/>, up to <see cref="BusOptions.NotStartedRetries"/>
    /// times for the same batch. Nothing is published for such a try, so nobody is woken by it; the last one is reported
    /// failed as usual. The caller holds the gate.
    /// </summary>
    private bool RetryNotStarted(RunContext run, RunResult result)
    {
        if (result.Succeeded || result.FailureClass != FailureClasses.NotStarted) return false;
        var tries = _store.NotStartedRuns(run.Member.Id, run.Causation);
        if (tries >= _options.NotStartedRetries) return false;
        _store.InTransaction(() =>
        {
            _store.EndRun(run.RunId, "failed", result.Reason);
            _store.SetFailureClass(run.RunId, FailureClasses.NotStarted);
            _store.UnstartPendingOfRun(run.RunId);
        });
        var delay = _options.NotStartedRetryDelay;
        _notStartedUntil[run.Member.Id] = new ElapsedWait(ElapsedClock, delay);
        Log($"run {Shown(run.Member.TeamId, Teams.IdentKind.BusRun, run.RunId)} of {run.Member.Qualified} did not start ({result.Reason}); its {run.Items.Count} item(s) go again in {delay.TotalSeconds:0}s (try {tries + 2} of {_options.NotStartedRetries + 1})");
        _ = Task.Delay(delay, _stop.Token).ContinueWith(_ => Signal(), TaskScheduler.Default);
        Signal();
        return true;
    }

    /// <summary>
    /// A trigger's run that ends well without handing back, under a wake choice that does not wake the Manager for it,
    /// leaves nobody to declare its deliverable: the app declares it (declaredByPlatform), when nothing else is
    /// working the deliverable and nobody declared it in the run. A hand-back leaves it to the Manager it wakes.
    /// </summary>
    private void DeclareQuietTriggerDeliverable(RunContext run)
    {
        var correlation = run.Correlation;
        if (run.HandedBack || _store.DeliverableDeclared(correlation)) return;
        if (Busy(run.Member, correlation, watcher: null).Count != 0) return;
        var delivered = $"{run.Member.Name}'s scheduled run finished without handing anything back; the app closed this deliverable " +
            "(the trigger wakes the Manager only for a hand-back or a failure).";
        _store.Append(new NewMessage(MessageTypes.DeliverableCompleted,
            JsonSerializer.Serialize(new { delivered, declaredBy = MessageTypes.HostSource, declaredByPlatform = true, onBehalfOf = run.Member.Qualified }),
            MessageTypes.HostSource, run.Causation));
        Log($"deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, correlation)}: declared by the app after {run.Member.Qualified}'s quiet scheduled run");
    }

    /// <summary>
    /// Why a member's run that ended well does not wake the Manager (null: it does). Only a member's run that neither
    /// handed back nor reported blocked: one that set a wake_me comes back at its wake (<see cref="WakeManagerPolicy.WakeDue"/>);
    /// one still queued for the heavy-work lease goes again when a place frees (<see cref="WakeManagerPolicy.QueuedForLease"/>),
    /// once: work already put back once that ends queued again wakes the Manager. The caller holds the gate.
    /// </summary>
    private string? ManagerNotWoken(RunContext run, bool wakeSet, bool queuedForLease)
    {
        if (run.Member.Role != MemberRole.Member || run.HandedBack || run.Blocked.Count != 0) return null;
        if (wakeSet) return WakeManagerPolicy.WakeDue;
        if (!queuedForLease) return null;
        var seqs = run.Items.Select(i => i.Seq).ToHashSet();
        var putBackBefore = _store.Deliverable(run.Correlation).Any(m =>
            string.Equals(m.Source, run.Member.Qualified, StringComparison.OrdinalIgnoreCase)
            && WakeManagerPolicy.RequeuedOf(m).Any(seqs.Contains));
        return putBackBefore ? null : WakeManagerPolicy.QueuedForLease;
    }

    // ------------------------------------------------------------------ plumbing

    /// <param name="caller">The method that takes the gate: named in the slow-hold line.</param>
    private async Task<T> WithGate<T>(Func<T> work, CancellationToken ct, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        await _gate.WaitAsync(ct);
        var taken = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            return work();
        }
        finally
        {
            GateHeld(caller, taken);
            ReleaseGate();
        }
    }

    private Task WithGate(Action work, CancellationToken ct, [System.Runtime.CompilerServices.CallerMemberName] string caller = "") =>
        WithGate(() => { work(); return 0; }, ct, caller);

    // The slow holds not yet written (the rate limit), and when the last line was written. Under the gate.
    private int _slowHoldsUnwritten;
    private long _slowHoldWrittenAt;

    /// <summary>
    /// Called by whoever holds the gate, just before releasing it. Every agent tool call, delivery and admission waits
    /// on the gate, so a long hold is a stall of all of them: one that reaches <see cref="BusOptions.SlowGateHold"/> is
    /// written as a warning with the holder's name and the time, at most once per <see cref="BusOptions.SlowGateReportEvery"/>.
    /// </summary>
    private void GateHeld(string caller, long taken)
    {
        var held = System.Diagnostics.Stopwatch.GetElapsedTime(taken);
        if (held < _options.SlowGateHold) return;
        _slowHoldsUnwritten++;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_slowHoldWrittenAt != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(_slowHoldWrittenAt, now) < _options.SlowGateReportEvery) return;
        var ms = (long)held.TotalMilliseconds;
        Logs.Diag.Warning("bus", $"the bus gate was held for {ms} ms by {caller}",
            ("caller", caller), ("ms", ms), ("count", _slowHoldsUnwritten));
        _slowHoldsUnwritten = 0;
        _slowHoldWrittenAt = now;
    }

    private void Log(string line) => _options.Log?.Invoke(line);

    /// <summary>
    /// Whether the gate is taken now, by anyone: a semaphore does not say by whom. The classes the engine calls under
    /// the gate assert it in a debug build.
    /// </summary>
    private bool GateIsHeld() => _gate.CurrentCount == 0;

    /// <summary>The skills offered to a run's member (its role, its team).</summary>
    internal IReadOnlyList<Skills.Skill> SkillsFor(MemberRef member)
    {
        var role = member.Role == MemberRole.Manager ? "manager" : "member";
        return _options.Skills?.Offered(role, member.TeamId)
            ?? Skills.SkillCatalog.BuiltIns.Where(x => x.Kind == Skills.SkillKinds.BuiltIn && x.Name is "manager" or "member" && x.OfferedTo(role)).ToList();
    }

    internal Skills.Skill SkillFor(MemberRef member, string name)
    {
        var offered = SkillsFor(member);
        return offered.FirstOrDefault(x => string.Equals(x.Name, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"no skill named '{name}' is offered to you. Offered: {string.Join(", ", offered.Select(x => x.Name))}");
    }
}
