namespace Yawble.Core.Credentials;

/// <summary>
/// Where a Yawble Agent run's model calls go: ONE upstream, a base URL and the credential the gateway puts on each request
/// there (never anywhere else). <see cref="ToString"/> never shows the value.
/// </summary>
/// <param name="BaseUrl">The endpoint's base URL (https, normalised by <see cref="AgentModelEndpoint.Parse"/>).</param>
/// <param name="Header">The request header the credential goes in.</param>
/// <param name="Value">The credential itself: only the gateway reads it, per request.</param>
/// <param name="Kind">Plain words for the gateway log ("bearer (Yawble Cloud)"), never the value.</param>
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
/// Yawble Agent's one model source, the Yawble Cloud model proxy: {link site}/api/agent/openai/v1 with the agent token the
/// device flow gave as Authorization: Bearer. Refused with a sentence when this computer is not linked to Yawble Cloud, or
/// Yawble Agent is not signed in there (or the token was given by another site than the one linked now). Read at every
/// request, so a sign-in or sign-out reaches running agents without a restart.
/// </summary>
public sealed class YawbleCloudModelSource(YawbleAgentModel model)
{
    /// <summary>The header the proxy reads the agent token from.</summary>
    public const string Header = "Authorization";

    public AgentModelResolution Resolve()
    {
        if (model.Link() is not { } link) return AgentModelResolution.Refused(YawbleAgentModel.NotLinked);
        if (model.TokenFor(link) is not { } token) return AgentModelResolution.Refused(YawbleAgentModel.CloudNotSignedIn);
        if (link.Root.Scheme != Uri.UriSchemeHttps) return AgentModelResolution.Refused(YawbleAgentModel.CloudNotHttps);
        return new(new AgentModelUpstream(link.ProxyBase, Header, "Bearer " + token, Gateway.RunGateway.YawbleCloudKind), null);
    }
}

/// <summary>
/// Yawble Agent's model upstream on this computer: Yawble Cloud only (the model proxy of the site this computer is linked to,
/// with the agent token its sign-in gave, kept in the credential store and never in a run's files), and the presence-only
/// status. One instance serves the gateway, the launcher and the screens: the cloud's last refusal and a sign-in in progress
/// are kept in memory here.
/// </summary>
public sealed class YawbleAgentModel : IYawbleCloudCalls
{
    /// <summary>The one model source, as credentials.status names it (its <c>mode</c>).</summary>
    public const string YawbleCloud = "yawbleCloud";

    /// <summary>What hiring, a run and the status say when this computer is not linked to Yawble Cloud.</summary>
    public const string NotLinked = "Link this computer to Yawble Cloud in Settings → Cloud Link, then sign in to use Yawble Agent.";

    /// <summary>What hiring, a run and the status say when this computer is linked but Yawble Agent is not signed in there.</summary>
    public const string CloudNotSignedIn = "Sign in to Yawble Cloud in Settings → Agents → Yawble Agent to use Yawble Agent.";

    /// <summary>credentials.setMode for yawble-agent, credentials.setYawbleAgentKey and credentials.remove yawbleAgentKey (bad_params).</summary>
    public const string CloudOnly = "Yawble Agent uses Yawble Cloud only";

    /// <summary>A gateway with no Yawble Agent model wired (a core or test that has none).</summary>
    public const string NoModelSource = "Yawble Agent's model source is not available in this core";

    /// <summary>
    /// The credential store entries an older app kept for Yawble Agent's own endpoint and key and its source switch; deleted at
    /// core start (<see cref="RemoveRetiredOwnKey"/>).
    /// </summary>
    public static IReadOnlyList<string> RetiredStoreKeys { get; } = ["yawble-agent.api-key", "yawble-agent.base-url", "yawble-agent.mode"];

    public const string CloudNotHttps =
        "the Yawble Cloud site this computer is linked to is not https, so Yawble Agent's model calls cannot go there";

    /// <summary>What the status says after Yawble Cloud answered a call with 401 signed_out.</summary>
    public const string CloudSignedOutSentence =
        "Yawble Cloud signed Yawble Agent out on this computer: sign in again in Settings → Agents → Yawble Agent";

    /// <summary>credentials.startYawbleCloudSignIn's refusal (not_linked).</summary>
    public const string LinkFirst = "link this computer to Yawble Cloud first";

    private readonly CredentialService _credentials;
    private readonly YawbleCloudModelSource _source;
    private readonly Lock _lock = new();
    private (string Code, string Sentence)? _refusal;

    public YawbleAgentModel(CredentialService credentials, HttpMessageHandler? cloudHandler = null,
        TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null)
    {
        _credentials = credentials;
        _source = new YawbleCloudModelSource(this);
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

    /// <summary>The source runs use: always "yawbleCloud".</summary>
    public string Mode => YawbleCloud;

    /// <summary>
    /// Why Yawble Agent cannot be hired or run on this computer now, as one sentence for the person: <see cref="NotLinked"/>,
    /// <see cref="CloudNotSignedIn"/>, or null when this computer is linked and Yawble Agent is signed in there.
    /// </summary>
    public string? NotReady() => Link() is not { } link ? NotLinked : TokenFor(link) is null ? CloudNotSignedIn : null;

    /// <summary>
    /// The status's sentence for a Yawble Cloud state (<see cref="CloudStatus"/>): not linked, or linked and not signed in
    /// (a sign-in in progress included); null once signed in.
    /// </summary>
    public static string? StatusMessage(string cloudState) => cloudState switch
    {
        "notLinked" => NotLinked,
        "notSignedIn" or "signingIn" => CloudNotSignedIn,
        _ => null,
    };

    /// <summary>
    /// Deletes what an older app kept for Yawble Agent's own endpoint and key (and its source switch) from the credential
    /// store. Returns the entries that were there (their names, never a value); none on every start after the first.
    /// </summary>
    public IReadOnlyList<string> RemoveRetiredOwnKey()
    {
        var removed = new List<string>();
        foreach (var key in RetiredStoreKeys)
            if (_credentials.Store.Delete(key)) removed.Add(key);
        return removed;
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
    /// best effort), then drops the token; Yawble Agent cannot run until it signs in again. True when a token was kept.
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
        lock (_lock) _refusal = null;
        CloudSignIn.Note(null);
        return had;
    }

    /// <summary>
    /// Yawble Cloud answered a model call with 401 signed_out (the gateway calls this): the token is dead for good (no
    /// refresh route), so it is dropped and the status says to sign in again; the next run is refused with
    /// <see cref="CloudNotSignedIn"/> instead of trying the dead token.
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

    /// <summary>The Yawble Cloud upstream, read now.</summary>
    public AgentModelResolution Resolve() => _source.Resolve();
}
