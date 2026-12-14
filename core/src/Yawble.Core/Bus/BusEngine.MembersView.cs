namespace Yawble.Core.Bus;

/// <summary>The member list's view kept on this computer (<see cref="BusStore.MembersView"/>).</summary>
public sealed partial class BusEngine
{
    /// <summary>The kept view: tiles or details; tiles when none is kept.</summary>
    public Task<string> MembersViewAsync(CancellationToken ct = default) => WithGate(() => _store.MembersView(), ct);

    /// <summary>Keeps the view (refused unless it is exactly tiles or details). Returns what is kept now.</summary>
    public Task<string> SetMembersViewAsync(string view, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (!BusStore.MembersViews.Contains(view))
                throw new BusRefusal("bad_view", $"the member list's view is one of: {string.Join(", ", BusStore.MembersViews)}");
            _store.SetMembersView(view);
            return _store.MembersView();
        }, ct);
}
