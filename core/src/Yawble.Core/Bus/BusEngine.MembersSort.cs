namespace Yawble.Core.Bus;

/// <summary>The member list's table sort kept on this computer (<see cref="BusStore.MembersSort"/>).</summary>
public sealed partial class BusEngine
{
    /// <summary>The kept sort; null when none is kept (the members in the order given).</summary>
    public Task<MembersTableSort?> MembersSortAsync(CancellationToken ct = default) => WithGate(() => _store.MembersSort(), ct);

    /// <summary>
    /// Keeps the sort, or forgets it with null (refused unless the key and direction are exactly ones the table knows).
    /// Returns what is kept now.
    /// </summary>
    public Task<MembersTableSort?> SetMembersSortAsync(MembersTableSort? sort, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (sort is not null && !BusStore.IsMembersSort(sort))
                throw new BusRefusal("bad_sort",
                    $"the members sort is a key ({string.Join(", ", BusStore.MembersSortKeys)}) and a dir ({string.Join(", ", BusStore.MembersSortDirs)})");
            _store.SetMembersSort(sort);
            return _store.MembersSort();
        }, ct);
}
