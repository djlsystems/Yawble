namespace Yawble.Core.Launch;

/// <summary>
/// A run's processes by parent pid, for where nothing else lists them. A parent pid alone proves nothing: Windows keeps
/// the pid of a parent that ended, so a process can name one the run got later. A child must therefore have started after
/// its parent, and creation times cannot say so once the clock was set in between. So the looks at the process list
/// decide: of two processes, the one that was there at an earlier look started first. Only two first seen at the same
/// look are compared by creation time.
/// The clock set back between two starts within one look leaves the child out (never a stranger in).
/// Not safe for use by several threads at once.
/// </summary>
internal sealed class RunProcessWalk
{
    private static readonly long Tolerance = RunProcessKeeper.SameStart.Ticks / TimeSpan.TicksPerMicrosecond;

    private Dictionary<int, (long Start, int Look)> _seen = [];
    private int _look;

    /// <summary>
    /// Takes <paramref name="list"/> as the next look and returns every live descendant of <paramref name="root"/> in it,
    /// not the root itself, nor <paramref name="self"/> or what is below it.
    /// </summary>
    public IReadOnlyList<int> Descendants(IReadOnlyList<RunOsEntry> list, int root, int self)
    {
        _look++;
        var now = new Dictionary<int, (long Start, int Look)>(list.Count);
        foreach (var p in list)
            now[p.Pid] = _seen.TryGetValue(p.Pid, out var s) && Math.Abs(s.Start - p.StartOrder) <= Tolerance ? s : (p.StartOrder, _look);
        _seen = now;

        var found = new List<int>();
        if (!now.ContainsKey(root)) return found;
        var children = list.ToLookup(p => p.ParentPid, p => p.Pid);
        var taken = new HashSet<int> { root, self };
        var queue = new Queue<int>([root]);
        while (queue.TryDequeue(out var parent))
        {
            foreach (var child in children[parent])
            {
                if (taken.Contains(child) || StartedBefore(now[child], now[parent])) continue;
                taken.Add(child);
                found.Add(child);
                queue.Enqueue(child);
            }
        }
        return found;
    }

    private static bool StartedBefore((long Start, int Look) a, (long Start, int Look) b) =>
        a.Look != b.Look ? a.Look < b.Look : a.Start < b.Start - Tolerance;
}
