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
            return AgentModelResolution.Refused($"the Yawble Agent endpoint in Settings cannot be used ({why}): enter it again in Settings → Model credentials");
        return new(new AgentModelUpstream(baseUrl!, Header, key, "api-key (own key)"), null);
    }
}

/// <summary>
/// The Yawble Cloud model proxy (signed-in mode). Its URL, auth and usage answer are not defined yet, so it never resolves:
/// choosing it gives <see cref="YawbleAgentModel.CloudNotAvailable"/>, never a run.
/// </summary>
public sealed class YawbleCloudModelSource : IAgentModelSource
{
    public string Id => YawbleAgentModel.YawbleCloud;

    public AgentModelResolution Resolve() => AgentModelResolution.Refused(YawbleAgentModel.CloudNotAvailable);
}

/// <summary>
/// Yawble Agent's model upstream on this computer: which source is in use (own key; the Yawble Cloud proxy is refused until it
/// exists), the own endpoint and key kept in the credential store (never in a run's files), and the presence-only status.
/// </summary>
public sealed class YawbleAgentModel
{
    public const string OwnKey = "ownKey";
    public const string YawbleCloud = "yawbleCloud";

    public const string NotConfigured =
        "Yawble Agent has no model endpoint: add your endpoint's base URL and key in Settings → Model credentials (Yawble Agent)";

    public const string CloudNotAvailable = "Yawble Cloud model proxy not available yet";

    private readonly CredentialService _credentials;
    private readonly IReadOnlyDictionary<string, IAgentModelSource> _sources;

    public YawbleAgentModel(CredentialService credentials, IEnumerable<IAgentModelSource>? sources = null)
    {
        _credentials = credentials;
        _sources = (sources ?? [new OwnKeyModelSource(credentials), new YawbleCloudModelSource()]).ToDictionary(s => s.Id, StringComparer.Ordinal);
    }

    /// <summary>The source runs use: the own key (the only one that can run today).</summary>
    public string Mode => OwnKey;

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
