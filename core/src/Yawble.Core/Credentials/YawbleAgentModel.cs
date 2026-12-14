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
/// Yawble Agent's one model source, the Yawble Cloud model proxy of the linked site with the access the Cloud Link gave
/// (<see cref="LinkAgentAccess"/>) as Authorization: Bearer. Refused with a sentence while this computer is not linked, the
/// access is turned off here or by the organization, ended, or not given yet. Read at every request, so an access, a
/// renewal or an end reaches running agents without a restart.
/// </summary>
public sealed class YawbleCloudModelSource(YawbleAgentModel model)
{
    /// <summary>The header the proxy reads the agent token from.</summary>
    public const string Header = "Authorization";

    public AgentModelResolution Resolve()
    {
        if (model.Link() is not { } link) return AgentModelResolution.Refused(YawbleAgentModel.NotLinked);
        if (model.Access.For(link) is not { } access)
            return AgentModelResolution.Refused(model.Access.State(link).Message ?? YawbleAgentModel.Waiting);
        if (link.Root.Scheme != Uri.UriSchemeHttps) return AgentModelResolution.Refused(YawbleAgentModel.CloudNotHttps);
        return new(new AgentModelUpstream(access.Gateway, Header, "Bearer " + access.Token, Gateway.RunGateway.YawbleCloudKind), null);
    }
}

/// <summary>
/// Yawble Agent's model upstream on this computer: Yawble Cloud only (the model proxy of the site this computer is linked to,
/// with the access the Cloud Link gives, held in memory only), and the presence-only status. One instance serves the gateway,
/// the launcher and the screens: the access and the cloud's last refusal are kept in memory here.
/// </summary>
public sealed class YawbleAgentModel : IYawbleCloudCalls
{
    /// <summary>The one model source, as credentials.status names it (its <c>mode</c>).</summary>
    public const string YawbleCloud = "yawbleCloud";

    /// <summary>Not linked: what hiring, a run and the status say.</summary>
    public const string NotLinked = "Connect this computer to Yawble Cloud to use yawble-agent.";

    /// <summary>Turned off by the organization (the site's agent_off), until the organization turns it back on.</summary>
    public const string OrgOff = "yawble-agent is turned off by your organization.";

    /// <summary>The link's "yawble-agent" allowance is off on this computer.</summary>
    public const string LocalOff = "yawble-agent is turned off for this computer in Settings › Cloud Link.";

    /// <summary>Linked and allowed, but no access has come from the site yet.</summary>
    public const string Waiting = "yawble-agent is waiting for its access from Yawble Cloud, which comes over the Cloud Link while this computer is connected.";

    /// <summary>credentials.setMode for yawble-agent, credentials.setYawbleAgentKey and credentials.remove yawbleAgentKey (bad_params).</summary>
    public const string CloudOnly = "Yawble Agent uses Yawble Cloud only";

    /// <summary>A gateway with no Yawble Agent model wired (a core or test that has none).</summary>
    public const string NoModelSource = "Yawble Agent's model source is not available in this core";

    /// <summary>
    /// The credential store entries an older app kept for Yawble Agent: its own endpoint and key, its source switch, and the
    /// device-code sign-in's token and site. Deleted at core start (<see cref="RemoveRetiredOwnKey"/>).
    /// </summary>
    public static IReadOnlyList<string> RetiredStoreKeys { get; } =
        ["yawble-agent.api-key", "yawble-agent.base-url", "yawble-agent.mode", "yawble-agent.cloud-token", "yawble-agent.cloud-site"];

    public const string CloudNotHttps =
        "the Yawble Cloud site this computer is linked to is not https, so Yawble Agent's model calls cannot go there";

    private readonly CredentialService _credentials;
    private readonly YawbleCloudModelSource _source;
    private readonly Lock _lock = new();
    private (string Code, string Sentence)? _refusal;

    public YawbleAgentModel(CredentialService credentials, TimeProvider? clock = null, Action<string>? log = null)
    {
        _credentials = credentials;
        _source = new YawbleCloudModelSource(this);
        Access = new LinkAgentAccess(clock, line => Log?.Invoke(line));
        Log = log;
    }

    /// <summary>Lines for the core's log (never a token).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>The Cloud Link this computer is attached to now, or null (set by the host once the Cloud Link exists).</summary>
    public Func<YawbleCloudLink?> CloudLink { get; set; } = () => null;

    /// <summary>The access the Cloud Link gives (in memory only); the Cloud Link feeds it.</summary>
    public LinkAgentAccess Access { get; }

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
    /// Why Yawble Agent cannot be hired or run on this computer now, as one sentence for the person (the status's), or null
    /// while it holds its access.
    /// </summary>
    public string? NotReady()
    {
        var (state, message, _, _) = CloudStatus();
        return state is "ready" or "refused" ? null : message ?? Waiting;
    }

    /// <summary>
    /// Deletes what an older app kept for Yawble Agent from the credential store (its own endpoint and key, its source
    /// switch, the device-code sign-in). Returns the entries that were there (their names, never a value); none on every
    /// start after the first.
    /// </summary>
    public IReadOnlyList<string> RemoveRetiredOwnKey()
    {
        var removed = new List<string>();
        foreach (var key in RetiredStoreKeys)
            if (_credentials.Store.Delete(key)) removed.Add(key);
        return removed;
    }

    /// <summary>
    /// Yawble Cloud answered a model call with 401 signed_out (the gateway calls this): the token is dropped and the link asks
    /// for a renewal; the status says what the site answers.
    /// </summary>
    public void CloudSignedOut()
    {
        lock (_lock) _refusal = null;
        Access.SignedOut();
    }

    /// <summary>
    /// Yawble Cloud refused a model call for credit, plan or a limit (the gateway calls this): the code and its one plain
    /// sentence are shown in the status until the next call that goes through. In memory only.
    /// </summary>
    public void NoteCloudRefusal(string code, string sentence)
    {
        var plain = YawbleCloudText.Plain(sentence) ?? $"Yawble Cloud refused the model call ({YawbleCloudText.Plain(code) ?? "refused"})";
        lock (_lock) _refusal = (YawbleCloudText.Plain(code) ?? "refused", plain);
    }

    /// <summary>
    /// A model call through Yawble Cloud went through (the gateway calls this): the last refusal is cleared. When that
    /// refusal was the monthly usage limit, <see cref="CloudAvailableAgain"/> is called: the cloud accepts calls again.
    /// </summary>
    public void CloudCallOk()
    {
        bool wasLimited;
        lock (_lock)
        {
            wasLimited = _refusal is { Code: "usage_limit" };
            _refusal = null;
        }
        if (!wasLimited) return;
        try { CloudAvailableAgain?.Invoke(); }
        catch (Exception e) { Log?.Invoke($"Yawble Cloud accepts calls again, but ending the held work failed: {e.GetType().Name}"); }
    }

    /// <summary>Called once when a call goes through after the monthly usage limit refused one (the host ends yawble-agent's holds).</summary>
    public Action? CloudAvailableAgain { get; set; }

    /// <summary>The last refusal noted (<see cref="NoteCloudRefusal"/>), or null.</summary>
    public (string Code, string Sentence)? CloudRefusal
    {
        get { lock (_lock) return _refusal; }
    }

    /// <summary>
    /// The Yawble Cloud part of the status. State: "notLinked", "off" (the allowance is off here), "orgOff" (turned off by
    /// the organization), "ended" (the site ended the access: Message says why), "waiting" (linked and on, no access yet),
    /// "ready", or "refused" (ready, but the last model call was refused: Message is its sentence). Message is null for
    /// ready. SiteHost is the linked site's host and OrgName the organization's name (from the access, else the link's).
    /// Never the token, a prefix or a hash.
    /// </summary>
    public (string State, string? Message, string? SiteHost, string? OrgName) CloudStatus()
    {
        if (Link() is not { } link) return ("notLinked", NotLinked, null, null);
        var host = link.Root.Host;
        var (state, message, org) = Access.State(link);
        org ??= LinkOrgName?.Invoke();
        if (state == "ready" && CloudRefusal is { } r) return ("refused", r.Sentence, host, org);
        return (state, message, host, org);
    }

    /// <summary>The organization's name as the Cloud Link knows it (set by the host), for the status while no access names it.</summary>
    public Func<string?>? LinkOrgName { get; set; }

    /// <summary>The Yawble Cloud upstream, read now.</summary>
    public AgentModelResolution Resolve() => _source.Resolve();
}
