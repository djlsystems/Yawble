using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Yawble.Core.Credentials;

/// <summary>
/// The Cloud Link this computer is attached to, as Yawble Agent's Yawble Cloud sign-in uses it: the site (https, or http to
/// this computer only, as the Cloud Link takes it), this computer's id there and its name.
/// </summary>
public sealed record YawbleCloudLink(Uri Site, string ComputerId, string? ComputerName)
{
    /// <summary>The Yawble Cloud model proxy's path under the site (OpenAI-compatible: /chat/completions, /models).</summary>
    public const string ProxyPath = "api/agent/openai/v1";

    /// <summary>A link from the Cloud Link's own settings, or null when there is none or it cannot be used.</summary>
    public static YawbleCloudLink? From(string? url, string? computerId, string? computerName)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(computerId)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var site)) return null;
        if (!(site.Scheme == Uri.UriSchemeHttps || site.Scheme == Uri.UriSchemeHttp && site.IsLoopback) || site.UserInfo.Length > 0) return null;
        return new YawbleCloudLink(site, computerId.Trim(), string.IsNullOrWhiteSpace(computerName) ? null : computerName.Trim());
    }

    /// <summary>The site's address with its path (if any) and one trailing '/', without query or fragment.</summary>
    public Uri Root
    {
        get
        {
            var left = Site.GetLeftPart(UriPartial.Path);
            return new Uri(left.EndsWith('/') ? left : left + "/");
        }
    }

    /// <summary>A route of the site, under its path ("api/agent/device/start").</summary>
    public Uri Api(string relative) => new(Root, relative);

    /// <summary>The model proxy's base URL: {site}/api/agent/openai/v1.</summary>
    public Uri ProxyBase => Api(ProxyPath);
}

/// <summary>An agent token as the app accepts one from Yawble Cloud.</summary>
public static class YawbleCloudTokenShape
{
    public const string Prefix = "yat_";
    public const int MaxLength = 200;

    /// <summary>
    /// "yat_" and more, at most <see cref="MaxLength"/> characters, printable ASCII with no space anywhere (an answer with
    /// whitespace around it is refused, not trimmed).
    /// </summary>
    public static bool IsUsable(string? token) =>
        token is { Length: > 4 and <= MaxLength } && token.StartsWith(Prefix, StringComparison.Ordinal) && token.All(c => c is > ' ' and <= '~');
}

/// <summary>What starting a sign-in gives the screens: the code to check in the browser, the page to open, until when.</summary>
public sealed record YawbleCloudSignInStart(string UserCode, string VerificationUrl, DateTimeOffset ExpiresAt);

/// <summary>A sign-in step Yawble Cloud or this computer refused: a code and a plain sentence for the person.</summary>
public sealed class YawbleCloudRefusal(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Yawble Agent's sign-in to Yawble Cloud from this computer (the device flow of the cloud's agent sign-in): the core asks
/// the linked site for a code (POST /api/agent/device/start with this computer's id and name), the person approves it in the
/// browser, and the core polls POST /api/agent/device/token in the background (428 authorization_pending, 429 slow_down,
/// 403 access_denied, 400 expired_token) until the token comes. The screens only read <see cref="State"/>. The token is
/// handed to the store callback and never kept here, logged or shown.
/// </summary>
public sealed class YawbleCloudSignIn
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SlowDownStep = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultLife = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MaxLife = TimeSpan.FromMinutes(30);

    public const string Denied = "The sign-in to Yawble Cloud was denied in the browser: sign in again to retry";
    public const string Expired = "The sign-in to Yawble Cloud expired before it was approved: sign in again";
    public const string BadToken = "Yawble Cloud sent a sign-in this app cannot use: sign in again";
    public const string LinkChanged = "This computer's Cloud Link changed during the sign-in: sign in again";

    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<YawbleCloudLink?> _currentLink;
    private readonly Action<YawbleCloudLink, string> _store;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();

    private Flow? _flow;
    private string? _message;

    private sealed class Flow(YawbleCloudLink link, string userCode, string verificationUrl, DateTimeOffset expiresAt)
    {
        public YawbleCloudLink Link { get; } = link;
        public string UserCode { get; } = userCode;
        public string VerificationUrl { get; } = verificationUrl;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public CancellationTokenSource Cts { get; } = new();
        public Task Polling { get; set; } = Task.CompletedTask;
    }

    /// <param name="currentLink">The Cloud Link now: a token is kept only while it is still the link the sign-in started on.</param>
    /// <param name="store">Keeps an approved, well-formed token for that link (the credential store).</param>
    /// <param name="handler">The HTTP stack (a test's fake cloud); null: the app's own client.</param>
    /// <param name="delay">Waits between polls (a test's instant one); null: <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    public YawbleCloudSignIn(Func<YawbleCloudLink?> currentLink, Action<YawbleCloudLink, string> store, HttpMessageHandler? handler = null,
        TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null)
    {
        _currentLink = currentLink;
        _store = store;
        _http = handler is null ? Shared : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
        _log = log;
    }

    /// <summary>The HTTP client the sign-in and sign-out use (the fake cloud's in tests).</summary>
    internal HttpClient Http => _http;

    /// <summary>Whether a sign-in waits for the browser, its code and page, and the last outcome's sentence (null when none).</summary>
    public (bool Active, string? UserCode, string? VerificationUrl, string? Message) State()
    {
        lock (_lock)
            return _flow is { } f ? (true, f.UserCode, f.VerificationUrl, null) : (false, null, null, _message);
    }

    /// <summary>The background polling of the sign-in in progress (completed when none): for tests.</summary>
    public Task Polling
    {
        get { lock (_lock) return _flow?.Polling ?? Task.CompletedTask; }
    }

    /// <summary>Sets (or clears) the sentence the status shows after a sign-in, a sign-out or the cloud's sign-out.</summary>
    public void Note(string? message)
    {
        lock (_lock) _message = message;
    }

    /// <summary>
    /// Starts a sign-in on <paramref name="link"/> (one in progress is cancelled first) and polls for its token in the
    /// background. Throws <see cref="YawbleCloudRefusal"/> when the site cannot be reached or refuses.
    /// </summary>
    public async Task<YawbleCloudSignInStart> StartAsync(YawbleCloudLink link, CancellationToken ct)
    {
        Cancel();
        JsonObject body;
        try
        {
            using var response = await _http.PostAsJsonAsync(link.Api("api/agent/device/start"),
                new JsonObject { ["computerId"] = link.ComputerId, ["computerName"] = link.ComputerName }, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var (_, message) = await ErrorOf(response, ct).ConfigureAwait(false);
                throw response.StatusCode == HttpStatusCode.TooManyRequests
                    ? new YawbleCloudRefusal("slow_down", Plain(message) ?? "Too many sign-in attempts. Wait a few minutes and try again.")
                    : new YawbleCloudRefusal("cloud_refused", $"Yawble Cloud refused to start the sign-in ({(int)response.StatusCode})");
            }
            body = await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false)
                   ?? throw new YawbleCloudRefusal("cloud_refused", "Yawble Cloud's answer to the sign-in was empty");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new YawbleCloudRefusal("cloud_refused", "Yawble Cloud's answer to the sign-in could not be read");
        }
        catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new YawbleCloudRefusal("cloud_unreachable", $"Yawble Cloud could not be reached at {link.Root.Host}: {e.Message}");
        }

        var deviceCode = Str(body, "deviceCode");
        var userCode = Str(body, "userCode");
        if (deviceCode is not { Length: > 0 and <= 100 } || deviceCode.Any(c => c is <= ' ' or > '~')
            || userCode is not { Length: > 0 and <= 32 } || !userCode.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            throw new YawbleCloudRefusal("cloud_refused", "Yawble Cloud's answer to the sign-in had no usable code");
        var interval = Seconds(body, "interval", DefaultInterval, TimeSpan.FromSeconds(1), MaxInterval);
        var life = Seconds(body, "expiresIn", DefaultLife, TimeSpan.FromSeconds(1), MaxLife);
        var page = PageOf(link, Str(body, "verificationUriComplete"), userCode) ?? PageOf(link, Str(body, "verificationUri"), userCode)
                   ?? new Uri(link.Root, $"agent/link?code={Uri.EscapeDataString(userCode)}").AbsoluteUri;
        var flow = new Flow(link, userCode, page, _clock.GetUtcNow() + life);
        lock (_lock)
        {
            _flow?.Cts.Cancel();
            _flow = flow;
            _message = null;
            flow.Polling = Task.Run(() => PollAsync(flow, deviceCode, interval), CancellationToken.None);
        }
        _log?.Invoke($"Yawble Agent: sign-in to Yawble Cloud at {link.Root.Host} started; waiting for the browser");
        return new YawbleCloudSignInStart(flow.UserCode, flow.VerificationUrl, flow.ExpiresAt);
    }

    /// <summary>Stops the sign-in in progress (its polling ends; a token that comes later is not kept). Nothing else changes.</summary>
    public void Cancel()
    {
        lock (_lock)
        {
            if (_flow is not { } f) return;
            f.Cts.Cancel();
            _flow = null;
            _message = null;
        }
    }

    private async Task PollAsync(Flow flow, string deviceCode, TimeSpan interval)
    {
        var ct = flow.Cts.Token;
        try
        {
            while (true)
            {
                await _delay(interval, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (_clock.GetUtcNow() >= flow.ExpiresAt)
                {
                    End(flow, Expired);
                    return;
                }
                HttpResponseMessage response;
                try
                {
                    response = await _http.PostAsJsonAsync(flow.Link.Api("api/agent/device/token"), new JsonObject { ["deviceCode"] = deviceCode }, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested)
                {
                    // The site did not answer this time: ask again at the next interval, until the code expires.
                    _log?.Invoke($"Yawble Agent: Yawble Cloud sign-in check failed, trying again: {e.Message}");
                    continue;
                }
                using (response)
                {
                    switch ((int)response.StatusCode)
                    {
                        case 200:
                            await Approved(flow, response, ct).ConfigureAwait(false);
                            return;
                        case 428:
                            continue;
                        case 429:
                            interval = interval + SlowDownStep > MaxInterval ? MaxInterval : interval + SlowDownStep;
                            continue;
                        case 403:
                            End(flow, Denied);
                            return;
                        case 400:
                            End(flow, Expired);
                            return;
                        case >= 500:
                            continue;
                        default:
                            End(flow, $"Yawble Cloud refused the sign-in ({(int)response.StatusCode}): sign in again");
                            return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled, or replaced by a newer sign-in: that one owns the state now.
        }
        catch (Exception e)
        {
            _log?.Invoke($"Yawble Agent: Yawble Cloud sign-in stopped: {e.GetType().Name}");
            End(flow, $"The sign-in to Yawble Cloud stopped ({e.GetType().Name}): sign in again");
        }
    }

    private async Task Approved(Flow flow, HttpResponseMessage response, CancellationToken ct)
    {
        string? token = null;
        try
        {
            token = Str(await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false), "token");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
        }
        if (!YawbleCloudTokenShape.IsUsable(token))
        {
            End(flow, BadToken);
            return;
        }
        lock (_lock)
        {
            if (!ReferenceEquals(_flow, flow) || ct.IsCancellationRequested) return;
            if (_currentLink() is not { } now || now.Root != flow.Link.Root || now.ComputerId != flow.Link.ComputerId)
            {
                _flow = null;
                _message = LinkChanged;
                return;
            }
            _store(flow.Link, token!);
            _flow = null;
            _message = null;
        }
        _log?.Invoke($"Yawble Agent: signed in to Yawble Cloud at {flow.Link.Root.Host}");
    }

    private void End(Flow flow, string message)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_flow, flow)) return;
            _flow = null;
            _message = message;
        }
        _log?.Invoke($"Yawble Agent: Yawble Cloud sign-in ended: {message}");
    }

    /// <summary>The page the person opens, when the site named one on its own host; otherwise null (the app's own is used).</summary>
    private static string? PageOf(YawbleCloudLink link, string? url, string userCode)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var page)) return null;
        if (page.Scheme != Uri.UriSchemeHttps && !(page.Scheme == Uri.UriSchemeHttp && page.IsLoopback)) return null;
        if (!string.Equals(page.Host, link.Root.Host, StringComparison.OrdinalIgnoreCase) || page.UserInfo.Length > 0) return null;
        return page.Query.Length == 0 ? new Uri(page.GetLeftPart(UriPartial.Path) + $"?code={Uri.EscapeDataString(userCode)}").AbsoluteUri : page.AbsoluteUri;
    }

    private static string? Str(JsonObject? o, string name) =>
        o?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static TimeSpan Seconds(JsonObject o, string name, TimeSpan fallback, TimeSpan min, TimeSpan max)
    {
        if (o[name] is not JsonValue v || !v.TryGetValue<double>(out var n) || double.IsNaN(n) || n <= 0) return fallback;
        var t = n >= max.TotalSeconds ? max : TimeSpan.FromSeconds(n);
        return t < min ? min : t;
    }

    /// <summary>A refusal's {error, message} from the site (either may be missing).</summary>
    internal static async Task<(string? Code, string? Message)> ErrorOf(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var o = await response.Content.ReadFromJsonAsync<JsonObject>(ct).ConfigureAwait(false);
            return (Str(o, "error"), Str(o, "message"));
        }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException)
        {
            return (null, null);
        }
    }

    /// <summary>A sentence from the site as the app shows it: one line, printable, at most 300 characters; null when empty.</summary>
    public static string? Plain(string? text)
    {
        if (text is null) return null;
        var line = new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        line = System.Text.RegularExpressions.Regex.Replace(line, @"\s{2,}", " ");
        line = System.Text.RegularExpressions.Regex.Replace(line, @"yat_\S*", "yat_<redacted>");
        if (line.Length > 300) line = line[..299] + "…";
        return line.Length == 0 ? null : line;
    }
}
