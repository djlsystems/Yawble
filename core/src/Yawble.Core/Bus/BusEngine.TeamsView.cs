namespace Yawble.Core.Bus;

/// <summary>The Teams page's view kept on this computer (<see cref="BusStore.TeamsView"/>).</summary>
public sealed partial class BusEngine
{
    /// <summary>The kept view: tiles or details; tiles when none is kept.</summary>
    public Task<string> TeamsViewAsync(CancellationToken ct = default) => WithGate(() => _store.TeamsView(), ct);

    /// <summary>Keeps the view (refused unless it is exactly tiles or details). Returns what is kept now.</summary>
    public Task<string> SetTeamsViewAsync(string view, CancellationToken ct = default) =>
        WithGate(() =>
        {
            if (!BusStore.TeamsViews.Contains(view))
                throw new BusRefusal("bad_view", $"the Teams page's view is one of: {string.Join(", ", BusStore.TeamsViews)}");
            _store.SetTeamsView(view);
            return _store.TeamsView();
        }, ct);
}
