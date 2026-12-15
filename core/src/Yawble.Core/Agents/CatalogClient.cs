namespace Yawble.Core.Agents;

public enum CatalogFetchKind { Updated, NotModified, Failed }

/// <summary>The answer of one fetch. <see cref="Retry"/>: a failure worth trying again later (offline, a 5xx, a timeout, a 429).</summary>
public sealed record CatalogFetch(CatalogFetchKind Kind, CatalogDocument? Document = null, byte[]? Body = null, string? ETag = null,
    string? Error = null, bool Retry = false, TimeSpan? RetryAfter = null);

/// <summary>
/// GET the public catalog with <c>If-None-Match</c>. The endpoint is public: no header of the person's is ever added (not the
/// Cloud Link's access, no cookie, no authorization), so a catalog fetch cannot leak one. A response that fails a check is
/// rejected whole. Logs name a status or an exception type only.
/// </summary>
public sealed class CatalogClient
{
    public const string DefaultUrl = "https://cloud.yawble.ai/api/catalog/models";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly string _url;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly Action<string>? _log;

    public CatalogClient(string? url = null, HttpMessageHandler? handler = null, TimeSpan? timeout = null, Action<string>? log = null)
    {
        _url = url ?? DefaultUrl;
        _http = handler is null ? new HttpClient(ProductionHandler()) : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _timeout = timeout ?? DefaultTimeout;
        _log = log;
    }

    /// <summary>The handler a real client uses: no cookies, and a redirect is never followed (a 3xx is a failure).</summary>
    internal static SocketsHttpHandler ProductionHandler() => new() { UseCookies = false, AllowAutoRedirect = false };

    public async Task<CatalogFetch> FetchAsync(string? etag, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            if (!string.IsNullOrEmpty(etag)) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (status == 304) return new CatalogFetch(CatalogFetchKind.NotModified, ETag: etag);
            if (!response.IsSuccessStatusCode)
            {
                _log?.Invoke($"agents: the model catalog answered {status}");
                var transient = status is >= 500 or 429 or 408;
                return new CatalogFetch(CatalogFetchKind.Failed, Error: $"status {status}", Retry: transient, RetryAfter: RetryAfter(response));
            }
            if (response.Content.Headers.ContentLength is > CatalogJson.MaxBytes) return Rejected("the catalog is too large");
            var body = await ReadCappedAsync(response.Content, timeout.Token);
            if (body is null) return Rejected("the catalog is too large");
            var document = CatalogJson.Parse(body, out var error);
            if (document is null) return Rejected(error ?? "the catalog is not usable");
            var tag = response.Headers.ETag?.ToString();
            return new CatalogFetch(CatalogFetchKind.Updated, document, body, tag);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            _log?.Invoke($"agents: the model catalog fetch failed ({e.GetType().Name})");
            return new CatalogFetch(CatalogFetchKind.Failed, Error: e.GetType().Name, Retry: true);
        }
    }

    private CatalogFetch Rejected(string why)
    {
        _log?.Invoke("agents: the model catalog was rejected: " + why);
        return new CatalogFetch(CatalogFetchKind.Failed, Error: why, Retry: false);
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage r) =>
        r.Headers.RetryAfter is { } ra ? ra.Delta ?? (ra.Date is { } d ? d - DateTimeOffset.UtcNow : null) : null;

    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken ct)
    {
        await using var s = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await s.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > CatalogJson.MaxBytes) return null;
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }
}
