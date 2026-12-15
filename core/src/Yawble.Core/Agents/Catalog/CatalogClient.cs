using System.Net;

namespace Yawble.Core.Agents;

/// <summary>How one catalog fetch ended.</summary>
public enum CatalogFetchKind
{
    /// <summary>200 with a valid body.</summary>
    Updated,
    /// <summary>304: the cached copy is current.</summary>
    NotModified,
    /// <summary>The network, a timeout or a 5xx/429: keep the cache and retry later.</summary>
    Unavailable,
    /// <summary>An answer that failed validation (or any other status): refused whole, the cache stays.</summary>
    Rejected,
}

public sealed record CatalogFetch(CatalogFetchKind Kind, byte[]? Body = null, CatalogDocument? Doc = null, string? ETag = null);

/// <summary>
/// GET the public catalog endpoint. It sends no credential, ever: the client takes no Cloud Link, key or token, builds its own
/// <see cref="HttpClient"/> and sets only Accept, User-Agent and If-None-Match, so a catalog fetch cannot leak one. Redirects are
/// not followed. A failure is logged as a status or an exception type only.
/// </summary>
public sealed class CatalogClient
{
    public const string DefaultUrl = "https://cloud.yawble.ai/api/catalog/models";
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly Uri _url;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly Action<string>? _log;

    public CatalogClient(string? url = null, HttpMessageHandler? handler = null, TimeSpan? timeout = null, Action<string>? log = null)
    {
        _url = new Uri(url ?? DefaultUrl);
        if (_url.Scheme != Uri.UriSchemeHttps && !(_url.Scheme == Uri.UriSchemeHttp && _url.IsLoopback))
            throw new ArgumentException("the catalog is fetched over https");
        // The default handler uses the system's proxy settings, like the app's other fetches.
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _timeout = timeout ?? DefaultTimeout;
        _log = log;
    }

    public async Task<CatalogFetch> FetchAsync(string? etag, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _url);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", "yawble-desktop-catalog");
            if (!string.IsNullOrEmpty(etag)) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.NotModified) return new(CatalogFetchKind.NotModified);
            if (status >= 500 || status == 429)
            {
                _log?.Invoke($"agents: the model catalog answered {status}");
                return new(CatalogFetchKind.Unavailable);
            }
            if (!response.IsSuccessStatusCode)
            {
                _log?.Invoke($"agents: the model catalog answered {status}; not used");
                return new(CatalogFetchKind.Rejected);
            }
            if (response.Content.Headers.ContentLength is > CatalogParser.MaxBytes) return Reject("over the size cap");
            var body = await ReadCapped(response.Content, timeout.Token);
            if (body is null) return Reject("over the size cap");
            if (!CatalogParser.TryParse(body, out var doc, out var problem) || doc is null) return Reject(problem);
            return new(CatalogFetchKind.Updated, body, doc, response.Headers.ETag?.ToString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            _log?.Invoke($"agents: the model catalog fetch failed ({e.GetType().Name})");
            return new(CatalogFetchKind.Unavailable);
        }
    }

    private CatalogFetch Reject(string why)
    {
        _log?.Invoke($"agents: the model catalog was refused ({why})");
        return new(CatalogFetchKind.Rejected);
    }

    private static async Task<byte[]?> ReadCapped(HttpContent content, CancellationToken ct)
    {
        await using var s = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await s.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > CatalogParser.MaxBytes) return null;
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }
}
