namespace Yawble.Core.Bus;

/// <summary>The screens' reads by their names on the engine: each one is <see cref="Screens"/>' read of the same name.</summary>
public sealed partial class BusEngine
{
    public Task<TeamsOverview> TeamsOverviewAsync(CancellationToken ct = default) => Screens.TeamsOverviewAsync(ct);

    public Task<IReadOnlyList<TeamSummary>> TeamsForScreenAsync(CancellationToken ct = default) => Screens.TeamsForScreenAsync(ct);

    public Task<bool> KillHeldForScreenAsync(CancellationToken ct = default) => Screens.KillHeldForScreenAsync(ct);

    public Task<IReadOnlyList<TeamKeyRow>> TeamKeysForScreenAsync(CancellationToken ct = default) => Screens.TeamKeysForScreenAsync(ct);

    public Task<IReadOnlySet<long>> ScriptMemberIdsForScreenAsync(CancellationToken ct = default) => Screens.ScriptMemberIdsForScreenAsync(ct);

    public Task<RunSlots> RunSlotsForScreenAsync(CancellationToken ct = default) => Screens.RunSlotsForScreenAsync(ct);

    public Task<IReadOnlyList<AgentCard>> AgentCardsForScreenAsync(long teamId, CancellationToken ct = default) => Screens.AgentCardsForScreenAsync(teamId, ct);

    public Task<IReadOnlyList<MonitorTeam>> MonitorSnapshotAsync(CancellationToken ct = default) => Screens.MonitorSnapshotAsync(ct);

    public Task<IReadOnlyList<MemberRow>> AllMemberRowsForScreenAsync(CancellationToken ct = default) => Screens.AllMemberRowsForScreenAsync(ct);

    public Task<IReadOnlyList<Message>> MessagesFromAsync(long after, int limit, CancellationToken ct = default) => Screens.MessagesFromAsync(after, limit, ct);

    public Task<(long End, IReadOnlyList<Message> Messages)> MessagesPageAsync(long after, int limit, CancellationToken ct = default) =>
        Screens.MessagesPageAsync(after, limit, ct);

    public Task<IReadOnlyDictionary<string, Message>> LatestReportsAsync(string team, CancellationToken ct = default) => Screens.LatestReportsAsync(team, ct);

    public Task<IReadOnlyList<Message>> OpenDecisionsForScreenAsync(string team, CancellationToken ct = default) => Screens.OpenDecisionsForScreenAsync(team, ct);

    public Task<IReadOnlyList<OldDecision>> OldDecisionsForScreenAsync(string team, CancellationToken ct = default) => Screens.OldDecisionsForScreenAsync(team, ct);

    public Task<IReadOnlyList<Message>> RecentTeamMessagesAsync(string team, int limit, CancellationToken ct = default) =>
        Screens.RecentTeamMessagesAsync(team, limit, ct);

    public Task<IReadOnlyList<Message>> DeliverableThreadAsync(long correlation, CancellationToken ct = default) => Screens.DeliverableThreadAsync(correlation, ct);

    public Task<IReadOnlyList<LiveRunActivity>> LiveActivityAsync(CancellationToken ct = default) => Screens.LiveActivityAsync(ct);

    public Task<IReadOnlyList<DeliverableSummary>> DeliverablesForScreenAsync(string team, int limit = 30, CancellationToken ct = default, bool time = true, bool retros = true) =>
        Screens.DeliverablesForScreenAsync(team, limit, ct, time, retros);

    public Task<IReadOnlyDictionary<long, string>> DeliverableKeysForScreenAsync(IReadOnlyCollection<(long Id, long TeamId, DateTimeOffset First)> deliverables, CancellationToken ct = default) =>
        Screens.DeliverableKeysForScreenAsync(deliverables, ct);

    public Task<IReadOnlyDictionary<long, DeliverableExpiryWarning>> ExpiryWarningsForScreenAsync(string team, CancellationToken ct = default) =>
        Screens.ExpiryWarningsForScreenAsync(team, ct);

    public Task<DeliverablesPage> DeliverablesPageAsync(long? teamId, string? q, string? state, int limit = BusScreens.DefaultPageLimit, CancellationToken ct = default) =>
        Screens.DeliverablesPageAsync(teamId, q, state, limit, ct);

    public Task<DeliverablesPage> DeliverablesPageAsync(long? teamId, string? q, string? state, int limit, Func<long, bool>? include, CancellationToken ct) =>
        Screens.DeliverablesPageAsync(teamId, q, state, limit, include, ct);

    public Task<DeliverablesPage> DeliverablesPageAsync(long? teamId, string? q, string? state, int limit, Func<long, bool>? include, bool retros, CancellationToken ct,
        TimeZoneInfo? zone = null) =>
        Screens.DeliverablesPageAsync(teamId, q, state, limit, include, retros, ct, zone);

    public Task<WorkSeriesPage> WorkSeriesAsync(long? teamId, string? q, string? state, Func<long, bool>? include, bool retros,
        DateTimeOffset from, DateTimeOffset to, string? bucket, TimeZoneInfo zone, CancellationToken ct, Stats.WorkSeriesAsk? ask = null) =>
        Screens.WorkSeriesAsync(teamId, q, state, include, retros, from, to, bucket, zone, ct, ask);

    public Task<DeliverableRow?> DeliverableRowAsync(long deliverable, CancellationToken ct = default) => Screens.DeliverableRowAsync(deliverable, ct);

    public Task<LeaseSnapshot> LeaseSnapshotAsync(CancellationToken ct = default) => Screens.LeaseSnapshotAsync(ct);
}
