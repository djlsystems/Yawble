namespace Yawble.Core.Teams;

/// <summary>
/// Work that an answer waits for only a limited time, one at a time per key: who asks while it runs waits for the same work. After the limit the work is
/// told to stop and the answer is null; while it has still not ended nothing new is started for its key, so work that hangs is never piled up.
/// An answer may be kept for a while, also the one that there is none.
/// </summary>
/// <param name="keep">How long an answer is given again without doing the work; zero: never.</param>
/// <param name="keepNone">The same for work that took too long or failed.</param>
internal sealed class LimitedWork<T>(TimeSpan keep, TimeSpan keepNone) where T : class
{
    private sealed class Entry
    {
        public required Task<T> Work { get; init; }
        public Task<T?> Answer { get; set; } = null!;
        public DateTimeOffset EndedAt { get; set; }
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How long an answer waits for the work; tests make it short. <see cref="Timeout.InfiniteTimeSpan"/>: until it ends, and only its sharing counts.</summary>
    public TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>The clock of how long an answer is kept; tests set it.</summary>
    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <param name="failed">Told of an exception of the work; the answer is then null.</param>
    public Task<T?> AskAsync(string key, Func<CancellationToken, T> work, Action<Exception> failed, CancellationToken ct)
    {
        lock (_lock)
        {
            foreach (var old in _entries.Where(e => Expired(e.Value)).Select(e => e.Key).ToList()) _entries.Remove(old);
            if (_entries.TryGetValue(key, out var held)) return held.Answer.WaitAsync(ct);
            var stop = new CancellationTokenSource();
            var entry = new Entry { Work = Task.Run(() => work(stop.Token), CancellationToken.None) };
            entry.Answer = AnswerAsync(entry, stop, failed);
            _entries[key] = entry;
            return entry.Answer.WaitAsync(ct);
        }
    }

    private bool Expired(Entry e) =>
        e.Answer.IsCompleted && e.Work.IsCompleted && Clock.GetUtcNow() - e.EndedAt >= (e.Answer.Result is null ? keepNone : keep);

    private async Task<T?> AnswerAsync(Entry entry, CancellationTokenSource stop, Action<Exception> failed)
    {
        // The caller holds the lock: nothing of this runs under it.
        await Task.Yield();
        try
        {
            await Task.WhenAny(entry.Work, Task.Delay(Limit)).ConfigureAwait(false);
            if (entry.Work.IsCompleted) return await entry.Work.ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);
            // What the stopped work still throws is nobody's to handle.
            _ = entry.Work.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            failed(e);
            return null;
        }
        finally { entry.EndedAt = Clock.GetUtcNow(); }
    }
}
