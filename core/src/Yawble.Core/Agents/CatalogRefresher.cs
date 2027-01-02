namespace Yawble.Core.Agents;

/// <summary>
/// Keeps the disk cache current: a fetch at start when the cache is missing or at least 6 hours old, then every 6 hours plus
/// up to 30 minutes of jitter, and whenever the person asks (<see cref="RefreshAsync"/>). A failure that may pass (offline, a 5xx,
/// a timeout) keeps the cache and retries after 1 minute, doubling to 6 hours. Nothing here blocks a picker or a run:
/// <see cref="Current"/> only reads the disk or the built-in snapshot.
/// </summary>
public sealed class CatalogRefresher(
    CatalogStore store, CatalogClient client, TimeProvider? clock = null, Func<double>? jitter = null, Action<string>? log = null)
{
    public static readonly TimeSpan Every = TimeSpan.FromHours(6);
    public static readonly TimeSpan MaxJitter = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(1);
    /// <summary>The longest wait after a failure, also when the server asks for more: never longer than the normal interval.</summary>
    public static readonly TimeSpan MaxRetry = Every;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Func<double> _jitter = jitter ?? Random.Shared.NextDouble;
    private readonly SemaphoreSlim _one = new(1, 1);
    private bool _loggedNewerSchema;

    /// <summary>Raised after a newer catalog replaced the cached one (the model lists drop what they remembered: <see cref="ModelCatalog.Forget"/>).</summary>
    public event Action? Changed;

    /// <summary>The catalog the app knows: the cache when it has one, else the built-in snapshot. Never both merged.</summary>
    public CatalogState Current() => store.Load() ?? new CatalogState(CatalogSnapshot.Document, null, FromSnapshot: true);

    /// <summary>The cache is missing or at least 6 hours old.</summary>
    public bool Due()
    {
        var meta = store.Load()?.Meta;
        return meta is null || _clock.GetUtcNow() - meta.FetchedAt >= Every;
    }

    /// <summary>One fetch now. Returns the fetch's outcome (a refresh already running is waited for, not doubled).</summary>
    public async Task<CatalogFetch> RefreshAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var cached = store.Load();
            var result = await client.FetchAsync(cached?.Meta?.ETag, ct);
            var now = _clock.GetUtcNow();
            switch (result.Kind)
            {
                case CatalogFetchKind.NotModified:
                    store.Touch(now);
                    break;
                case CatalogFetchKind.Updated:
                    {
                        var body = result.Body!;
                        var document = result.Document!;
                        var same = cached?.Meta is { } m && m.Hash == CatalogJson.Hash(body);
                        // A cached copy is replaced only by a higher version or a different content.
                        var replace = cached?.Meta is not { } old || document.Version > old.Version || !same;
                        if (replace)
                        {
                            store.Save(body, document, result.ETag, now);
                            Changed?.Invoke();
                        }
                        else store.Touch(now);
                        break;
                    }
                case CatalogFetchKind.Failed when result.Error is { } e && e.Contains("newer than this app reads", StringComparison.Ordinal):
                    if (!_loggedNewerSchema) { _loggedNewerSchema = true; log?.Invoke("agents: the model catalog uses a newer format; the saved copy stays"); }
                    break;
            }
            return result;
        }
        finally { _one.Release(); }
    }

    /// <summary>The background loop: start (when due), then every 6 hours with jitter, backing off on a failure that may pass.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            var wait = Due() ? TimeSpan.Zero : Next(store.Load()!.Meta!.FetchedAt);
            var backoff = FirstRetry;
            while (true)
            {
                if (wait > TimeSpan.Zero) await Task.Delay(wait, _clock, ct);
                CatalogFetch result;
                try { result = await RefreshAsync(ct); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log?.Invoke($"agents: the model catalog refresh failed ({e.GetType().Name})");
                    result = new CatalogFetch(CatalogFetchKind.Failed, Retry: true);
                }
                if (result is { Kind: CatalogFetchKind.Failed, Retry: true })
                {
                    wait = result.RetryAfter is { } ra && ra > backoff ? Min(ra, MaxRetry) : backoff;
                    backoff = Min(backoff * 2, MaxRetry);
                }
                else
                {
                    backoff = FirstRetry;
                    wait = Every + Jitter();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private TimeSpan Next(DateTimeOffset fetchedAt)
    {
        var left = fetchedAt + Every - _clock.GetUtcNow();
        return (left > TimeSpan.Zero ? left : TimeSpan.Zero) + Jitter();
    }

    private TimeSpan Jitter() => TimeSpan.FromTicks((long)(MaxJitter.Ticks * Math.Clamp(_jitter(), 0, 1)));

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
