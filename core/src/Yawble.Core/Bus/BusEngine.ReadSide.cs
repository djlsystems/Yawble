namespace Yawble.Core.Bus;

/// <summary>
/// The screens' reads. A screen polls (the lists of deliverables every few seconds, the member cards every second), and
/// its answer changes nothing, so its statements do not run under the gate: it takes the engine's in-memory state as a
/// view (a few small copies made under the gate), lets the gate go, and reads the database on the store's reader (a
/// read-only connection of its own, one read at a time). Tool calls, delivery and admission go on beside it.
///
/// A read waits for the gate no longer than <see cref="BusOptions.ScreenGateWait"/>: behind a longer hold it answers
/// from the view published at the gate's last release. The rows are as new as the last commit, so between the view
/// and the rows the bus can move on, and a screen can show a member or a deliverable one step behind; its next poll
/// shows it right. A read whose answer decides a change or a refusal stays under the gate.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>
    /// What a screen's read takes of the engine's in-memory state: the active runs, the interactive sessions, and the
    /// heavy-work lease with its queue and its waits. Every collection is a copy that is never changed.
    /// </summary>
    /// <param name="Sessions">The members that hold an interactive session.</param>
    /// <param name="SessionWaiters">The members whose interactive session waits for a slot.</param>
    /// <param name="LeaseWaits">Each active run's waits in the lease's queue, by run id (a run that never waited has no entry).</param>
    /// <param name="HeavyAtOnce">app.heavyWorkAtOnce as the lease last read it.</param>
    private sealed record EngineView(
        IReadOnlyList<RunContext> Runs,
        IReadOnlySet<long> Sessions,
        IReadOnlySet<long> SessionWaiters,
        IReadOnlyList<LeaseHold> LeaseHolders,
        IReadOnlyList<LeaseHold> LeaseQueue,
        IReadOnlyDictionary<long, LeaseWait[]> LeaseWaits,
        int HeavyAtOnce)
    {
        public static readonly EngineView Empty = new([], new HashSet<long>(), new HashSet<long>(), [], [], new Dictionary<long, LeaseWait[]>(), 1);

        /// <summary>Nothing runs, no session is open or waits, and nobody holds or waits for the lease.</summary>
        public bool Idle => Runs.Count == 0 && Sessions.Count == 0 && SessionWaiters.Count == 0 && LeaseHolders.Count == 0 && LeaseQueue.Count == 0;

        /// <summary>The member holds or waits for an interactive session.</summary>
        public bool HasSession(long memberId) => Sessions.Contains(memberId) || SessionWaiters.Contains(memberId);

        /// <summary>A run's stalls and lease waits as of <paramref name="now"/> (as the engine's ActivityOf reads them).</summary>
        public RunActivitySpans ActivityOf(RunContext run, DateTimeOffset now) =>
            BusEngine.ActivityOf(run, LeaseWaitSpans(LeaseWaits.GetValueOrDefault(run.RunId) ?? [], now), now);
    }

    /// <summary>The engine's state at the last release of the gate. Replaced whole, never changed.</summary>
    private volatile EngineView _view = EngineView.Empty;

    /// <summary>One screen's read at a time uses the store's reader.</summary>
    private readonly SemaphoreSlim _readGate = new(1, 1);

    /// <summary>The engine's state now. Under the gate. A few small copies, no statement.</summary>
    private EngineView BuildView()
    {
        var heavy = Math.Max(1, _heavyAtOnce); // the lease's own cached reading; 0 before its first
        if (_active.Count == 0 && _sessions.Count == 0 && _sessionWaiters.Count == 0 && _leaseHolders.Count == 0 && _leaseQueue.Count == 0)
            return _view is { Idle: true } same && same.HeavyAtOnce == heavy ? same : EngineView.Empty with { HeavyAtOnce = heavy };
        var waits = new Dictionary<long, LeaseWait[]>();
        if (_active.Count > 0)
            foreach (var g in _leaseHistory.Where(u => _active.ContainsKey(u.RunId)).GroupBy(u => u.RunId))
                waits[g.Key] = [.. g.Select(u => new LeaseWait(u.AskedAt, u.GrantedAt ?? u.EndedAt))];
        return new EngineView(
            [.. LiveRuns],
            _sessions.Keys.ToHashSet(),
            _sessionWaiters.Values.Select(w => w.Member.Id).ToHashSet(),
            [.. _leaseHolders],
            [.. _leaseQueue],
            waits,
            heavy);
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

    /// <summary>Two views show the same runs, sessions and lease (a run's lease waits change only with the lease's holders or queue).</summary>
    private static bool SameForScreens(EngineView a, EngineView b) =>
        ReferenceEquals(a, b)
        || (a.HeavyAtOnce == b.HeavyAtOnce
            && a.Runs.Count == b.Runs.Count && a.Runs.Zip(b.Runs).All(p => p.First.RunId == p.Second.RunId)
            && a.Sessions.SetEquals(b.Sessions) && a.SessionWaiters.SetEquals(b.SessionWaiters)
            && a.LeaseHolders.SequenceEqual(b.LeaseHolders) && a.LeaseQueue.SequenceEqual(b.LeaseQueue)
            && a.LeaseWaits.Count == b.LeaseWaits.Count
            && a.LeaseWaits.All(w => b.LeaseWaits.TryGetValue(w.Key, out var other) && w.Value.SequenceEqual(other)));

    /// <summary>
    /// The engine's state for a screen's read: as it is now when the gate comes free within
    /// <see cref="BusOptions.ScreenGateWait"/> (taken under the gate, which is let go at once), else as it was at the
    /// gate's last release. <paramref name="tidyLease"/>: see <see cref="ReadAsync"/>.
    /// </summary>
    private async Task<EngineView> ViewAsync(bool tidyLease, CancellationToken ct)
    {
        if (await _gate.WaitAsync(_options.ScreenGateWait, ct))
        {
            try
            {
                if (tidyLease) TidyLease(_store.Clock.GetUtcNow());
            }
            finally
            {
                ReleaseGate(); // publishes the state as it is now
            }
        }
        return _view;
    }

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
            if (_store.Reader(Log) is { } reader) return reader.InTransaction(() => read(reader));
        }
        finally
        {
            _readGate.Release();
        }
        return await WithGate(() => read(_store), ct, caller);
    }
}
