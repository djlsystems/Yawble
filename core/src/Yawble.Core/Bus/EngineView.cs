namespace Yawble.Core.Bus;

/// <summary>
/// What a screen's read takes of the engine's in-memory state: the active runs, the interactive sessions, and the
/// heavy-work lease with its queue and its waits. Every collection is a copy that is never changed.
/// </summary>
/// <param name="Sessions">The members that hold an interactive session.</param>
/// <param name="SessionWaiters">The members whose interactive session waits for a slot.</param>
/// <param name="LeaseWaits">Each active run's waits in the lease's queue, by run id (a run that never waited has no entry).</param>
/// <param name="HeavyAtOnce">app.heavyWorkAtOnce as the lease last read it.</param>
/// <param name="MemoryWait">The queue waits for memory, not a slot (the scheduler's last admission); null otherwise.</param>
/// <param name="KernelMemoryHold">The kernel memory watchdog held the queue at the scheduler's last admission; null otherwise.</param>
internal sealed record EngineView(
    IReadOnlyList<RunContext> Runs,
    IReadOnlySet<long> Sessions,
    IReadOnlySet<long> SessionWaiters,
    IReadOnlyList<LeaseHold> LeaseHolders,
    IReadOnlyList<LeaseHold> LeaseQueue,
    IReadOnlyDictionary<long, LeaseWait[]> LeaseWaits,
    int HeavyAtOnce,
    Scheduling.MemoryWait? MemoryWait = null,
    Ops.KernelMemoryHold? KernelMemoryHold = null)
{
    public static readonly EngineView Empty = new([], new HashSet<long>(), new HashSet<long>(), [], [], new Dictionary<long, LeaseWait[]>(), 1);

    /// <summary>Nothing runs, no session is open or waits, and nobody holds or waits for the lease.</summary>
    public bool Idle => Runs.Count == 0 && Sessions.Count == 0 && SessionWaiters.Count == 0 && LeaseHolders.Count == 0 && LeaseQueue.Count == 0;

    /// <summary>The member holds or waits for an interactive session.</summary>
    public bool HasSession(long memberId) => Sessions.Contains(memberId) || SessionWaiters.Contains(memberId);

    /// <summary>A run's stalls and lease waits as of <paramref name="now"/> (as the engine's ActivityOf reads them).</summary>
    public RunActivitySpans ActivityOf(RunContext run, DateTimeOffset now) =>
        LeaseReads.ActivityOf(run, LeaseReads.LeaseWaitSpans(LeaseWaits.GetValueOrDefault(run.RunId) ?? [], now), now);
}
