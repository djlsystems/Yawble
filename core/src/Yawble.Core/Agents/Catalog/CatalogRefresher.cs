namespace Yawble.Core.Agents;

/// <summary>How a refresh ended, for the caller that asked.</summary>
public enum CatalogRefreshResult { Changed, Unchanged, Failed }

/// <summary>
/// Keeps the cache fresh: a fetch at start when the cache is older than 24 hours (or there is none), then one every 24 hours plus
/// a random delay up to an hour so the fleet does not call at once. Offline, a 5xx or a refused body keeps the cache and retries
/// after 1 minute, doubling to 6 hours. It never blocks a picker or a run: readers use <see cref="CatalogStore.Current"/>, which
/// is memory. <see cref="RefreshNowAsync"/> is the "Refresh list" press; fetches never overlap (one at a time with the loop).
/// </summary>
public sealed class CatalogRefresher
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);
    public static readonly TimeSpan MaxJitter = TimeSpan.FromHours(1);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxRetry = TimeSpan.FromHours(6);

    private readonly CatalogStore _store;
    private readonly CatalogClient _client;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<double> _random;
    private readonly SemaphoreSlim _one = new(1, 1);
    private int _failures;

    public CatalogRefresher(CatalogStore store, CatalogClient client, TimeProvider? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<double>? random = null)
    {
        _store = store;
        _client = client;
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
        _random = random ?? Random.Shared.NextDouble;
    }

    /// <summary>Consecutive failures since the last answer (0 after a 200 or 304).</summary>
    public int Failures => Volatile.Read(ref _failures);

    /// <summary>The wait before the next scheduled fetch, given the cache's age and the failures so far.</summary>
    public TimeSpan NextWait()
    {
        var failures = Failures;
        if (failures > 0)
        {
            var wait = FirstRetry;
            for (var i = 1; i < failures && wait < MaxRetry; i++) wait *= 2;
            return wait < MaxRetry ? wait : MaxRetry;
        }
        var jitter = TimeSpan.FromTicks((long)(MaxJitter.Ticks * Math.Clamp(_random(), 0, 1)));
        if (_store.CacheInfo() is not { } info) return TimeSpan.Zero;
        var due = info.FetchedAt + Interval - _clock.GetUtcNow();
        return due <= TimeSpan.Zero ? TimeSpan.Zero : due + jitter;
    }

    /// <summary>Runs until cancelled: fetch when due, wait, repeat. Never throws except for cancellation.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var wait = NextWait();
            if (wait > TimeSpan.Zero)
            {
                try { await _delay(wait, ct); }
                catch (OperationCanceledException) { return; }
            }
            try { await RefreshNowAsync(ct); }
            catch (OperationCanceledException) { return; }
            // After a success the next wait is a day (plus jitter) from the fetch just made.
        }
    }

    /// <summary>One fetch now; a call while another runs waits its turn.</summary>
    public async Task<CatalogRefreshResult> RefreshNowAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var etag = _store.CacheInfo()?.ETag;
            var fetch = await _client.FetchAsync(etag, ct);
            switch (fetch.Kind)
            {
                case CatalogFetchKind.Updated:
                    Interlocked.Exchange(ref _failures, 0);
                    return _store.Save(fetch.Body!, fetch.Doc!, fetch.ETag) ? CatalogRefreshResult.Changed : CatalogRefreshResult.Unchanged;
                case CatalogFetchKind.NotModified:
                    Interlocked.Exchange(ref _failures, 0);
                    _store.Touch();
                    return CatalogRefreshResult.Unchanged;
                default:
                    Interlocked.Increment(ref _failures);
                    return CatalogRefreshResult.Failed;
            }
        }
        finally
        {
            _one.Release();
        }
    }
}
