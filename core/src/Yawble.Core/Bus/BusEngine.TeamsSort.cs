namespace Yawble.Core.Bus;

/// <summary>The Teams page's table sort kept on this computer (<see cref="BusStore.TeamsSort"/>).</summary>
public sealed partial class BusEngine
{
    /// <summary>The kept sort; null when none is kept (the teams in the order given).</summary>
    public Task<TeamsTableSort?> TeamsSortAsync(CancellationToken ct = default) => WithGate(() => _store.TeamsSort(), ct);

    /// <summary>
    /// Keeps the sort, or forgets it with null (refused unless the key and direction are exactly ones the table knows).
    /// Returns what is kept now.
    /// </summary>
    public Task<TeamsTableSort?> SetTeamsSortAsync(TeamsTableSort? sort, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (sort is not null && !BusStore.IsTeamsSort(sort))
                throw new BusRefusal("bad_sort",
                    $"the Teams sort is a key ({string.Join(", ", BusStore.TeamsSortKeys)}) and a dir ({string.Join(", ", BusStore.TeamsSortDirs)})");
            _store.SetTeamsSort(sort);
            return _store.TeamsSort();
        }, ct);
}
