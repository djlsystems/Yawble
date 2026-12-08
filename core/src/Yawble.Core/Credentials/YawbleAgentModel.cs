namespace Yawble.Core.Credentials;

/// <summary>
/// Where a Yawble Agent run's model calls go: ONE upstream, a base URL and the credential the gateway puts on each request
/// there (never anywhere else). <see cref="ToString"/> never shows the value.
/// </summary>
/// <param name="BaseUrl">The endpoint's base URL (https, normalised by <see cref="AgentModelEndpoint.Parse"/>).</param>
/// <param name="Header">The request header the credential goes in.</param>
/// <param name="Value">The credential itself: only the gateway reads it, per request.</param>
/// <param name="Kind">Plain words for the gateway log ("api-key (own key)"), never the value.</param>
public sealed record AgentModelUpstream(Uri BaseUrl, string Header, string Value, string Kind)
{
    /// <summary>The upstream URL for a request path the CLI sent to the gateway's host: the base URL's path, then that path.</summary>
    public Uri Target(string pathAndQuery) => new(BaseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/') + pathAndQuery);

    public override string ToString() => $"{BaseUrl} ({Kind} <redacted>)";
}

/// <summary>A source's answer: the upstream, or why there is none (a sentence for the person, never a value).</summary>
public sealed record AgentModelResolution(AgentModelUpstream? Upstream, string? Problem)
{
    public static AgentModelResolution Refused(string problem) => new(null, problem);
}

/// <summary>
/// One way of filling the upstream's credential (the seam): the person's own endpoint and key today; the Yawble Cloud model
/// proxy (a URL of its own and the desktop's Yawble Cloud sign-in) is a second source behind the same gateway path.
/// </summary>
public interface IAgentModelSource
{
    /// <summary>"ownKey" or "yawbleCloud" (<see cref="YawbleAgentModel"/>).</summary>
    string Id { get; }

    /// <summary>Read now, at every request (a key changed in Settings reaches running agents without a restart).</summary>
    AgentModelResolution Resolve();
}

/// <summary>The person's own OpenAI-compatible (or Azure AI Foundry) endpoint and key, from the app's credential store.</summary>
public sealed class OwnKeyModelSource(CredentialService credentials) : IAgentModelSource
{
    public string Id => YawbleAgentModel.OwnKey;

    /// <summary>yawble-agent sends its key as "api-key" (Azure AI Foundry's header); the gateway sends the real key the same way.</summary>
    public const string Header = "api-key";

    public AgentModelResolution Resolve()
    {
        var url = credentials.Get(CredentialSlot.YawbleAgentBaseUrl);
        var key = credentials.Get(CredentialSlot.YawbleAgentApiKey);
        if (url is null || key is null) return AgentModelResolution.Refused(YawbleAgentModel.NotConfigured);
        if (AgentModelEndpoint.Parse(url, out var baseUrl) is { } why)
            return AgentModelResolution.Refused($"the Yawble Agent endpoint in Settings cannot be used ({why}): enter it again in Settings → Agents → Yawble Agent");
        return new(new AgentModelUpstream(baseUrl!, Header, key, "api-key (own key)"), null);
    }
}

/// <summary>
/// The Yawble Cloud model proxy (signed-in mode): {link site}/api/agent/openai/v1 with the agent token the device flow gave
/// as Authorization: Bearer. Refused with a sentence when this computer is not linked to Yawble Cloud, or Yawble Agent is not
/// signed in there (or the token was given by another site than the one linked now).
/// </summary>
public sealed class YawbleCloudModelSource(YawbleAgentModel model) : IAgentModelSource
{
    public string Id => YawbleAgentModel.YawbleCloud;

    /// <summary>The header the proxy reads the agent token from.</summary>
    public const string Header = "Authorization";

    public AgentModelResolution Resolve()
    {
        if (model.Link() is not { } link) return AgentModelResolution.Refused(YawbleAgentModel.NotLinked);
        if (model.TokenFor(link) is not { } token) return AgentModelResolution.Refused(YawbleAgentModel.CloudNotSignedIn);
        if (link.Root.Scheme != Uri.UriSchemeHttps) return AgentModelResolution.Refused(YawbleAgentModel.CloudNotHttps);
        return new(new AgentModelUpstream(link.ProxyBase, Header, "Bearer " + token, "bearer (Yawble Cloud)"), null);
    }
}

/// <summary>
/// Yawble Agent's model upstream on this computer: which source is in use ("ownKey" or "yawbleCloud", kept in the credential
/// store), the own endpoint and key, the Yawble Cloud sign-in (its token in the credential store, never in a run's files), and
/// the presence-only status. One instance serves the gateway, the launcher and the screens: the cloud's last refusal and a
/// sign-in in progress are kept in memory here.
/// </summary>
public sealed class YawbleAgentModel : IYawbleCloudCalls
{
    public const string OwnKey = "ownKey";
    public const string YawbleCloud = "yawbleCloud";

    public const string NotConfigured =
        "Yawble Agent has no model endpoint: add your endpoint's base URL and key in Settings → Agents → Yawble Agent";

    public const string NotLinked = "this computer is not linked to Yawble Cloud: link it in Settings → Yawble Cloud";

    public const string CloudNotSignedIn = "Yawble Agent is not signed in to Yawble Cloud: sign in in Settings → Agents → Yawble Agent";

    public const string CloudNotHttps =
        "the Yawble Cloud site this computer is linked to is not https, so Yawble Agent's model calls cannot go there";

    /// <summary>What the status says after Yawble Cloud answered a call with 401 signed_out.</summary>
    public const string CloudSignedOutSentence =
        "Yawble Cloud signed Yawble Agent out on this computer: sign in again in Settings → Agents → Yawble Agent";

    /// <summary>setMode yawbleCloud refusals.</summary>
    public const string LinkFirst = "link this computer to Yawble Cloud first";

    public const string SignInFirst = "sign in to Yawble Cloud for Yawble Agent first";

    private readonly CredentialService _credentials;
    private readonly IReadOnlyDictionary<string, IAgentModelSource> _sources;
    private readonly Lock _lock = new();
    private (string Code, string Sentence)? _refusal;

    public YawbleAgentModel(CredentialService credentials, IEnumerable<IAgentModelSource>? sources = null, HttpMessageHandler? cloudHandler = null,
        TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null)
    {
        _credentials = credentials;
        _sources = (sources ?? [new OwnKeyModelSource(credentials), new YawbleCloudModelSource(this)]).ToDictionary(s => s.Id, StringComparer.Ordinal);
        Log = log;
        CloudSignIn = new YawbleCloudSignIn(Link, KeepToken, cloudHandler, clock, delay, line => Log?.Invoke(line));
    }

    /// <summary>Lines for the core's log (never a token).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>The Cloud Link this computer is attached to now, or null (set by the host once the Cloud Link exists).</summary>
    public Func<YawbleCloudLink?> CloudLink { get; set; } = () => null;

    /// <summary>The device-flow sign-in (its state is in memory only).</summary>
    public YawbleCloudSignIn CloudSignIn { get; }

    /// <summary><see cref="CloudLink"/>, or null when it cannot be read.</summary>
    public YawbleCloudLink? Link()
    {
        try
        {
            return CloudLink();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>The source runs use: "yawbleCloud" when the person chose it, otherwise "ownKey".</summary>
    public string Mode => _credentials.Get(CredentialSlot.YawbleAgentMode) == YawbleCloud ? YawbleCloud : OwnKey;

    /// <summary>
    /// Chooses the source runs use. "yawbleCloud" needs this computer linked and Yawble Agent signed in there; "ownKey" needs
    /// the own endpoint and key. Throws <see cref="YawbleCloudRefusal"/> (not_linked, not_signed_in, not_connected, bad_mode).
    /// </summary>
    public void UseMode(string mode)
    {
        switch (mode)
        {
            case OwnKey:
                if (!OwnKeyStatus().Configured) throw new YawbleCloudRefusal("not_connected", "add your endpoint and key before switching to it");
                _credentials.Clear(CredentialSlot.YawbleAgentMode);
                break;
            case YawbleCloud:
                if (Link() is not { } link) throw new YawbleCloudRefusal("not_linked", LinkFirst);
                if (TokenFor(link) is null) throw new YawbleCloudRefusal("not_signed_in", SignInFirst);
                _credentials.Set(CredentialSlot.YawbleAgentMode, YawbleCloud);
                break;
            default:
                throw new YawbleCloudRefusal("bad_mode", $"'{mode}' is not a credential mode of yawble-agent");
        }
    }

    /// <summary>The stored agent token when it was given by <paramref name="link"/>'s site and is well formed; otherwise null.</summary>
    internal string? TokenFor(YawbleCloudLink link)
    {
        var token = _credentials.Get(CredentialSlot.YawbleCloudAgentToken);
        if (!YawbleCloudTokenShape.IsUsable(token)) return null;
        var site = _credentials.Get(CredentialSlot.YawbleCloudAgentSite);
        return site is not null && string.Equals(site, link.Root.AbsoluteUri, StringComparison.Ordinal) ? token : null;
    }

    /// <summary>Whether a token is kept for the Cloud Link as it is now.</summary>
    public bool CloudSignedIn => Link() is { } link && TokenFor(link) is not null;

    private void KeepToken(YawbleCloudLink link, string token)
    {
        _credentials.Set(CredentialSlot.YawbleCloudAgentToken, token);
        _credentials.Set(CredentialSlot.YawbleCloudAgentSite, link.Root.AbsoluteUri);
        lock (_lock) _refusal = null;
    }

    /// <summary>Starts the device-flow sign-in on the linked site. Throws <see cref="YawbleCloudRefusal"/> (not_linked first).</summary>
    public Task<YawbleCloudSignInStart> StartCloudSignInAsync(CancellationToken ct) =>
        Link() is { } link ? CloudSignIn.StartAsync(link, ct) : throw new YawbleCloudRefusal("not_linked", LinkFirst);

    /// <summary>Stops a sign-in in progress.</summary>
    public void CancelCloudSignIn() => CloudSignIn.Cancel();

    /// <summary>
    /// Signs Yawble Agent out of Yawble Cloud on this computer: tells the site that gave the token (POST /api/agent/signout,
    /// best effort), then drops the token; runs go back to the own key. True when a token was kept.
    /// </summary>
    public async Task<bool> SignOutOfCloudAsync(CancellationToken ct)
    {
        CloudSignIn.Cancel();
        var token = _credentials.Get(CredentialSlot.YawbleCloudAgentToken);
        var site = _credentials.Get(CredentialSlot.YawbleCloudAgentSite);
        if (token is not null && YawbleCloudTokenShape.IsUsable(token) && site is not null && Uri.TryCreate(site, UriKind.Absolute, out var root))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "api/agent/signout"));
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                using var _ = await CloudSignIn.Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or InvalidOperationException)
            {
                Log?.Invoke($"Yawble Agent: Yawble Cloud was not told about the sign-out ({e.GetType().Name}); the token is dropped here");
            }
        }
        var had = _credentials.Clear(CredentialSlot.YawbleCloudAgentToken);
        _credentials.Clear(CredentialSlot.YawbleCloudAgentSite);
        _credentials.Clear(CredentialSlot.YawbleAgentMode);
        lock (_lock) _refusal = null;
        CloudSignIn.Note(null);
        return had;
    }

    /// <summary>
    /// Yawble Cloud answered a model call with 401 signed_out (the gateway calls this): the token is dead for good (no
    /// refresh route), so it is dropped and the status says to sign in again. The chosen source stays, so the next run is
    /// refused with <see cref="CloudNotSignedIn"/> instead of trying the dead token.
    /// </summary>
    public void CloudSignedOut()
    {
        var had = _credentials.Clear(CredentialSlot.YawbleCloudAgentToken);
        _credentials.Clear(CredentialSlot.YawbleCloudAgentSite);
        lock (_lock) _refusal = null;
        CloudSignIn.Note(CloudSignedOutSentence);
        if (had) Log?.Invoke("Yawble Agent: Yawble Cloud signed this computer out; the token was dropped");
    }

    /// <summary>
    /// Yawble Cloud refused a model call for credit, plan or a limit (the gateway calls this): the code and its one plain
    /// sentence are shown in the status until the next call that goes through. In memory only.
    /// </summary>
    public void NoteCloudRefusal(string code, string sentence)
    {
        var plain = YawbleCloudSignIn.Plain(sentence) ?? $"Yawble Cloud refused the model call ({YawbleCloudSignIn.Plain(code) ?? "refused"})";
        lock (_lock) _refusal = (YawbleCloudSignIn.Plain(code) ?? "refused", plain);
    }

    /// <summary>A model call through Yawble Cloud went through (the gateway calls this): the last refusal is cleared.</summary>
    public void CloudCallOk()
    {
        lock (_lock) _refusal = null;
    }

    /// <summary>The last refusal noted (<see cref="NoteCloudRefusal"/>), or null.</summary>
    public (string Code, string Sentence)? CloudRefusal
    {
        get { lock (_lock) return _refusal; }
    }

    /// <summary>
    /// The Yawble Cloud part of the status: State "notLinked", "notSignedIn", "signingIn", "signedIn" or "refused" (signed in,
    /// but the last call was refused: Message is its sentence). Never the token, a prefix or a hash.
    /// </summary>
    public (string State, string? Message, string? UserCode, string? VerificationUrl, string? SiteHost) CloudStatus()
    {
        if (Link() is not { } link) return ("notLinked", null, null, null, null);
        var host = link.Root.Host;
        var (active, userCode, page, message) = CloudSignIn.State();
        if (active) return ("signingIn", null, userCode, page, host);
        if (TokenFor(link) is not null)
            return CloudRefusal is { } r ? ("refused", r.Sentence, null, null, host) : ("signedIn", null, null, null, host);
        return ("notSignedIn", message, null, null, host);
    }

    /// <summary>The upstream for the source in use, read now.</summary>
    public AgentModelResolution Resolve() => Resolve(Mode);

    /// <summary>The upstream a named source gives (an unknown name, or a source not wired, is refused).</summary>
    public AgentModelResolution Resolve(string mode) =>
        _sources.TryGetValue(mode, out var source) ? source.Resolve() : AgentModelResolution.Refused($"'{mode}' is not a model source of Yawble Agent");

    /// <summary>Stores the own endpoint (normalised) and key. Throws <see cref="ArgumentException"/> with the reason.</summary>
    public void SetOwnKey(string? baseUrl, string? key)
    {
        if (AgentModelEndpoint.Parse(baseUrl, out var url) is { } why) throw new ArgumentException(why, nameof(baseUrl));
        _credentials.Set(CredentialSlot.YawbleAgentBaseUrl, url!.AbsoluteUri.TrimEnd('/'));
        _credentials.Set(CredentialSlot.YawbleAgentApiKey, key!);
    }

    /// <summary>Removes the own endpoint and key; true when either was there.</summary>
    public bool RemoveOwnKey()
    {
        var key = _credentials.Clear(CredentialSlot.YawbleAgentApiKey);
        var url = _credentials.Clear(CredentialSlot.YawbleAgentBaseUrl);
        return key || url;
    }

    /// <summary>Whether the own key is stored, and its endpoint's host (never the key, never the full URL's path).</summary>
    public (bool Configured, string? EndpointHost, bool KeyPresent) OwnKeyStatus()
    {
        var key = _credentials.Get(CredentialSlot.YawbleAgentApiKey) is not null;
        var stored = _credentials.Get(CredentialSlot.YawbleAgentBaseUrl);
        var host = stored is not null && AgentModelEndpoint.Parse(stored, out var url) is null ? url!.Host : null;
        return (key && host is not null, host, key);
    }
}

/// <summary>
/// The own endpoint's base URL as the app accepts it: one line, https on port 443, a DNS host name of ASCII letters, digits,
/// '-' and '.' with at least two labels (no IP address, no localhost, no app-reserved name), no user info, query or
/// fragment. Normalised: the host in lower case without a trailing dot, the path without a trailing '/'.
/// </summary>
public static class AgentModelEndpoint
{
    public const int MaxLength = 2048;

    /// <summary>Null when <paramref name="text"/> is a usable base URL (<paramref name="url"/> set); otherwise why not.</summary>
    public static string? Parse(string? text, out Uri? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(text)) return "enter the endpoint's base URL (https://...)";
        var t = text.Trim();
        if (t.Length > MaxLength) return $"the URL is longer than {MaxLength} characters";
        if (t.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) return "the URL must be one line with no spaces or control characters";
        if (t.Any(c => c > '~')) return "the URL must be plain ASCII (a look-alike letter is refused)";
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri)) return "that is not a URL";
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)) return "the endpoint must be https://";
        if (uri.UserInfo.Length > 0 || t.IndexOf('@', 8) >= 0) return "the URL must not carry a user name or password";
        if (uri.Query.Length > 0 || uri.Fragment.Length > 0 || t.Contains('?') || t.Contains('#')) return "the URL must not have a ?query or #fragment";
        if (uri.HostNameType != UriHostNameType.Dns) return "the endpoint must be a host name, not an IP address";
        if (!uri.IsDefaultPort) return "the endpoint must use https's own port (443)";
        var host = uri.Host.TrimEnd('.').ToLowerInvariant();
        var labels = host.Split('.');
        if (labels.Length < 2 || labels.Any(l => l.Length is 0 or > 63 || l.StartsWith('-') || l.EndsWith('-')
                || !l.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            return "the endpoint's host name is not a plain DNS name (letters, digits, '-' and '.', at least two labels)";
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host == Policy.FloorRules.ReservedSuffix || host.EndsWith("." + Policy.FloorRules.ReservedSuffix, StringComparison.Ordinal))
            return "the endpoint cannot be this computer or one of the app's own names";
        var path = uri.AbsolutePath.TrimEnd('/');
        url = new Uri($"https://{host}{path}");
        return null;
    }
}
