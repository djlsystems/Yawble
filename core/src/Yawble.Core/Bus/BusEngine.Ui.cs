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

    /// <summary>How many of the team's host task runs (programs run on this computer for it) are running now: activity even when no agent runs.</summary>
    public int HostRunning { get; init; }

    /// <summary>How many of the team's host task runs are queued (allowed, waiting for the run ahead).</summary>
    public int HostQueued { get; init; }

    /// <summary>The team's uid: what a call names it by (the integer <see cref="Id"/> stays inside the database). Null for a team without one.</summary>
    public string? Uid { get; init; }

    /// <summary>The team's key (ENG), which its rows' identifiers start with; null for a team without one.</summary>
    public string? Key { get; init; }
}

/// <summary>
/// The host task run a member waits on: one it asked for that is running or queued while the member itself does not run.
/// <paramref name="StartedAt"/>: ISO 8601 UTC (a queued run: when it was queued). <paramref name="State"/>: running or queued.
/// </summary>
public sealed record HostRunWait(long RunId, string Task, string StartedAt, string State)
{
    /// <summary>The member a run was asked by, as the run records it ("Team/Member"), and the first such run going (running before queued).</summary>
    internal static HostRunWait? Of(IReadOnlyList<HostRunNow> runs, string qualified) =>
        runs.FirstOrDefault(r => string.Equals(r.RequestedBy, qualified, StringComparison.OrdinalIgnoreCase)) is { } r
            ? new HostRunWait(r.RunId, r.Task, Utc(r.StartedAt), r.State)
            : null;

    /// <summary>"waiting on host run 59 (test-ref, 6m)" as of <paramref name="now"/>.</summary>
    public string Line(DateTimeOffset now) =>
        Tasks.HostTaskRunText.WaitingLine(RunId, Task, Tasks.HostTaskRunText.ParseTime(StartedAt) is { } s ? now - s : TimeSpan.Zero);

    private static string Utc(string at) =>
        Tasks.HostTaskRunText.ParseTime(at) is { } t ? t.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture) : at;
}

/// <summary>The team list and each team's open questions (needs_decision messages the person has not answered), by team name.</summary>
public sealed record TeamsOverview(IReadOnlyList<TeamSummary> Teams, IReadOnlyDictionary<string, IReadOnlyList<Message>> OpenDecisions);

/// <summary>The header: global running / limit, and how many wait for a slot across all teams. <paramref name="Scripts"/>:
/// how many of <paramref name="Running"/> are a script's run (one a tell started holds a slot as an agent's run does);
/// the rest are agents.</summary>
public sealed record RunSlots(int Running, int Limit, int Queued, int Scripts = 0)
{
    /// <summary>The queued runs wait for memory, not for a slot: the live runs' memory has reached the budget. Null: waiting for a slot as usual.</summary>
    public Scheduling.MemoryWait? MemoryWait { get; init; }

    /// <summary>The queued runs are held by the kernel memory watchdog. Null: not held.</summary>
    public Ops.KernelMemoryHold? KernelMemoryHold { get; init; }

    /// <summary>"N run(s) queued for a slot.", over the memory budget "N run(s) queued, waiting for memory (X GB of Y GB in use).",
    /// and under the kernel memory hold "N run(s) queued, held: the kernel paged pool is ...".</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string QueuedText =>
        Queued > 0 && (KernelMemoryHold?.Text ?? MemoryWait?.Text) is { } why ? $"{Queued} run(s) queued, {why}." : $"{Queued} run(s) queued for a slot.";
}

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

    /// <summary>
    /// A host task run this member asked for that is running or queued while the member does not run; null otherwise. The
    /// card says "waiting on host run 59 (test-ref, 6m)" instead of idle.
    /// </summary>
    public HostRunWait? WaitingOnHostRun { get; init; }

    /// <summary>While queued: the queue waits for memory, not for a slot (null: waiting for a slot as usual).</summary>
    public Scheduling.MemoryWait? MemoryWait { get; init; }

    /// <summary>While queued: the kernel memory watchdog holds every start (null: not held).</summary>
    public Ops.KernelMemoryHold? KernelMemoryHold { get; init; }

    /// <summary>The distinct deliverables of a run's items, in the order they first appear (items are oldest first).</summary>
    internal static IReadOnlyList<long> DeliverablesOf(IReadOnlyList<Message>? items) =>
        items is null ? [] : [.. items.Select(i => i.CorrelationId).Distinct()];

    /// <summary>The last run ended because the person (or the app on their behalf) stopped it: not a failure to flag.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LastRunStopped => LastRunState == "failed" && LastRunFailureClass == FailureClasses.Stopped;

    /// <summary>
    /// The last run ended on a rate or usage limit (failure class "rate"): the member is paused, not failed. Its work waits
    /// and resumes by itself at <see cref="LimitResumesAt"/>; the run's row keeps the real end reason.
    /// </summary>
    public bool PausedForLimit => LastRunState == "failed" && LastRunFailureClass == FailureClasses.Rate;

    /// <summary>When the paused member's wait ends, as an instant in UTC ("O" format); null when the limit has no time (it waits on a person).</summary>
    public string? LimitResumesAt { get; init; }

    /// <summary>Whether the provider stated the reset (true) or the app chose the wait because none was stated (false); null when not paused.</summary>
    public bool? LimitResetKnown { get; init; }

    /// <summary>The last run failed in a way that wants the person's eye (any failure but a stop or a limit pause).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool LastRunFailed => LastRunState == "failed" && !LastRunStopped && !PausedForLimit;
}

/// <summary>
/// The UI's operations on the bus. Every change goes through the same gate as the pump; the reads the screens poll run
/// beside it (<see cref="BusScreens"/>).
/// </summary>
public sealed partial class BusEngine
{
    public async Task<long> CreateTeamAsync(string name, string managerName, string managerCli, string? repoPath, CancellationToken ct = default)
    {
        var id = await CreateTeamRowAsync(name, managerName, managerCli, repoPath, ct);
        await RecordRepoAtCreationAsync(id, name, repoPath, ct);
        return id;
    }

    /// <summary>
    /// The folder name a new team of this name gets, chosen before anything is made on disk, so its clones, their
    /// "already there" checks, its stored folder and the clean-up of a team not made whole all use the same name. It is
    /// named after the team's key (<paramref name="key"/> when it is a valid key, else the suggestion for the name), with
    /// a digit added when a team or a folder on disk already has it, or for a Windows device name (<see cref="Teams.TeamFolderNames.Pick"/>).
    /// Nothing is saved.
    /// </summary>
    public Task<string> PickNewTeamFolderAsync(string name, string? key = null, CancellationToken ct = default) =>
        WithGate(() =>
        {
            var typed = string.IsNullOrWhiteSpace(key) ? null : Teams.TeamKeys.Normalize(key, out _);
            return PickFolder(typed ?? Teams.TeamKeys.Suggest(name.Trim(), _store.KeyTaken));
        }, ct);

    /// <summary>A free folder name for this key: no team has it and nothing is on disk by it. Call under the gate.</summary>
    private string PickFolder(string teamKey) =>
        Teams.TeamFolderNames.Pick(teamKey, f => _store.FolderTaken(f) || Repos?.FolderOnDisk(f) == true);

    /// <summary>The team's row, its Manager and its picked folder, in one transaction (the first part of <see cref="CreateTeamAsync(string, string, string, string?, CancellationToken)"/>).</summary>
    /// <param name="key">The team's key as typed (checked: the rule, no team holding it, the org's reservation); null:
    /// the suggestion for the name, saved unconfirmed.</param>
    /// <param name="folder">The team's folder name as chosen before anything was made (<see cref="PickNewTeamFolderAsync"/>),
    /// its clone perhaps already in it; null: picked here.</param>
    private async Task<long> CreateTeamRowAsync(string name, string managerName, string managerCli, string? repoPath, CancellationToken ct, string? key = null, string? folder = null)
    {
        MemberRow? manager = null;
        name = TeamNames.Normalize(name);
        var uid = Teams.TeamKeys.NewUid(_store.Clock.GetUtcNow());
        (string Key, bool Confirmed)? given = string.IsNullOrWhiteSpace(key) ? null : await CheckNewTeamKeyAsync(key, uid, ct, name.Trim());
        var id = await WithGate(() => _store.InTransaction(() =>
        {
            if (string.IsNullOrWhiteSpace(name) || name.Contains('/')) throw new BusRefusal("bad_name", "a team name is non-empty and has no '/'");
            if (_store.Teams().Any(t => TeamNames.Same(t.Name, name)))
                throw new BusRefusal("exists", $"there is already a team named '{name.Trim()}'");
            RefuseBranchPartTaken(name, null);
            if (given is { } g) RefuseKeyHeldByAnother(g.Key, null);
            // The team's folder is named after its key, never after its name: a digit is added when a team or a folder on
            // disk already has it.
            var teamKey = given?.Key ?? Teams.TeamKeys.Suggest(name.Trim(), _store.KeyTaken);
            // A folder chosen up front is kept (its clone is already on disk by it); only another team taking it since refuses.
            if (folder is not null && _store.FolderTaken(folder))
                throw new BusRefusal("exists", $"another team was just given the folder {folder}; try again");
            var teamFolder = folder ?? PickFolder(teamKey);
            var team = _store.CreateTeam(name.Trim(), teamKey, given?.Confirmed ?? false, uid, teamFolder);
            Teams.TeamRepos.KeepBranchPart(name.Trim(), null);
            var m = AddMember(team, managerName, MemberRole.Manager, CheckHireCli(managerCli));
            _store.SetTeamRepo(team, string.IsNullOrWhiteSpace(repoPath) ? null : repoPath.Trim());
            manager = _store.MemberRows(memberId: m.Id).Single();
            return team;
        }), ct);
        WriteTeamMarker(name.Trim(), uid);
        LogFirstAgent(manager!, Agents.Profiles.AgentChangeLog.HowTeamCreate);
        return id;
    }

    /// <summary>A new team's folder is made with its marker (team.json, the uid) in it. A failure is logged: the folder is
    /// made again at the team's first run, without the marker.</summary>
    private void WriteTeamMarker(string team, Guid uid)
    {
        if (Repos is not { } repos) return;
        try { Teams.TeamFolderNames.WriteMarker(repos.TeamRoot(team), uid); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log($"team {team}: its folder's {Teams.TeamFolderNames.MarkerFile} was not written: {e.Message}");
        }
    }

    /// <summary>
    /// A team given a folder (picked, or cloned from an address) knows its main repository from now on, not only after
    /// its first run. Outside the bus gate (git runs); a failure leaves it to the first run, as before.
    /// </summary>
    private async Task RecordRepoAtCreationAsync(long teamId, string name, string? repoPath, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(repoPath) && Repos is { } repos) await repos.RecordAtCreationAsync(teamId, name.Trim(), ct);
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
            var m = AddMember(teamId, id, MemberRole.Member, CheckHireCli(cli), Teams.MemberNameList.GivenNameOf(name));
            return _store.MemberRows(memberId: m.Id).Single();
        }), ct);

    /// <summary>Removes an agent. Refused for the Manager and while it runs; its queued work is dropped with it.</summary>
    public async Task<MemberHandOver> RemoveMemberAsync(long memberId, CancellationToken ct = default, string? handOverTo = null)
    {
        var handOver = await MemberHandOverAsync(memberId, ct);
        var row = await WithGate(() => _store.MemberRows(memberId: memberId).Single(), ct);
        if (handOverTo is not null && !handOver.CanTakeOver.Contains(handOverTo, StringComparer.OrdinalIgnoreCase))
            throw new BusRefusal("no_such_member", $"{handOverTo} is not another member of team {row.Team}");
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
        // Its work is handed over (cards to the member named, or to the Manager's attention; its verdicts stay on their cards), and logged.
        await WithGate(() => HandOverWork(row, handOver, handOverTo), ct);
        LogRemoval(row, handOver, handOverTo);
        return handOver;
    }

    public async Task<MemberRow> UpdateMemberAsync(long memberId, string cli, string instructions, string model, string credential, CancellationToken ct = default, bool removeConflictingGrants = false)
    {
        var before = _store.MemberRows(memberId: memberId).SingleOrDefault();
        var after = await UpdateMemberCoreAsync(memberId, cli, instructions, model, credential, removeConflictingGrants, ct);
        // The change log: one agent_changes row when the agent or model changed (written after the transaction, never inside it).
        if (before is not null && AgentChanges is { } changes)
        {
            var kind = before.Role == "manager" ? Agents.Profiles.AgentChangeLog.KindManagerAgent : Agents.Profiles.AgentChangeLog.KindMemberAgent;
            var subject = before.Role == "manager" ? Agents.Profiles.AgentChangeLog.ManagerSubject(before.Team) : Agents.Profiles.AgentChangeLog.MemberSubject(before.Team, before.Name);
            var how = HowNow();
            changes.RecordSubjectChange(kind, subject, new Agents.Profiles.AgentSetting(before.Cli, before.Model), new Agents.Profiles.AgentSetting(after.Cli, after.Model), how);
        }
        // The agent or model changed: the team's open deliverables nobody works wake in place (no new deliverable needed).
        if (before is not null && (!string.Equals(before.Cli, after.Cli, StringComparison.Ordinal) || !string.Equals(before.Model, after.Model, StringComparison.Ordinal)))
        {
            await WakeStoppedDeliverablesAsync(after.Team, ChangeText(after.Name, new Agents.Profiles.AgentSetting(before.Cli, before.Model),
                new Agents.Profiles.AgentSetting(after.Cli, after.Model)), ct);
        }
        return after;
    }

    /// <summary>Where member and Manager agent or model changes are logged (set by the app; null when nothing looks).</summary>
    public Agents.Profiles.AgentChangeLog? AgentChanges { get; set; }

    private Task<MemberRow> UpdateMemberCoreAsync(long memberId, string cli, string instructions, string model, string credential, bool removeConflictingGrants, CancellationToken ct) =>
        WithGate(() =>
        {
            var row = _store.MemberRows(memberId: memberId).SingleOrDefault()
                ?? throw new BusRefusal("no_such_member", $"there is no member {memberId}");
            // A member moved onto Yawble Agent is hired onto it: refused while it cannot run; one already on it keeps it.
            cli = OnYawbleAgent(row.Cli) ? CheckCli(cli) : CheckHireCli(cli);
            credential = CheckedCredential(cli, credential);
            // A different CLI is checked the way a launch is. The same CLI (instructions or model only) is saved as it is.
            if (AgentResolver is AgentProfileStore profiles
                && !string.Equals(profiles.Canonical(row.Cli), cli, StringComparison.Ordinal))
            {
                try { profiles.GuardMemberCli(memberId, cli, removeConflictingGrants); }
                catch (CliSwitchRefusal e) { throw new BusRefusal("cli_guardrail", e.Message); }
            }
            return _store.InTransaction(() =>
            {
                if (_store.MemberRows(memberId: memberId).SingleOrDefault() is null)
                    throw new BusRefusal("no_such_member", $"there is no member {memberId}");
                _store.UpdateMember(memberId, cli, instructions ?? "", (model ?? "").Trim(), credential);
                return _store.MemberRows(memberId: memberId).Single();
            });
        }, ct);

    /// <summary>The credential mode for <paramref name="cli"/>, or a refusal naming the modes that CLI accepts.</summary>
    private string CheckedCredential(string cli, string credential)
    {
        credential = string.IsNullOrWhiteSpace(credential) ? "default" : credential;
        var allowed = AgentResolver.Resolve(cli).Cli.Id() switch
        {
            "claude" => new[] { "default", "subscription", "apiKey" },
            "grok" => new[] { "default", "login", "apiKey" },
            _ => new[] { "default" }, // the CLI's own sign-in on this computer, nothing else
        };
        if (!allowed.Contains(credential))
            throw new BusRefusal("bad_credential", $"'{credential}' is not a credential mode for {cli} (one of: {string.Join(", ", allowed)})");
        return credential;
    }

    /// <summary>The team list, under the gate: what the tools, the Concierge and every change look a team up in.</summary>
    public async Task<IReadOnlyList<TeamSummary>> TeamsAsync(CancellationToken ct = default) =>
        (await WithGate(() => BusReadModel.TeamsOverview(_store, BuildView()), ct)).Teams;

    /// <summary>The longest each agent run active now lasts from its start, waits included, by run id (under the gate; a run without a time is left out).</summary>
    /// <remarks>With each, how long it has gone (elapsed time: a clock change does not count); null while it is still being prepared.</remarks>
    internal Task<IReadOnlyDictionary<long, (TimeSpan Bound, TimeSpan? Gone)>> ActiveRunBoundsAsync(CancellationToken ct = default) =>
        WithGate<IReadOnlyDictionary<long, (TimeSpan Bound, TimeSpan? Gone)>>(() => _active.Values.Where(a => a.Context.RunTime is not null)
            .ToDictionary(a => a.Context.RunId, a => (a.Context.RunTime!.Bound, a.Context.RunTime.Elapsed)), ct);

    /// <summary>The host task runs running or queued now (every team's, or one team's), under the gate: the status tools' host runs.</summary>
    /// <summary>The bus's time now (its store's clock: a test's fixed clock).</summary>
    public DateTimeOffset UtcNow => _store.Clock.GetUtcNow();

    public Task<IReadOnlyList<HostRunNow>> HostRunsNowAsync(long? teamId = null, CancellationToken ct = default) =>
        WithGate<IReadOnlyList<HostRunNow>>(() => [.. _store.HostRunsNow().Where(r => teamId is null || r.TeamId == teamId)], ct);

    /// <summary>The team's host runs as status lines ("run 59 test-ref (commit=1a2b3c4) running 6m, …"), running first; empty when none.</summary>
    /// <param name="teamKeys">Each team's key by its id: a run is then named as the wire names it ("ENG-T197"); null or no key shows the bare number.</param>
    public static IReadOnlyList<string> HostRunLines(IEnumerable<HostRunNow> runs, DateTimeOffset now, IReadOnlyDictionary<long, string>? teamKeys = null)
    {
        var all = runs.ToList();
        return [.. all.Select(r =>
        {
            Func<long, string> show = id => teamKeys is not null && teamKeys.TryGetValue(r.TeamId, out var key) && key.Length > 0
                ? Teams.Ident.Format(key, Teams.IdentKind.HostTaskRun, id)
                : id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var covered = all.Where(c => c.CoveredByRunId == r.RunId && c.RequestedBy is not null).Select(c => c.RequestedBy!).ToList();
            return Tasks.HostTaskRunText.ActivityLine(new Tasks.RunningTaskRun(r.RunId, r.Task, r.TeamId, null, r.StartedAt, null)
            {
                State = r.State, Values = r.Values, RequestedBy = r.RequestedBy, Deliverable = r.Deliverable, WaitsFor = r.WaitsFor,
                CoveredByRunId = r.CoveredByRunId, CoveredRelation = r.CoveredRelation, CoveredCommit = r.CoveredCommit, CoveringCommit = r.CoveringCommit,
            }, now, show, covered);
        })];
    }

    /// <summary><see cref="HostRunLines"/> with the teams' keys read, so each run is named as the wire names it.</summary>
    public async Task<IReadOnlyList<string>> HostRunLinesAsync(IEnumerable<HostRunNow> runs, CancellationToken ct = default) =>
        HostRunLines(runs, UtcNow, (await TeamKeysForScreenAsync(ct)).Where(k => k.Key.Length > 0).ToDictionary(k => k.TeamId, k => k.Key));

    /// <summary>The members that are a script's, every team's: counted as scripts, never as agents.</summary>
    public Task<IReadOnlySet<long>> ScriptMemberIdsAsync(CancellationToken ct = default) => WithGate(() => _store.ScriptMemberIds(), ct);

    /// <summary>The run slots, under the gate (the tools, the Concierge, the Cloud Link's summary).</summary>
    public Task<RunSlots> RunSlotsAsync(CancellationToken ct = default) => WithGate(() => _reads.RunSlots(_store, BuildView()), ct);

    /// <summary>A team's member cards, under the gate: what the tools, the Concierge and every change look a member up in.</summary>
    public Task<IReadOnlyList<AgentCard>> AgentCardsAsync(long teamId, CancellationToken ct = default) =>
        WithGate(() =>
        {
            _lease.TidyLease(_store.Clock.GetUtcNow());
            return _reads.CardsOf(_store, BuildView(), teamId, _store.Queue(), _store.Pending(started: false), _store.HeldTeams());
        }, ct);

    public Task<MemberRow?> MemberAsync(long memberId, CancellationToken ct = default) =>
        WithGate(() => _store.MemberRows(memberId: memberId).SingleOrDefault(), ct);

    /// <summary>Every member's row, under the gate (policy saves, sandbox layouts, the board's projector).</summary>
    public Task<IReadOnlyList<MemberRow>> AllMemberRowsAsync(CancellationToken ct = default) =>
        WithGate(() => _store.MemberRows(), ct);

    /// <summary>A team's open questions, under the gate: answering one is refused by what this returns.</summary>
    public Task<IReadOnlyList<Message>> OpenDecisionsAsync(string team, CancellationToken ct = default) =>
        WithGate(() => _store.OpenDecisions(team), ct);

    /// <summary>A team's old questions (unanswered, in ended deliverables), under the gate.</summary>
    public Task<IReadOnlyList<OldDecision>> OldDecisionsAsync(string team, CancellationToken ct = default) =>
        WithGate(() => _store.OldDecisions(team), ct);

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

    /// <summary>The active run of a member, if any (the terminal window attaches to it).</summary>
    public Task<long?> ActiveRunOfAsync(long memberId, CancellationToken ct = default) =>
        WithGate(() => _active.Values.FirstOrDefault(a => a.Context.Member.Id == memberId)?.Context.RunId, ct);

    /// <summary>
    /// Why a member's clone may still move: a run of it, or an interactive session that is queued or admitted (it may show no
    /// output yet, so the terminal does not know it; <see cref="HasSession"/> does). Null when neither.
    /// </summary>
    public Task<string?> MemberBusyWhyAsync(long memberId, CancellationToken ct = default) =>
        WithGate(() => _active.Values.FirstOrDefault(a => a.Context.Member.Id == memberId) is { } active ? $"run {active.Context.RunId}"
            : HasSession(memberId) ? "an interactive session is queued or open" : null, ct);

    /// <summary>Whether a member ("team/name", as a message's source) has a run going in this process now.</summary>
    public Task<bool> IsRunningAsync(string qualified, CancellationToken ct = default) =>
        WithGate(() => _active.Values.Any(a => string.Equals(a.Context.Member.Qualified, qualified, StringComparison.OrdinalIgnoreCase)), ct);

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
        ?? throw new BusRefusal("bad_cli", $"'{cli}' is not an agent ({string.Join(", ", AgentResolver.OfferedNames())})");

    /// <summary>
    /// Why Yawble Agent cannot be hired now (this computer not linked to Yawble Cloud, or not signed in there): one sentence, or
    /// null when it can. Set by the app; null: never refused.
    /// </summary>
    public Func<string?>? YawbleAgentNotReady { get; set; }

    /// <summary>
    /// <see cref="CheckCli"/> for an agent being given to a new or changed member: an agent on Yawble Agent (a custom agent
    /// on it too) is refused "unavailable" with <see cref="YawbleAgentNotReady"/>'s sentence.
    /// </summary>
    private string CheckHireCli(string cli)
    {
        var canonical = CheckCli(cli);
        if (YawbleAgentNotReady is { } notReady && OnYawbleAgent(canonical) && notReady() is { } sentence)
            throw new BusRefusal("unavailable", sentence);
        return canonical;
    }

    /// <summary>Whether an agent name (a built-in's id or a custom agent's name) runs Yawble Agent; false for one that no longer resolves.</summary>
    private bool OnYawbleAgent(string? name) => AgentResolver.Canonical(name) is { } c && AgentResolver.Resolve(c).Cli == AgentCli.YawbleAgent;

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
            if (!_store.TeamAllowsHiring(run.Member.TeamId) && _store.MemberRows(run.Member.TeamId).Any(m => m.Role != "manager"))
            {
                const string message = "The person turned off new hiring for this team: give the card to one of your existing members";
                Log($"{run.Member.Qualified} hire refused: {message}");
                throw new BusRefusal("hiring_off", message);
            }
            // An agent that does not run is never hired: not by name, and (below) not from a hire list's row.
            void RefuseAgentThatDoesNotRun(string? agent)
            {
                if (AgentResolver.RunRefusal(agent) is { } notice) throw new BusRefusal("not_offered", notice);
            }
            RefuseAgentThatDoesNotRun(askedCli);
            // An agent that is not offered is not hired by name. A team whose hire list already names it keeps hiring from that row.
            if (!string.IsNullOrWhiteSpace(askedCli) && _store.HireList(run.Member.TeamId).Count == 0 && !AgentResolver.RunsOfferedCli(askedCli))
                throw new BusRefusal("not_offered", AgentClis.NotOfferedWords(AgentResolver.CliIdOf(askedCli)).Notice);
            var (name, cli, instructions, model, hireRole) = _hiring.HireTerms(run.Member.TeamId, asked, askedCli, askedJob, role);
            RefuseAgentThatDoesNotRun(cli);
            // The job word alone gets a first name from the person's list; a full name must have an unused first name.
            var (label, given) = _hiring.HireName(name);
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
            var chosen = CheckHireCli(string.IsNullOrWhiteSpace(cli) ? own : cli.Trim());
            var m = AddMember(run.Member.TeamId, trimmed, MemberRole.Member, chosen, given);
            if (!string.IsNullOrWhiteSpace(instructions) || model.Length > 0) _store.UpdateMember(m.Id, chosen, (instructions ?? "").Trim(), model, "default");
            if (hireRole is not null) _store.SetHireRole(m.Id, hireRole);
            Log($"{run.Member.Qualified} hired {m.Qualified} ({chosen}{(hireRole is null ? "" : ", " + hireRole)})");
            return _store.MemberRows(memberId: m.Id).Single();
        }), ct);

    /// <summary>
    /// What the Manager is offered to hire: every preset that is offered (and every custom agent on one), with whether it can run
    /// on this computer now. An agent that is not offered is left out; <see cref="HiringLookupAsync"/> still has it.
    /// </summary>
    internal async Task<IReadOnlyList<AgentChoice>> HiringAsync(CancellationToken ct) =>
        [.. (await HiringLookupAsync(ct)).Where(c => AgentResolver.RunsOfferedCli(c.Cli))];

    /// <summary>Every agent's readiness, offered or not: what a hire-list row, a saved setting or an existing member is looked up in.</summary>
    internal async Task<IReadOnlyList<AgentChoice>> HiringLookupAsync(CancellationToken ct)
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
