namespace Yawble.Core.Sandboxing;

/// <summary>A clean-up of this member is already running.</summary>
public sealed class CleanupRunningException(string member) : InvalidOperationException($"a clean-up of {member} is already running")
{
    public string Member { get; } = member;
}

/// <summary>What one running clean-up has done so far.</summary>
public sealed record CleanupProgress(string Member, IReadOnlyList<string> Kinds, DateTimeOffset StartedAt, int RemovedEntries, long RemovedBytes);

/// <summary>
/// The clean-ups running now, in memory: one member of one team has at most one, and different members run side by side.
/// A run is entered with <see cref="Begin"/> (the check and the entry are one step) and leaves when it is disposed, however it ends.
/// </summary>
public sealed class CleanupTracker(TimeProvider? clock = null)
{
    private readonly object _lock = new();
    private readonly Dictionary<string, CleanupRun> _runs = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Starts a clean-up of <paramref name="member"/> in <paramref name="team"/>; throws <see cref="CleanupRunningException"/> when it already has one.</summary>
    public CleanupRun Begin(long team, string member, IReadOnlyList<string> kinds)
    {
        var key = team + "/" + member;
        lock (_lock)
        {
            if (_runs.ContainsKey(key)) throw new CleanupRunningException(_runs[key].Member);
            var run = new CleanupRun(this, key, member, kinds, _clock.GetUtcNow());
            _runs[key] = run;
            return run;
        }
    }

    /// <summary>The clean-ups running in <paramref name="team"/>, oldest first.</summary>
    public IReadOnlyList<CleanupProgress> Running(long team)
    {
        var prefix = team + "/";
        lock (_lock)
            return [.. _runs.Where(r => r.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(r => r.Value.Snapshot()).OrderBy(p => p.StartedAt)];
    }

    internal void End(string key, CleanupRun run)
    {
        lock (_lock)
            if (_runs.TryGetValue(key, out var current) && ReferenceEquals(current, run)) _runs.Remove(key);
    }
}

/// <summary>One running clean-up: the clean-up adds what it removed, the tracker reads it.</summary>
public sealed class CleanupRun : IDisposable
{
    private readonly CleanupTracker _owner;
    private readonly string _key;
    private int _entries;
    private long _bytes;

    internal CleanupRun(CleanupTracker owner, string key, string member, IReadOnlyList<string> kinds, DateTimeOffset startedAt)
    {
        _owner = owner;
        _key = key;
        Member = member;
        Kinds = kinds;
        StartedAt = startedAt;
    }

    public string Member { get; }
    public IReadOnlyList<string> Kinds { get; }
    public DateTimeOffset StartedAt { get; }

    /// <summary>Counts what was just removed (an entry, or the bytes a partly removed folder freed).</summary>
    public void Add(int entries, long bytes)
    {
        Interlocked.Add(ref _entries, entries);
        Interlocked.Add(ref _bytes, bytes);
    }

    public CleanupProgress Snapshot() => new(Member, Kinds, StartedAt, Volatile.Read(ref _entries), Interlocked.Read(ref _bytes));

    public void Dispose() => _owner.End(_key, this);
}
