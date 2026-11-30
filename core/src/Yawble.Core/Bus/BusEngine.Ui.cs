using Yawble.Core.Agents.Profiles;
using Yawble.Core.Policy;
using Yawble.Core.Scheduling;

namespace Yawble.Core.Bus;

/// <summary>One team in the team list: its running and queued counts.</summary>
/// <param name="Members">How many agents the team has: its members that are not a script's.</param>
/// <param name="Scripts">How many of the team's members are a script's (each script is one member).</param>
/// <param name="DeliverableExpiryDays">The team's deliverableExpiryDays: an open deliverable nobody works expires after this many days.</param>
/// <param name="Waiting">How many of the team's members have an open needs_decision (the rule the agent cards use,
/// OpenDecisionByMember). The team pill says "Waiting on you" while it is above 0 and nothing runs.</param>
public sealed record TeamSummary(long Id, string Name, string? RepoPath, int Members, int Running, int Queued, bool Paused = false, bool Archived = false,
    int DeliverableExpiryDays = BusEngine.DefaultDeliverableExpiryDays, int Waiting = 0, int Scripts = 0)
{
    /// <summary>The counts in words, for the Concierge: "3 agents", or "3 agents and 1 script" when the team has scripts.</summary>
    public string MembersText => $"{Members} agent{(Members == 1 ? "" : "s")}" + (Scripts > 0 ? $" and {Scripts} script{(Scripts == 1 ? "" : "s")}" : "");
}

/// <summary>The team list and each team's open questions (needs_decision messages the person has not answered), by team name.</summary>
public sealed record TeamsOverview(IReadOnlyList<TeamSummary> Teams, IReadOnlyDictionary<string, IReadOnlyList<Message>> OpenDecisions);

/// <summary>The header: global running / limit, and how many wait for a slot across all teams. <paramref name="Scripts"/>:
/// how many of <paramref name="Running"/> are a script's run (one a tell started holds a slot as an agent's run does);
/// the rest are agents.</summary>
public sealed record RunSlots(int Running, int Limit, int Queued, int Scripts = 0);

/// <summary>One agent card: the member, its state, queue position and the last run's outcome. Interactive: the
/// member holds or waits for an interactive terminal session (not a headless run), so the pane's ✕ may end it.
/// LastRunFailureClass: the last run's runs.failure_class (stopped, timeout, idle, interrupted, ...; null when it did not
/// fail): a run the person stopped is recorded failed with class "stopped" and is shown as stopped, not failed.
/// DecisionId: the member's newest unanswered needs_decision (its message seq); while there is one, StatusLine is
/// "Waiting on you: ..." (BusEngine.WaitingOnYou), not whatever the member reported after it.
/// WaitState / WaitsFor: with QueuedInstructions, why they have not started (WaitStates: queued, waits-for-run with
/// the sender's name, held, pending); null when none waits. State: running | idle | one of WaitStates: queued while
/// the member is in the run queue, else its WaitState when work waits (waits-for-run, held, pending), else idle.
/// RunDeliverables: the deliverables (CorrelationIds) the active run's items belong to, distinct, oldest first; empty when
/// the member has no run (idle, queued, or an interactive session, which has no run items). Always on the wire as
/// runDeliverables, an array of numbers.</summary>
/// <summary>A team as the Monitor reads it: its members' cards and its members' latest reports (by member name).</summary>
public sealed record MonitorTeam(long Id, string Name, IReadOnlyList<AgentCard> Cards, IReadOnlyDictionary<string, Message> Reports);

public sealed record AgentCard(
    MemberRow Member, string State, int? QueuePosition, int QueueLength, int QueuedInstructions, string? StatusLine,
    long? RunId, string? RunStartedAt, string? LastRunState, string? LastRunReason,
    string? Lease = null, string? LeaseWhat = null, int? LeasePosition = null,
    bool Interactive = false, string? LastRunFailureClass = null, long? DecisionId = null,
    string? WaitState = null, string? WaitsFor = null, IReadOnlyList<long>? RunDeliverables = null)
{
    /// <summary>Never null: a card built without it lists no deliverables.</summary>
    public IReadOnlyList<long> RunDeliverables { get; init; } = RunDeliverables ?? [];

    /// <summary>The distinct deliverables of a run's items, in the order they first appear (items are oldest first).</summary>
    internal static IReadOnlyList<long> DeliverablesOf(IReadOnlyList<Message>? items) =>
        items is null ? [] : [.. items.Select(i => i.CorrelationId).Distinct()];

    /// <summary>The last run ended because the person (or the app on their behalf) stopped it: not a failure to flag.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LastRunStopped => LastRunState == "failed" && LastRunFailureClass == FailureClasses.Stopped;

    /// <summary>The last run failed in a way that wants the person's eye (any failure but a stop).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LastRunFailed => LastRunState == "failed" && !LastRunStopped;
}

/// <summary>
/// The UI's operations on the bus. Every change goes through the same gate as the pump; the reads the screens poll run
/// beside it (see BusEngine.ReadSide.cs).
/// </summary>
public sealed partial class BusEngine
{
    public async Task<long> CreateTeamAsync(string name, string managerName, string managerCli, string? repoPath, CancellationToken ct = default)
    {
        MemberRow? manager = null;
        var id = await WithGate(() => _store.InTransaction(() =>
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains('/')) throw new BusRefusal("bad_name", "a team name is non-empty and has no '/'");
            if (_store.Teams().Any(t => string.Equals(t.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)))
                throw new BusRefusal("exists", $"there is already a team named '{name.Trim()}'");
            var team = _store.CreateTeam(name.Trim());
            var m = AddMember(team, managerName, MemberRole.Manager, CheckCli(managerCli));
            _store.SetTeamRepo(team, string.IsNullOrWhiteSpace(repoPath) ? null : repoPath.Trim());
            manager = _store.MemberRows(memberId: m.Id).Single();
            return team;
        }), ct);
        LogFirstAgent(manager!, Agents.Profiles.AgentChangeLog.HowTeamCreate);
        return id;
    }

    /// <summary>Adds a member. <paramref name="how"/> is what its first agent_changes row says (team_create when it comes
    /// with a new team; otherwise settings, or the Concierge's tool when the Concierge asked).</summary>
    public async Task<MemberRow> AddMemberAsync(long teamId, string name, string cli, CancellationToken ct = default, string? how = null)
    {
        var row = await AddMemberCoreAsync(teamId, name, cli, ct);
        LogFirstAgent(row, how ?? HowNow());
        return row;
    }

    private static string HowNow() => Provenance.Actor.Current?.Via switch
    {
        Provenance.Actor.Concierge => Agents.Profiles.AgentChangeLog.HowConciergeTool,
        Provenance.Actor.External => Agents.Profiles.AgentChangeLog.HowCompanion, // yawble-companion's team_agent_change
        _ => Agents.Profiles.AgentChangeLog.HowSettings,
    };

    /// <summary>The change log: a new Manager's or member's first agent and model, one agent_changes row (from nothing).
    /// Written after the transaction, never inside it.</summary>
    private void LogFirstAgent(MemberRow m, string how, Provenance.Actor? actor = null)
    {
        if (AgentChanges is not { } changes) return;
        var manager = m.Role == "manager";
        changes.RecordSubjectChange(manager ? Agents.Profiles.AgentChangeLog.KindManagerAgent : Agents.Profiles.AgentChangeLog.KindMemberAgent,
            manager ? Agents.Profiles.AgentChangeLog.ManagerSubject(m.Team) : Agents.Profiles.AgentChangeLog.MemberSubject(m.Team, m.Name),
            new Agents.Profiles.AgentSetting("", ""), new Agents.Profiles.AgentSetting(m.Cli, m.Model), how, actor,
            m.HireRole is { } role ? Agents.Profiles.AgentChangeLog.RoleDetail(role) : null);
    }

    private Task<MemberRow> AddMemberCoreAsync(long teamId, string name, string cli, CancellationToken ct) =>
        WithGate(() => _store.InTransaction(() =>
        {
            if (_store.Team(teamId) is null) throw new BusRefusal("no_such_team", $"there is no team {teamId}");
            string id;
            try { id = Teams.MemberNames.IdFor(name); }
            catch (ArgumentException e) { throw new BusRefusal("bad_name", e.Message); }
            if (_store.MemberRows(teamId).Any(m => string.Equals(m.Name, id, StringComparison.OrdinalIgnoreCase)))
                throw new BusRefusal("exists", $"the team already has a member '{id}'");
            var m = AddMember(teamId, id, MemberRole.Member, CheckCli(cli), Teams.MemberNameList.GivenNameOf(name));
            return _store.MemberRows(memberId: m.Id).Single();
        }), ct);

    /// <summary>Removes an agent. Refused for the Manager and while it runs; its queued work is dropped with it.</summary>
    public async Task RemoveMemberAsync(long memberId, CancellationToken ct = default)
    {
        var closedAsks = await WithGate(() => _store.InTransaction(() =>
        {
            var member = _store.Member(memberId) ?? throw new BusRefusal("no_such_member", $"there is no member {memberId}");
            if (member.Role == MemberRole.Manager) throw new BusRefusal("not_allowed", "a team's Manager cannot be removed");
            if (_active.Values.Any(a => a.Context.Member.Id == memberId) || HasSession(memberId))
                throw new BusRefusal("running", $"{member.Name} is running; stop it first");
            var closed = _store.DeleteMember(member);
            _statusLines.TryRemove(memberId, out _);
            return closed;
        }), ct);
        // Its waiting network and folder asks closed with it: Needs you refreshes.
        if (closedAsks.NetworkAsks > 0) NetworkAsks?.Changed?.Invoke();
        if (closedAsks.FolderAsks > 0) FolderAsks?.Changed?.Invoke();
    }

    public async Task<MemberRow> UpdateMemberAsync(long memberId, string cli, string instructions, string model, string credential, CancellationToken ct = default)
    {
        var before = _store.MemberRows(memberId: memberId).SingleOrDefault();
        var after = await UpdateMemberCoreAsync(memberId, cli, instructions, model, credential, ct);
        // The change log: one agent_changes row when the agent or model changed (written after the transaction, never inside it).
        if (before is not null && AgentChanges is { } changes)
        {
            var kind = before.Role == "manager" ? Agents.Profiles.AgentChangeLog.KindManagerAgent : Agents.Profiles.AgentChangeLog.KindMemberAgent;
            var subject = before.Role == "manager" ? Agents.Profiles.AgentChangeLog.ManagerSubject(before.Team) : Agents.Profiles.AgentChangeLog.MemberSubject(before.Team, before.Name);
            var how = HowNow();
            changes.RecordSubjectChange(kind, subject, new Agents.Profiles.AgentSetting(before.Cli, before.Model), new Agents.Profiles.AgentSetting(after.Cli, after.Model), how);
        }
        return after;
    }

    /// <summary>Where member and Manager agent or model changes are logged (set by the app; null when nothing looks).</summary>
    public Agents.Profiles.AgentChangeLog? AgentChanges { get; set; }

    private Task<MemberRow> UpdateMemberCoreAsync(long memberId, string cli, string instructions, string model, string credential, CancellationToken ct) =>
        WithGate(() => _store.InTransaction(() =>
        {
            var row = _store.MemberRows(memberId: memberId).SingleOrDefault()
                ?? throw new BusRefusal("no_such_member", $"there is no member {memberId}");
            cli = CheckCli(cli);
            credential = string.IsNullOrWhiteSpace(credential) ? "default" : credential;
            var allowed = AgentResolver.Resolve(cli).Cli.Id() switch
            {
                "claude" => new[] { "default", "subscription", "apiKey" },
                "grok" => ["default", "login", "apiKey"],
                _ => ["default"], // the CLI's own sign-in on this computer, nothing else
            };
            if (!allowed.Contains(credential))
                throw new BusRefusal("bad_credential", $"'{credential}' is not a credential mode for {cli} (one of: {string.Join(", ", allowed)})");
            _ = row;
            _store.UpdateMember(memberId, cli, instructions ?? "", (model ?? "").Trim(), credential);
            return _store.MemberRows(memberId: memberId).Single();
        }), ct);

    /// <summary>The team list, under the gate: what the tools, the Concierge and every change look a team up in.</summary>
    public async Task<IReadOnlyList<TeamSummary>> TeamsAsync(CancellationToken ct = default) =>
        (await WithGate(() => TeamsOverview(_store, BuildView()), ct)).Teams;

    /// <summary>
    /// Every team's summary and every team's open questions (by team name; a team with none has no entry), from one
    /// open-questions statement however many teams there are. A screen's read (app.overview): it runs without the gate.
    /// </summary>
    public Task<TeamsOverview> TeamsOverviewAsync(CancellationToken ct = default) => ReadAsync(TeamsOverview, ct);

    /// <summary>The team list for a screen (the board, a team's questions and deliverables, the cloud dashboard's summary): read without the gate.</summary>
    public async Task<IReadOnlyList<TeamSummary>> TeamsForScreenAsync(CancellationToken ct = default) => (await ReadAsync(TeamsOverview, ct)).Teams;

    private static TeamsOverview TeamsOverview(BusStore store, EngineView view)
    {
        var queue = store.Queue();
        var members = store.MemberRows();
        var open = store.OpenDecisionsByTeam();
        // A script is a member too (it runs and queues like one), but it is not an agent: it is counted apart.
        var scripts = store.ScriptMemberIds();
        var teams = store.Teams().Select(t =>
        {
            var mine = members.Where(m => m.TeamId == t.Id).ToList();
            var ids = mine.Select(m => m.Id).ToHashSet();
            // The member cards' rule: a member with an open needs_decision waits on the person.
            var asking = open.GetValueOrDefault(t.Name)?.Select(m => m.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var waiting = asking is null ? 0 : mine.Count(m => asking.Contains($"{m.Team}/{m.Name}"));
            var scriptCount = ids.Count(scripts.Contains);
            return new TeamSummary(t.Id, t.Name, t.RepoPath, ids.Count - scriptCount,
                // An interactive session holds a run slot, so it counts as running.
                view.Runs.Count(r => ids.Contains(r.Member.Id)) + view.Sessions.Count(ids.Contains),
                queue.Count(q => ids.Contains(q.MemberId)), t.Paused, t.Archived, t.DeliverableExpiryDays ?? DefaultDeliverableExpiryDays, waiting, scriptCount);
        }).ToArray();
        return new TeamsOverview(teams, open);
    }

    /// <summary>The members that are a script's, every team's: counted as scripts, never as agents.</summary>
    public Task<IReadOnlySet<long>> ScriptMemberIdsAsync(CancellationToken ct = default) => WithGate(() => _store.ScriptMemberIds(), ct);

    /// <summary>The same members for a screen (the cloud dashboard's summary): read without the gate.</summary>
    public Task<IReadOnlySet<long>> ScriptMemberIdsForScreenAsync(CancellationToken ct = default) => ReadRowsAsync(store => store.ScriptMemberIds(), ct);

    /// <summary>The run slots, under the gate (the tools, the Concierge, the Cloud Link's summary).</summary>
    public Task<RunSlots> RunSlotsAsync(CancellationToken ct = default) => WithGate(() => RunSlots(_store, BuildView()), ct);

    /// <summary>The run slots for a screen (app.overview): read without the gate.</summary>
    public Task<RunSlots> RunSlotsForScreenAsync(CancellationToken ct = default) => ReadAsync(RunSlots, ct);

    private RunSlots RunSlots(BusStore store, EngineView view)
    {
        var scripts = view.Runs.Count == 0 ? 0 : view.Runs.Count(r => store.ScriptMemberIds().Contains(r.Member.Id));
        // An interactive session holds a slot as a run does.
        return new RunSlots(view.Runs.Count + view.Sessions.Count, _options.MaxConcurrentAgents(), store.Queue().Count, scripts);
    }

    /// <summary>A team's member cards, under the gate: what the tools, the Concierge and every change look a member up in.</summary>
    public Task<IReadOnlyList<AgentCard>> AgentCardsAsync(long teamId, CancellationToken ct = default) =>
        WithGate(() =>
        {
            TidyLease(_store.Clock.GetUtcNow());
            return CardsOf(_store, BuildView(), teamId, _store.Queue(), _store.Pending(started: false), _store.HeldTeams());
        }, ct);

    /// <summary>A team's member cards for a screen (teams.agents, polled every second): read without the gate.</summary>
    public Task<IReadOnlyList<AgentCard>> AgentCardsForScreenAsync(long teamId, CancellationToken ct = default) =>
        ReadAsync((store, view) => CardsOf(store, view, teamId, store.Queue(), store.Pending(started: false), store.HeldTeams()), ct, tidyLease: true);

    /// <summary>
    /// monitor.snapshot's read: every team with its members' cards and its members' latest reports, in one read without
    /// the gate. The run queue, the work not started and the paused teams are read once for all the teams.
    /// </summary>
    public Task<IReadOnlyList<MonitorTeam>> MonitorSnapshotAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<MonitorTeam>>((store, view) =>
        {
            var queue = store.Queue();
            var unstarted = store.Pending(started: false);
            var held = store.HeldTeams();
            return store.Teams().Select(t => new MonitorTeam(t.Id, t.Name, CardsOf(store, view, t.Id, queue, unstarted, held), store.LatestReports(t.Name))).ToArray();
        }, ct, tidyLease: true);

    /// <summary>
    /// A team's member cards from what the caller read once (the run queue, the work not started, the paused teams), from
    /// the store and the engine's state given: the bus store and the state now under the gate, or a screen's reader and view.
    /// </summary>
    private IReadOnlyList<AgentCard> CardsOf(BusStore store, EngineView view, long teamId, IReadOnlyList<BusStore.QueueRow> queue, IReadOnlyList<BusStore.PendingRow> unstarted, IReadOnlySet<long> held)
    {
        var rows = store.MemberRows(teamId);
        var lastRuns = store.LastRuns(teamId);
        // A member with an open needs_decision shows "Waiting on you" (and the decision's id), whatever it said after.
        var asking = rows.Count == 0 ? new Dictionary<string, Message>(StringComparer.OrdinalIgnoreCase) : OpenDecisionByMember(store, rows[0].Team);
        return rows.Select(m =>
        {
            var lease = LeaseOf(m.Id, view.LeaseHolders, view.LeaseQueue);
            var active = view.Runs.FirstOrDefault(r => r.Member.Id == m.Id);
            var position = RunScheduler.PositionOf(queue, q => q.MemberId == m.Id);
            var qualified = $"{m.Team}/{m.Name}";
            var last = lastRuns.GetValueOrDefault(m.Id);
            var decision = asking.GetValueOrDefault(qualified);
            var mine = unstarted.Where(p => string.Equals(p.Subscriber, qualified, StringComparison.OrdinalIgnoreCase)).ToList();
            var (waitState, waitsFor) = mine.Count == 0 ? (null, null) : WaitOf(m.Id, m.TeamId, mine, queue, held, view.Runs);
            return new AgentCard(m,
                // A live interactive session holds a slot: the card shows it running (and Stop ends it).
                // Work not started and not in the run queue says why (waits-for-run, held, pending), as WaitOf does.
                active is not null || view.Sessions.Contains(m.Id) ? "running" : position is not null ? WaitStates.Queued : waitState ?? "idle",
                position, queue.Count,
                mine.Count,
                decision is not null ? WaitingLine(decision) : _statusLines.GetValueOrDefault(m.Id),
                active?.RunId,
                active is null ? null : last?.StartedAt,
                last?.State, last?.Reason,
                lease?.State, lease?.What, lease?.Position,
                view.HasSession(m.Id), last?.FailureClass, decision?.Seq, waitState, waitsFor,
                AgentCard.DeliverablesOf(active?.Items));
        }).ToArray();
    }

    public Task<MemberRow?> MemberAsync(long memberId, CancellationToken ct = default) =>
        WithGate(() => _store.MemberRows(memberId: memberId).SingleOrDefault(), ct);

    /// <summary>Every member's row, under the gate (policy saves, sandbox layouts, the board's projector).</summary>
    public Task<IReadOnlyList<MemberRow>> AllMemberRowsAsync(CancellationToken ct = default) =>
        WithGate(() => _store.MemberRows(), ct);

    /// <summary>Every member's row for a screen (teams.agents, polled every second): read without the gate.</summary>
    public Task<IReadOnlyList<MemberRow>> AllMemberRowsForScreenAsync(CancellationToken ct = default) =>
        ReadRowsAsync(store => store.MemberRows(), ct);

    /// <summary>
    /// The oldest <paramref name="limit"/> messages after <paramref name="after"/>, for the board's projector. The log
    /// only grows and its rows are committed in seq order, so the committed rows are all the projector can use: read
    /// without the gate.
    /// </summary>
    public Task<IReadOnlyList<Message>> MessagesFromAsync(long after, int limit, CancellationToken ct = default) =>
        ReadRowsAsync(store => store.MessagesFrom(after, limit), ct);

    /// <summary>A page of the log and its end, for the Monitor's feed: read without the gate.</summary>
    public Task<(long End, IReadOnlyList<Message> Messages)> MessagesPageAsync(long after, int limit, CancellationToken ct = default) =>
        ReadRowsAsync(store => (store.MaxSeq(), store.MessagesPage(after, limit)), ct);

    /// <summary>Each member's newest report in a team, by member name (the cards' attention): read without the gate.</summary>
    public Task<IReadOnlyDictionary<string, Message>> LatestReportsAsync(string team, CancellationToken ct = default) =>
        ReadRowsAsync(store => store.LatestReports(team), ct);

    /// <summary>A team's open questions, under the gate: answering one is refused by what this returns.</summary>
    public Task<IReadOnlyList<Message>> OpenDecisionsAsync(string team, CancellationToken ct = default) =>
        WithGate(() => _store.OpenDecisions(team), ct);

    /// <summary>A team's open questions for a screen (bus.decisions, the board, the cloud dashboard's summary): read without the gate.</summary>
    public Task<IReadOnlyList<Message>> OpenDecisionsForScreenAsync(string team, CancellationToken ct = default) =>
        ReadRowsAsync(store => store.OpenDecisions(team), ct);

    /// <summary>The newest message's seq (0 when the log is empty): where a new Concierge watch starts.</summary>
    public Task<long> MaxSeqAsync(CancellationToken ct = default) => WithGate(() => _store.MaxSeq(), ct);

    /// <summary>The messages of these types after <paramref name="after"/>, and the end of the log they were read up to.</summary>
    public Task<(long End, IReadOnlyList<Message> Messages)> MessagesSinceAsync(long after, IReadOnlyCollection<string> types, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var end = _store.MaxSeq();
            return (end, end <= after ? (IReadOnlyList<Message>)[] : _store.MessagesAfter(after, end, types));
        }, ct);

    /// <summary>One message by seq (a deliverable's root instruction names the team it was given to).</summary>
    public Task<Message?> FindMessageAsync(long seq, CancellationToken ct = default) => WithGate(() => _store.Find(seq), ct);

    /// <summary>A team's latest messages, oldest first (the Concierge's team_activity, the doctor): read without the gate.</summary>
    public Task<IReadOnlyList<Message>> RecentTeamMessagesAsync(string team, int limit, CancellationToken ct = default) =>
        ReadRowsAsync(store => store.RecentTeamMessages(team, limit), ct);

    /// <summary>One deliverable's messages, oldest first (the board's timeline of a deliverable, deliverables.get): read without the gate.</summary>
    public Task<IReadOnlyList<Message>> DeliverableThreadAsync(long correlation, CancellationToken ct = default) =>
        ReadRowsAsync(store => store.Deliverable(correlation), ct);

    /// <summary>
    /// The runs working now and their quiet stretches so far (live Stalled and Waiting-for-a-slot time), for the times
    /// the board and deliverables.get show: a screen's read, without the gate.
    /// </summary>
    public Task<IReadOnlyList<LiveRunActivity>> LiveActivityAsync(CancellationToken ct = default) =>
        ReadAsync((store, view) =>
        {
            var now = store.Clock.GetUtcNow();
            return LiveActivity(now, store, view.Runs, r => view.ActivityOf(r, now));
        }, ct);

    /// <summary>
    /// Every active run of <paramref name="runs"/>, with its lease waits from the lease's own queue (not only a run with an
    /// idle clock). And every member in the run queue, once per deliverable of its ripe undelivered work, since it joined.
    /// </summary>
    private static IReadOnlyList<LiveRunActivity> LiveActivity(DateTimeOffset now, BusStore store, IReadOnlyList<RunContext> runs, Func<RunContext, RunActivitySpans> activityOf)
    {
        List<LiveRunActivity> live = [.. runs.Select(r => (Context: r, Spans: activityOf(r)))
            .Where(x => x.Spans.Stalls.Count > 0 || x.Spans.Holds.Count > 0)
            .Select(x => new LiveRunActivity(x.Context.Member.Team, x.Context.Member.Name, x.Context.Correlation, x.Spans))];
        var queue = store.Queue().Where(q => q.Kind == QueueKinds.Run).ToList();
        if (queue.Count == 0) return live;
        var unstarted = store.Pending(started: false);
        foreach (var q in queue)
        {
            if (store.Member(q.MemberId) is not { } m) continue;
            var since = Yawble.Core.Board.BoardStore.Time(q.EnqueuedAt);
            foreach (var w in unstarted.Where(p => string.Equals(p.Subscriber, m.Qualified, StringComparison.OrdinalIgnoreCase) && HeldBy(p, runs) is null)
                         .Select(p => p.Correlation).Distinct())
                live.Add(new LiveRunActivity(m.Team, m.Name, w, RunActivitySpans.None, since));
        }
        return live;
    }

    /// <summary>The active run of a member, if any (the terminal window attaches to it).</summary>
    public Task<long?> ActiveRunOfAsync(long memberId, CancellationToken ct = default) =>
        WithGate(() => _active.Values.FirstOrDefault(a => a.Context.Member.Id == memberId)?.Context.RunId, ct);

    /// <summary>
    /// Stop: <see cref="StopMemberAsync(long, CancellationToken)"/>. Cancels the member's active
    /// run (recorded failed, class "stopped") or its interactive session, or withdraws a session still waiting for a
    /// slot, and gives the slot to the next queued entry. The launcher owns ending the sandbox tree.
    /// </summary>
    public Task<bool> StopMemberRunAsync(long memberId, CancellationToken ct = default) => StopMemberAsync(memberId, ct);

    /// <summary>Resolves custom agent names (a member's cli may be one); set by the app, null = built-in CLI ids only.</summary>
    public Agents.Profiles.IAgentResolver? AgentResolver { get; set; }

    /// <summary>The stored form of an agent name (a built-in's id or a custom agent's name), or a refusal naming what is accepted.</summary>
    private string CheckCli(string cli) => AgentResolver.Canonical(cli ?? "")
        ?? throw new BusRefusal("bad_cli", $"'{cli}' is not an agent ({string.Join(", ", AgentResolver?.Names() ?? AgentClis.Ids)})");

    /// <summary>
    /// The Manager hires a member into its own team: a new agent with its name, CLI and standing
    /// instructions (its job on the team). The name must be free in the team and usable as a folder name; the CLI is
    /// the Manager's own when none is given. Only a Manager may hire, and only into its own team. When the team has a hire
    /// list, <paramref name="role"/> must be one of its roles and the agent, model and job are that row's (HireTerms).
    /// </summary>
    internal async Task<MemberRow> HireAsync(RunContext run, string? name, string? cli, string? instructions, CancellationToken ct, string? role = null)
    {
        var row = await HireCoreAsync(run, name, cli, instructions, role, ct);
        LogFirstAgent(row, Agents.Profiles.AgentChangeLog.HowManagerHire, new Provenance.Actor(Provenance.Actor.Agent, run.Member.Qualified));
        return row;
    }

    private Task<MemberRow> HireCoreAsync(RunContext run, string? asked, string? askedCli, string? askedJob, string? role, CancellationToken ct) =>
        WithGate(() => _store.InTransaction(() =>
        {
            if (run.Member.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager hires members");
            var (name, cli, instructions, model, hireRole) = HireTerms(run.Member.TeamId, asked, askedCli, askedJob, role);
            // The job word alone gets a first name from the person's list; a full name must have an unused first name.
            var (label, given) = HireName(name);
            string trimmed;
            try
            {
                trimmed = Teams.MemberNames.IdFor(label);
            }
            catch (ArgumentException e)
            {
                throw new BusRefusal("bad_name", e.Message + "; name them for the job alone, e.g. 'Developer': the app adds the first name");
            }
            if (_store.MemberRows(run.Member.TeamId).Any(m => string.Equals(m.Name, trimmed, StringComparison.OrdinalIgnoreCase)))
                throw new BusRefusal("exists", $"the team already has a member named '{trimmed}'; pick another name, or tell that member");
            var own = _store.MemberRows(memberId: run.Member.Id).Single().Cli;
            var chosen = CheckCli(string.IsNullOrWhiteSpace(cli) ? own : cli.Trim());
            var m = AddMember(run.Member.TeamId, trimmed, MemberRole.Member, chosen, given);
            if (!string.IsNullOrWhiteSpace(instructions) || model.Length > 0) _store.UpdateMember(m.Id, chosen, (instructions ?? "").Trim(), model, "default");
            if (hireRole is not null) _store.SetHireRole(m.Id, hireRole);
            Log($"{run.Member.Qualified} hired {m.Qualified} ({chosen}{(hireRole is null ? "" : ", " + hireRole)})");
            return _store.MemberRows(memberId: m.Id).Single();
        }), ct);

    /// <summary>What the Manager may hire: every preset, with whether it can run on this computer now.</summary>
    internal async Task<IReadOnlyList<AgentChoice>> HiringAsync(CancellationToken ct)
    {
        var builtIns = _options.AvailableAgents is { } detect
            ? await detect(ct)
            : AgentClis.Ids.Select(id => new AgentChoice(id, true, "not checked")).ToList();
        return WithCustomAgents(builtIns);
    }

    /// <summary>The custom agents follow their base CLI's readiness (detection and sign-in are the base CLI's).</summary>
    private IReadOnlyList<AgentChoice> WithCustomAgents(IReadOnlyList<AgentChoice> builtIns)
    {
        if (AgentResolver is null) return builtIns;
        var all = builtIns.ToList();
        foreach (var name in AgentResolver.Names())
            if (!all.Any(c => string.Equals(c.Cli, name, StringComparison.OrdinalIgnoreCase))
                && builtIns.FirstOrDefault(c => c.Cli == AgentResolver.Resolve(name).Cli.Id()) is { } b)
                all.Add(b with { Cli = name });
        return all;
    }
}
