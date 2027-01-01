using static Yawble.Core.Bus.BusFacts;
using static Yawble.Core.Bus.DeliverableStatuses;

namespace Yawble.Core.Bus;

/// <summary>What the screens' reads take from the engine: its state as a view, the bus store's reader, and the gate for a database without one.</summary>
internal interface IBusScreenSource
{
    /// <summary>
    /// The engine's state for a screen's read: as it is now when the gate comes free within
    /// <see cref="BusOptions.ScreenGateWait"/>, else as it was at the gate's last release. With
    /// <paramref name="tidyLease"/> the heavy-work lease's time limit is applied first, when the gate was taken.
    /// </summary>
    Task<EngineView> ViewAsync(bool tidyLease, CancellationToken ct);

    /// <summary>The bus store's reader (a read-only connection of its own); null when the database is not a file. One caller at a time.</summary>
    BusStore? Reader();

    /// <summary>Runs <paramref name="read"/> on the bus store under the gate; <paramref name="caller"/> is named in the slow-hold line.</summary>
    Task<T> UnderGateAsync<T>(Func<BusStore, T> read, CancellationToken ct, string caller);
}

/// <summary>
/// The screens' reads. A screen polls (the lists of deliverables every few seconds, the member cards every second), and
/// its answer changes nothing, so its statements do not run under the gate: it takes the engine's in-memory state as a
/// view (a few small copies made under the gate), and reads the database on the store's reader (a read-only connection
/// of its own, one read at a time). Tool calls, delivery and admission go on beside it.
///
/// A read waits for the gate no longer than <see cref="BusOptions.ScreenGateWait"/>: behind a longer hold it answers
/// from the view published at the gate's last release. The rows are as new as the last commit, so between the view
/// and the rows the bus can move on, and a screen can show a member or a deliverable one step behind; its next poll
/// shows it right. A read whose answer decides a change or a refusal is the engine's, under the gate.
///
/// This class holds nothing of the engine but <see cref="IBusScreenSource"/>: it cannot take the gate or change the bus.
/// </summary>
public sealed partial class BusScreens
{
    private readonly IBusScreenSource _source;
    private readonly BusReadModel _model;
    private readonly DeliverablesPageReader _page;

    internal BusScreens(IBusScreenSource source, BusReadModel model, DeliverablesPageReader page)
    {
        _source = source;
        _model = model;
        _page = page;
    }

    public const int DefaultPageLimit = 200, MaxPageLimit = 1000;

    private Task<EngineView> ViewAsync(bool tidyLease, CancellationToken ct) => _source.ViewAsync(tidyLease, ct);

    /// <summary>
    /// Runs <paramref name="work"/> when no screen's read is in flight, and keeps the next one out until it is done
    /// (the engine closes the store, and with it the reader's connection).
    /// </summary>
    internal async Task WhenNoReadRunsAsync(Action work)
    {
        await _readGate.WaitAsync();
        try { work(); }
        finally { _readGate.Release(); }
    }

    /// <summary>One screen's read at a time uses the store's reader.</summary>
    private readonly SemaphoreSlim _readGate = new(1, 1);

    /// <summary>
    /// Runs a screen's read: <paramref name="read"/> gets the store's reader inside one transaction (one consistent
    /// state of the database) and the engine's view, and runs without the gate. It must touch nothing else of the
    /// engine's state. The view is taken under the gate when the gate comes free within
    /// <see cref="BusOptions.ScreenGateWait"/>, else it is the one published at the last release.
    /// <paramref name="tidyLease"/>: the read shows the heavy-work lease, so the lease's time limit is applied first
    /// (a change of state: only under the gate, skipped behind a long hold, whose holder or the next pump pass applies it).
    /// </summary>
    private async Task<T> ReadAsync<T>(Func<BusStore, EngineView, T> read, CancellationToken ct, bool tidyLease = false,
        [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        // The view first: the rows read after it are never older than it.
        var view = await ViewAsync(tidyLease, ct);
        return await ReadRowsAsync(store => read(store, view), ct, caller);
    }

    /// <summary>
    /// Runs a read of rows alone (nothing of the engine's in-memory state) on the store's reader, inside one transaction
    /// (one consistent state of the database). It never takes the gate, and it sees every change whose call has
    /// returned, since a change is committed before its call returns. When the database has no reader (it is not a
    /// file), the read runs under the gate on the bus store.
    /// </summary>
    private async Task<T> ReadRowsAsync<T>(Func<BusStore, T> read, CancellationToken ct, [System.Runtime.CompilerServices.CallerMemberName] string caller = "")
    {
        await _readGate.WaitAsync(ct);
        try
        {
            if (_source.Reader() is { } reader) return reader.InTransaction(() => read(reader));
        }
        finally
        {
            _readGate.Release();
        }
        return await _source.UnderGateAsync(read, ct, caller);
    }

    /// <summary>
    /// Every team's summary and every team's open questions (by team name; a team with none has no entry), from one
    /// open-questions statement however many teams there are. A screen's read (app.overview): it runs without the gate.
    /// </summary>
    public Task<TeamsOverview> TeamsOverviewAsync(CancellationToken ct = default) => ReadAsync(BusReadModel.TeamsOverview, ct);

    /// <summary>The team list for a screen (the board, a team's questions and deliverables, the cloud dashboard's summary): read without the gate.</summary>
    public async Task<IReadOnlyList<TeamSummary>> TeamsForScreenAsync(CancellationToken ct = default) => (await ReadAsync(BusReadModel.TeamsOverview, ct)).Teams;

    /// <summary>Every team's uid and key for a screen (a call that names a team by its uid, an identifier that starts with its key): read without the gate.</summary>
    public Task<IReadOnlyList<TeamKeyRow>> TeamKeysForScreenAsync(CancellationToken ct = default) => ReadRowsAsync(store => store.TeamKeys(), ct);

    /// <summary>Whether the Kill Switch holds the teams, for a screen (app.overview, polled): read without the gate.</summary>
    public Task<bool> KillHeldForScreenAsync(CancellationToken ct = default) => ReadRowsAsync(store => store.KillHeld(), ct);

    /// <summary>The same members for a screen (the cloud dashboard's summary): read without the gate.</summary>
    public Task<IReadOnlySet<long>> ScriptMemberIdsForScreenAsync(CancellationToken ct = default) => ReadRowsAsync(store => store.ScriptMemberIds(), ct);

    /// <summary>The run slots for a screen (app.overview): read without the gate.</summary>
    public Task<RunSlots> RunSlotsForScreenAsync(CancellationToken ct = default) => ReadAsync(_model.RunSlots, ct);

    /// <summary>A team's member cards for a screen (teams.agents, polled every second): read without the gate.</summary>
    public Task<IReadOnlyList<AgentCard>> AgentCardsForScreenAsync(long teamId, CancellationToken ct = default) =>
        ReadAsync((store, view) => _model.CardsOf(store, view, teamId, store.Queue(), store.Pending(started: false), store.HeldTeams()), ct, tidyLease: true);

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
            return store.Teams().Select(t => new MonitorTeam(t.Id, t.Name, _model.CardsOf(store, view, t.Id, queue, unstarted, held), store.LatestReports(t.Name))).ToArray();
        }, ct, tidyLease: true);

    /// <summary>
    /// The members a timed usage or rate limit holds now, for a screen (app.overview, polled): read without the gate.
    /// <paramref name="agentIdOf"/> maps a member's cli to its built-in agent id (it reads no bus state).
    /// </summary>
    public Task<IReadOnlyList<LimitWait>> LimitWaitsForScreenAsync(Func<string?, string> agentIdOf, int maxAutomaticResumes, CancellationToken ct = default) =>
        ReadRowsAsync<IReadOnlyList<LimitWait>>(store =>
        {
            var members = store.MemberRows();
            var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in members)
                map[$"{m.Team}/{m.Name}"] = UsageLimitPolicy.AgentKey(agentIdOf(m.Cli), string.IsNullOrWhiteSpace(m.Credential) ? "default" : m.Credential.Trim());
            Func<string, string?> keys = q => map.GetValueOrDefault(q);
            var holds = UsageHolds.Read(store, store.Clock.GetUtcNow(), keys).Where(h => h.Active && h.Until is not null && !h.ActionRequired
                && (h.ResetKnown || h.Step + 1 < maxAutomaticResumes)).ToList();
            var list = new List<LimitWait>();
            if (holds.Count == 0) return list;
            foreach (var m in members)
            {
                var q = $"{m.Team}/{m.Name}";
                var mine = holds.Where(h => h.Holds(q, keys(q))).OrderByDescending(h => h.Until).FirstOrDefault();
                if (mine is not null) list.Add(new LimitWait(m.TeamId, m.Team, m.Name, mine.Until!.Value, mine.ResetKnown, mine.Agent, mine.Kind, mine.Deliverable));
            }
            return list;
        }, ct);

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

    /// <summary>A team's open questions for a screen (bus.decisions, the board, the cloud dashboard's summary): read without the gate.</summary>
    public Task<IReadOnlyList<Message>> OpenDecisionsForScreenAsync(string team, CancellationToken ct = default) =>
        ReadRowsAsync(store => store.OpenDecisions(team), ct);

    /// <summary>The bell's kept dismissals (alerts.dismissed and the overview): read without the gate.</summary>
    public Task<IReadOnlyList<AlertDismissal>> AlertDismissalsForScreenAsync(CancellationToken ct = default) =>
        ReadRowsAsync(store => store.AlertDismissals(), ct);

    /// <summary>A team's old questions for a screen (bus.oldDecisions): read without the gate.</summary>
    public Task<IReadOnlyList<OldDecision>> OldDecisionsForScreenAsync(string team, CancellationToken ct = default) =>
        ReadRowsAsync(store => store.OldDecisions(team), ct);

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
    /// A team's deliverables for a screen (bus.deliverables: the team's Deliverables, the Monitor, the expiry notes; the
    /// backlog's item; the cloud dashboard's summary): the same list, read without the gate.
    /// </summary>
    public Task<IReadOnlyList<DeliverableSummary>> DeliverablesForScreenAsync(string team, int limit = 30, CancellationToken ct = default, bool time = true, bool retros = true) =>
        ReadAsync((store, view) =>
        {
            var now = store.Clock.GetUtcNow();
            return _model.DeliverablesOf(store, view.Runs, r => view.ActivityOf(r, now), team, limit, now, time, retros);
        }, ct);

    /// <summary>
    /// The keys of these deliverables (each with the team it is shown for and its first time), as stats.workSeries' rows give them, by
    /// id; no entry for one no other computer can have. For the cloud dashboard's summary: one read however many there are, without the gate.
    /// </summary>
    public Task<IReadOnlyDictionary<long, string>> DeliverableKeysForScreenAsync(IReadOnlyCollection<(long Id, long TeamId, DateTimeOffset First)> deliverables, CancellationToken ct = default) =>
        ReadRowsAsync<IReadOnlyDictionary<long, string>>(store =>
        {
            var found = new Dictionary<long, string>();
            if (deliverables.Count == 0) return found;
            var uids = store.TeamKeys().Where(t => t.Uid.Length > 0).ToDictionary(t => t.TeamId, t => Guid.Parse(t.Uid));
            var keys = new DeliverableKeys(uids, store.DeliverableNumbers([.. deliverables.Select(d => d.Id)]));
            foreach (var d in deliverables)
                if (keys.SharedOf(d.Id, d.TeamId, d.First) is { } key) found[d.Id] = key;
            return found;
        }, ct);

    /// <summary>The same warnings for a screen (bus.decisions, polled by a team's page): read without the gate.</summary>
    public Task<IReadOnlyDictionary<long, DeliverableExpiryWarning>> ExpiryWarningsForScreenAsync(string team, CancellationToken ct = default) =>
        ReadAsync((store, view) => BusReadModel.ExpiryWarnings(store, view.Runs, team), ct);

    /// <summary>
    /// deliverables.list: every team's deliverables (or <paramref name="teamId"/>'s), filtered by <paramref name="q"/> and
    /// <paramref name="state"/>, newest activity first: the newest <paramref name="limit"/> and every open one however old.
    /// </summary>
    public Task<DeliverablesPage> DeliverablesPageAsync(long? teamId, string? q, string? state, int limit = DefaultPageLimit, CancellationToken ct = default) =>
        DeliverablesPageAsync(teamId, q, state, limit, include: null, ct);

    /// <summary>
    /// The page, with or without the Managers' retrospectives (<paramref name="retros"/>; the other overloads include them).
    /// <paramref name="zone"/>: whose local day counts["completedToday"] counts (null: this computer's zone).
    /// </summary>
    public Task<DeliverablesPage> DeliverablesPageAsync(long? teamId, string? q, string? state, int limit, Func<long, bool>? include, bool retros, CancellationToken ct,
        TimeZoneInfo? zone = null) =>
        ReadAsync((store, view) => _page.ReadPage(store, view, teamId, q, state, Math.Clamp(limit, 1, MaxPageLimit), only: null, include, retros, zone), ct);

    /// <summary>
    /// As above, keeping only the deliverables <paramref name="include"/> says yes to (the goal filter), before the counts:
    /// the chips count what the filter keeps, as with a team.
    /// </summary>
    public Task<DeliverablesPage> DeliverablesPageAsync(long? teamId, string? q, string? state, int limit, Func<long, bool>? include, CancellationToken ct)
    {
        StateFilterMatches(state, DeliverableStatuses.Running); // a bad filter is refused before anything is read
        return ReadAsync((store, view) => _page.ReadPage(store, view, teamId, q, state, Math.Clamp(limit, 1, MaxPageLimit), only: null, include), ct);
    }

    /// <summary>deliverables.get's row: one deliverable as deliverables.list shows it, with its item's spec; null when there is no such deliverable of a team.</summary>
    public Task<DeliverableRow?> DeliverableRowAsync(long deliverable, CancellationToken ct = default) =>
        ReadAsync((store, view) => _page.ReadPage(store, view, null, null, null, 1, only: deliverable, include: null).Rows.FirstOrDefault(), ct);

    /// <summary>
    /// The holders and the queue, for the screens (app.overview's "Heavy work" line). The lease lives in memory: this
    /// is the engine's view of it, taken as a screen's read takes it, and no statement runs.
    /// </summary>
    public async Task<LeaseSnapshot> LeaseSnapshotAsync(CancellationToken ct = default)
    {
        var view = await ViewAsync(tidyLease: true, ct);
        return LeaseReads.LeaseSnapshot(view.HeavyAtOnce, view.LeaseHolders, view.LeaseQueue);
    }
}
