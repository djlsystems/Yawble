using Yawble.Core.Credentials;

namespace Yawble.Core.Agents;

/// <summary>The models Yawble Cloud's model proxy offers Yawble Agent. Null: no access, no answer, or nothing usable.</summary>
public interface IYawbleCloudModels
{
    Task<IReadOnlyList<string>?> ListAsync(CancellationToken ct);
}

/// <summary>
/// GET {proxy}/models on the Yawble Cloud model proxy (OpenAI's list shape, <c>{"data":[{"id":...}]}</c>), with the same
/// upstream and credential the run gateway puts on Yawble Agent's model calls (<see cref="YawbleAgentModel.Resolve"/>: the
/// linked site's proxy address and the Cloud Link's access, as its header). No access: nothing is sent. The credential is
/// never logged; a failure is logged with its status or exception type only.
/// </summary>
public sealed class YawbleCloudModels : IYawbleCloudModels
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);
    private const int MaxBody = 4 * 1024 * 1024;

    private readonly Func<AgentModelResolution> _resolve;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly Action<string>? _log;

    /// <param name="resolve">Where Yawble Agent's model calls go now, read at each call (the gateway's own source).</param>
    /// <param name="handler">The HTTP handler (tests give a fake); the default one otherwise.</param>
    public YawbleCloudModels(Func<AgentModelResolution> resolve, HttpMessageHandler? handler = null, TimeSpan? timeout = null, Action<string>? log = null)
    {
        _resolve = resolve;
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _timeout = timeout ?? DefaultTimeout;
        _log = log;
    }

    public async Task<IReadOnlyList<string>?> ListAsync(CancellationToken ct)
    {
        AgentModelResolution resolution;
        try { resolution = _resolve(); }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
        if (resolution.Upstream is not { } upstream) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, upstream.Target("/models"));
            request.Headers.TryAddWithoutValidation(upstream.Header, upstream.Value);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _log?.Invoke($"agents: Yawble Cloud's model list answered {(int)response.StatusCode}");
                return null;
            }
            if (response.Content.Headers.ContentLength is > MaxBody) return null;
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            if (body.Length > MaxBody) return null;
            var models = CliModelListing.JsonModels(body);
            return models.Count > 0 ? models : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            _log?.Invoke($"agents: Yawble Cloud's model list failed ({e.GetType().Name})");
            return null;
        }
    }
}
