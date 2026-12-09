namespace Yawble.Core.Bus;

/// <summary>
/// The engine's side of the screens' reads (<see cref="BusScreens"/>). Every release of the gate publishes the engine's
/// in-memory state as a view (a few small copies), and tells the screens when the hold changed something they show.
/// A screen's read takes the view under the gate when the gate comes free within
/// <see cref="BusOptions.ScreenGateWait"/>, and the published one behind a longer hold; its statements run on the
/// store's reader, never under the gate. A read whose answer decides a change or a refusal stays under the gate.
/// </summary>
public sealed partial class BusEngine : IBusScreenSource
{
    /// <summary>What is read of the teams, computed from a store and a view: asked here under the gate, and by <see cref="Screens"/> beside it.</summary>
    private readonly BusReadModel _reads;

    /// <summary>The screens' reads: they run beside the gate, on the store's reader.</summary>
    public BusScreens Screens { get; }

    Task<EngineView> IBusScreenSource.ViewAsync(bool tidyLease, CancellationToken ct) => ViewAsync(tidyLease, ct);

    BusStore? IBusScreenSource.Reader() => _store.Reader(Log);

    Task<T> IBusScreenSource.UnderGateAsync<T>(Func<BusStore, T> read, CancellationToken ct, string caller) => WithGate(() => read(_store), ct, caller);

    /// <summary>The engine's state at the last release of the gate. Replaced whole, never changed.</summary>
    private volatile EngineView _view = EngineView.Empty;

    /// <summary>The engine's state now. Under the gate. A few small copies, no statement.</summary>
    private EngineView BuildView()
    {
        var heavy = Math.Max(1, _lease.HeavyAtOnceRead); // the lease's own cached reading; 0 before its first
        if (_active.Count == 0 && _sessions.Count == 0 && _sessionWaiters.Count == 0 && _lease.Holders.Count == 0 && _lease.Queue.Count == 0 && _memoryWait is null && _kernelHold is null)
            return _view is { Idle: true } same && same.HeavyAtOnce == heavy ? same : EngineView.Empty with { HeavyAtOnce = heavy };
        var waits = new Dictionary<long, LeaseWait[]>();
        if (_active.Count > 0)
            foreach (var g in _lease.History.Where(u => _active.ContainsKey(u.RunId)).GroupBy(u => u.RunId))
                waits[g.Key] = [.. g.Select(u => new LeaseWait(u.AskedAt, u.GrantedAt ?? u.EndedAt))];
        return new EngineView(
            [.. LiveRuns],
            _sessions.Keys.ToHashSet(),
            _sessionWaiters.Values.Select(w => w.Member.Id).ToHashSet(),
            [.. _lease.Holders],
            [.. _lease.Queue],
            waits,
            heavy,
            _memoryWait,
            _kernelHold);
    }

    /// <summary>
    /// Every holder of the gate releases it here: the state it leaves is published for the screens' reads first, so a
    /// caller that awaited a change reads that change.
    /// </summary>
    private void ReleaseGate()
    {
        var changed = false;
        try
        {
            var next = BuildView();
            changed = ScreensSeeAChange(next);
            _view = next;
        }
        finally { _gate.Release(); }
        if (changed) ScreensChanged?.Invoke();
    }

    /// <summary>
    /// Called after a release of the gate whose hold changed something a screen shows: a row of the bus (a message, a
    /// delivery, the run queue, a team, a member, a deliverable), the runs, the interactive sessions or the heavy-work
    /// lease. Called outside the gate, on the holder's thread: it answers at once (the core turns it into a
    /// "teams.changed" event, a burst into one). A hold that only reads calls nothing.
    /// </summary>
    public Action? ScreensChanged { get; set; }

    /// <summary>The bus store's count of changed rows at the last release of the gate. Under the gate.</summary>
    private long _rowChangesSeen;

    /// <summary>
    /// Whether the hold that ends changed what a screen shows: the bus store changed a row since the last release, or
    /// <paramref name="next"/> differs from the view published then. Under the gate.
    /// </summary>
    private bool ScreensSeeAChange(EngineView next)
    {
        var rows = _store.RowChanges;
        var changed = rows != _rowChangesSeen || !SameForScreens(_view, next);
        _rowChangesSeen = rows;
        return changed;
    }

    /// <summary>Two views show the same runs, sessions and lease (a run's lease waits change only with the lease's holders or queue),
    /// and the same memory wait as its text shows it (to a tenth of a GB).</summary>
    private static bool SameForScreens(EngineView a, EngineView b) =>
        ReferenceEquals(a, b)
        || (a.HeavyAtOnce == b.HeavyAtOnce && a.MemoryWait?.Text == b.MemoryWait?.Text && a.KernelMemoryHold == b.KernelMemoryHold
            && a.Runs.Count == b.Runs.Count && a.Runs.Zip(b.Runs).All(p => p.First.RunId == p.Second.RunId)
            && a.Sessions.SetEquals(b.Sessions) && a.SessionWaiters.SetEquals(b.SessionWaiters)
            && a.LeaseHolders.SequenceEqual(b.LeaseHolders) && a.LeaseQueue.SequenceEqual(b.LeaseQueue)
            && a.LeaseWaits.Count == b.LeaseWaits.Count
            && a.LeaseWaits.All(w => b.LeaseWaits.TryGetValue(w.Key, out var other) && w.Value.SequenceEqual(other)));

    /// <summary>
    /// The engine's state for a screen's read: as it is now when the gate comes free within
    /// <see cref="BusOptions.ScreenGateWait"/> (taken under the gate, which is let go at once), else as it was at the
    /// gate's last release. <paramref name="tidyLease"/>: the read shows the heavy-work lease, so the lease's time limit is applied first, when the gate was taken.
    /// </summary>
    private async Task<EngineView> ViewAsync(bool tidyLease, CancellationToken ct)
    {
        if (await _gate.WaitAsync(_options.ScreenGateWait, ct))
        {
            try
            {
                if (tidyLease) _lease.TidyLease(_store.Clock.GetUtcNow());
            }
            finally
            {
                ReleaseGate(); // publishes the state as it is now
            }
        }
        return _view;
    }
}
