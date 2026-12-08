namespace Yawble.Core.Scheduling;

/// <summary>
/// The global run scheduler's admission rule: one limit, app.maxConcurrentAgents, shared by every team;
/// strict first-come, first-served over one queue; no per-team share, no Manager priority, no reserved slot.
/// Changing the limit takes effect at the next admission and never stops a running sandbox.
/// </summary>
public static class RunScheduler
{
    /// <summary>The default for app.maxConcurrentAgents. The global policy overrides it.</summary>
    public const int DefaultMaxConcurrentAgents = 4;

    /// <summary>The queue entries to admit now, oldest first: as many as there are free slots, never more.</summary>
    public static IReadOnlyList<T> Admit<T>(int running, int limit, IReadOnlyList<T> queueOldestFirst)
    {
        var free = Math.Max(0, Math.Max(1, limit) - running);
        return queueOldestFirst.Take(free).ToArray();
    }

    /// <summary>
    /// The queue entries to admit now under the slot limit and the memory budget. <paramref name="memory"/> is the gate's
    /// answer (null: memory allows a start). Over the budget nothing is admitted while a sandbox holds a slot, and
    /// <paramref name="waitingForMemory"/> says so; with no slot in use one entry is admitted all the same, so a small
    /// budget never stalls everything. Waiting for a slot (none free) is not a memory wait.
    /// </summary>
    public static IReadOnlyList<T> Admit<T>(int running, int limit, IReadOnlyList<T> queueOldestFirst, MemoryWait? memory, out MemoryWait? waitingForMemory)
    {
        waitingForMemory = null;
        var bySlots = Admit(running, limit, queueOldestFirst);
        if (bySlots.Count == 0 || memory is null) return bySlots;
        if (running == 0)
        {
            if (queueOldestFirst.Count > 1) waitingForMemory = memory;
            return [bySlots[0]];
        }
        waitingForMemory = memory;
        return [];
    }

    /// <summary>1-based position of an entry in the queue, as "Queued · position N" shows it; null when not queued.</summary>
    public static int? PositionOf<T>(IReadOnlyList<T> queueOldestFirst, Func<T, bool> match)
    {
        for (var i = 0; i < queueOldestFirst.Count; i++)
        {
            if (match(queueOldestFirst[i])) return i + 1;
        }
        return null;
    }
}
