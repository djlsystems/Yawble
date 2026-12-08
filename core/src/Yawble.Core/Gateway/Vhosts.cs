namespace Yawble.Core.Gateway;

/// <summary>
/// The *.yawble.internal names the gateway serves. The CLI never resolves them: it sends an
/// absolute-form request to the injected HTTP_PROXY, which is this gateway.
/// </summary>
public static class Vhosts
{
    public const string Bus = "bus.yawble.internal";

    /// <summary>Claude Code (both modes) → https://api.anthropic.com.</summary>
    public const string Model = "model.yawble.internal";

    /// <summary>Grok in login mode → https://cli-chat-proxy.grok.com, with the session from the host Grok home.</summary>
    public const string Grok = "grok.yawble.internal";

    /// <summary>Grok with the xAI API key fallback → https://api.x.ai.</summary>
    public const string Xai = "xai.yawble.internal";

    /// <summary>GitHub Copilot with its sign-in held by the gateway → https://api.githubcopilot.com.</summary>
    public const string Copilot = "copilot.yawble.internal";

    /// <summary>Codex with its sign-in held by the gateway → https://chatgpt.com (ChatGPT's backend API).</summary>
    public const string Codex = "codex.yawble.internal";

    /// <summary>
    /// Yawble Agent's model calls → the ONE upstream its model source names (the linked site's Yawble Cloud model proxy), read per
    /// request: not in <see cref="ProductionUpstreams"/>, which holds fixed vendor hosts only.
    /// </summary>
    public const string YawbleAgent = "yawble-agent.yawble.internal";

    public static readonly IReadOnlyDictionary<string, Uri> ProductionUpstreams = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase)
    {
        [Model] = new("https://api.anthropic.com"),
        [Grok] = new("https://cli-chat-proxy.grok.com"),
        [Xai] = new("https://api.x.ai"),
        [Copilot] = new("https://api.githubcopilot.com"),
        [Codex] = new("https://chatgpt.com"),
    };

    /// <summary>
    /// Path allowlists per vhost (method, exact path without query). Anything else is 403 and logged, so paths a new
    /// CLI version adds show up in the gateway log.
    /// grok and xai: the account and model paths plus inference (Responses and Chat Completions).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<(string Method, string Path)>> PathAllowlists =
        new Dictionary<string, IReadOnlySet<(string, string)>>(StringComparer.OrdinalIgnoreCase)
        {
            [Model] = new HashSet<(string, string)>
            {
                ("POST", "/v1/messages"), ("POST", "/v1/messages/count_tokens"), ("GET", "/v1/models"), ("HEAD", "/api/hello"),
            },
            [Grok] = new HashSet<(string, string)>
            {
                ("GET", "/"), ("GET", "/v1/user"), ("GET", "/v1/settings"), ("GET", "/v1/models"), ("GET", "/v1/bundle/archive"),
                ("POST", "/v1/responses"), ("POST", "/v1/chat/completions"),
            },
            [Xai] = new HashSet<(string, string)>
            {
                ("GET", "/"), ("GET", "/v1/models"), ("GET", "/v1/api-key"), ("POST", "/v1/responses"), ("POST", "/v1/chat/completions"),
            },
            // Copilot CLI: the account's meta, the GitHub MCP server, the model list, the
            // automatic model choice and the model call (Responses; Chat Completions for older models). Its WebSocket
            // attempt (GET /responses) is refused here, and it falls back to POST.
            [Copilot] = new HashSet<(string, string)>
            {
                ("GET", "/meta"), ("POST", "/mcp/readonly"), ("GET", "/models"), ("POST", "/auto"), ("POST", "/responses"),
                ("POST", "/chat/completions"),
            },
            // codex-cli: the model list, the model call, and the account and settings checks.
            // Not its plugin catalog, its analytics or ChatGPT's MCP server: refused here and logged.
            [Codex] = new HashSet<(string, string)>
            {
                ("GET", "/backend-api/codex/models"), ("POST", "/backend-api/codex/responses"),
                ("GET", "/backend-api/wham/accounts/check"), ("GET", "/backend-api/wham/settings/user"),
            },
            // yawble-agent: the one call it makes to its base URL (OpenAI Chat Completions, streamed). Paths are relative to
            // the upstream's base URL.
            [YawbleAgent] = new HashSet<(string, string)>
            {
                ("POST", "/chat/completions"),
            },
        };

    /// <summary>
    /// The floor: the model vendors' API and sign-in hosts are NEVER reachable by CONNECT, whatever the
    /// policy's allowHosts says. Model traffic goes only through the vhosts, where the gateway holds the credential.
    /// Each entry also covers every host under it. Cursor's API and sign-in hosts (cursor.sh, cursorapi.com) are here
    /// because Grok's sign-in can be a Cursor session: a run reaches Cursor's API through no host, with or without a
    /// token. Cursor's website and docs (cursor.com) are not: a policy may list them like any other host.
    /// </summary>
    public static readonly IReadOnlyList<string> NeverConnect =
    [
        "api.anthropic.com", "platform.claude.com", "claude.ai", "claude.com", "console.anthropic.com", "anthropic.com",
        "api.x.ai", "cli-chat-proxy.grok.com", "code.grok.com", "auth.x.ai", "accounts.x.ai", "grok.com", "x.ai",
        "cursor.sh", "cursorapi.com",
    ];

    /// <summary>
    /// Whether the host is a NeverConnect entry or under one. Case does not matter; a ":port" after a host name and the
    /// trailing dot of a fully qualified name ("cursor.sh.:443") are dropped first, so no such form slips past the list.
    /// </summary>
    public static bool IsNeverConnect(string host)
    {
        var h = host.Trim();
        var colon = h.IndexOf(':');
        if (colon > 0 && colon == h.LastIndexOf(':')) h = h[..colon];
        h = h.TrimEnd('.');
        return NeverConnect.Any(n => h.Equals(n, StringComparison.OrdinalIgnoreCase) || h.EndsWith("." + n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether <paramref name="host"/> is on a run's own never-CONNECT list (<see cref="RunGatewaySpec.NeverConnect"/>): an
    /// exact entry, or "*.domain" for any subdomain. Case and trailing dots do not matter ("API.GITHUB.COM." is api.github.com).
    /// </summary>
    public static bool OnRunFloor(string host, IReadOnlyList<string> neverConnect)
    {
        if (neverConnect.Count == 0) return false;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h.Length == 0) return false;
        foreach (var entry in neverConnect)
        {
            var e = entry.Trim().TrimEnd('.').ToLowerInvariant();
            if (e.StartsWith("*.", StringComparison.Ordinal) ? h.EndsWith(e[1..], StringComparison.Ordinal) : h == e) return true;
        }
        return false;
    }

    /// <summary>
    /// allowHosts matching: an exact host name, or "*.example.com" for any subdomain (not the apex). IP literals
    /// match only if listed literally.
    /// </summary>
    public static bool HostAllowed(string host, IEnumerable<string> allowHosts)
    {
        if (IsNeverConnect(host)) return false;
        foreach (var pattern in allowHosts)
        {
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                if (host.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase) && host.Length > pattern.Length - 1) return true;
            }
            else if (host.Equals(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
