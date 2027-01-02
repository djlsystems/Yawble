using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Yawble.Core.Credentials;

namespace Yawble.Core.Gateway;

/// <summary>The bus side of a run's gateway: one MCP JSON-RPC message in, the reply (or 202 for a notification) out.</summary>
public interface IBusEndpoint
{
    Task<BusReply> HandleAsync(byte[] body, CancellationToken ct);
}

public sealed record BusReply(int Status, string? Json);

/// <summary>
/// One run's gateway: the ONLY endpoint the run's sandbox can reach, set as the sandbox request's
/// runtimeConfig.networkProxy. It serves:
///   bus.yawble.internal/mcp      → this run's MCP tools, identity from the run (never from arguments);
///   model.yawble.internal        → api.anthropic.com, run token swapped for the Claude credential (Bearer or x-api-key);
///   grok.yawble.internal         → cli-chat-proxy.grok.com, run token swapped for the host Grok home's session token;
///                               only Grok models are listed and allowed there (RunGateway.GrokOnly.cs);
///   xai.yawble.internal          → api.x.ai, run token swapped for the xAI API key;
///   yawble-agent.yawble.internal → the ONE upstream Yawble Agent's model source names (the linked site's Yawble Cloud
///                               model proxy), its run token (api-key) swapped for the agent token there and nowhere else;
///   CONNECT host:443          → only with the run token in Proxy-Authorization (407 otherwise; see RunGatewaySpec.ConnectNeedsToken),
///                               and only hosts on the run's allowHosts, never the vendors' API or sign-in hosts.
/// Model requests are checked against a per-vhost path allowlist, forwarded over TLS with every non-hop header
/// (anthropic-beta, anthropic-version, x-xai-token-auth, x-grok-client-*) verbatim, and the response — rate-limit
/// headers included — streams back unbuffered. Every denial is written to the gateway log.
/// </summary>
public sealed partial class RunGateway : IAsyncDisposable
{
    private readonly GatewayHost _host;
    private readonly RunGatewaySpec _spec;
    private readonly IBusEndpoint _bus;
    private readonly IGatewayListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _connections = [];
    private readonly Lock _lock = new();
    private readonly GatewayConnectionLimits.RunSlots _slots;
    private Task? _accept;

    private RunGateway(GatewayHost host, RunGatewaySpec spec, RunToken token, IBusEndpoint bus)
    {
        _host = host;
        _spec = spec;
        _bus = bus;
        Token = token;
        _listener = host.Options.Listener?.Invoke() ?? new LoopbackGatewayListener();
        _slots = host.Connections.ForRun();
    }

    /// <summary>Connections this run's gateway holds open now (each holds a slot until it closes).</summary>
    internal int OpenConnections => _slots.Open;

    public RunToken Token { get; }

    public int Port => _listener.Port;

    /// <summary>
    /// The proxy URL a client of this gateway is given, with the run token as its password
    /// (<see cref="ProxyUrlFor"/>): what a CONNECT must present. It carries the token: it goes into an environment or a
    /// request, never into a log or an error text.
    /// </summary>
    public Uri ProxyUrl => new(ProxyUrlFor(Port, Token.Value));

    /// <summary>The user name in the proxy URL. Any user name is accepted; only the password (the run token) is checked.</summary>
    public const string ProxyUser = "yawble";

    /// <summary>
    /// http://yawble:&lt;run token&gt;@127.0.0.1:&lt;port&gt;. HTTP clients turn the URL's user and password into
    /// <c>Proxy-Authorization: Basic</c> on CONNECT (curl, git, Node, npm, Python, Go, Rust's reqwest; .NET after the 407
    /// challenge). The token is URL-safe (RunTokenRegistry), so it is escaped only for safety and reads back unchanged.
    /// </summary>
    public static string ProxyUrlFor(int port, string token) => $"http://{ProxyUser}:{Uri.EscapeDataString(token)}@127.0.0.1:{port}";

    /// <summary>The proxy URL with no credential in it: what may be shown or logged.</summary>
    public static string WithoutCredentials(string proxyUrl) =>
        Uri.TryCreate(proxyUrl, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0
            ? $"{uri.Scheme}://<redacted>@{uri.Authority}{(uri.AbsolutePath == "/" ? "" : uri.AbsolutePath)}"
            : proxyUrl.Contains('@') ? "<redacted>" : proxyUrl;

    /// <summary>A client connection to this gateway, over its listener (the doctor's self-test).</summary>
    public Task<Stream> OpenClientAsync(CancellationToken ct) => _listener.ConnectAsync(ct);

    internal static RunGateway Start(GatewayHost host, RunGatewaySpec spec, RunToken token, IBusEndpoint bus)
    {
        var gateway = new RunGateway(host, spec, token, bus);
        gateway._listener.Start();
        gateway._accept = Task.Run(gateway.AcceptLoopAsync);
        return gateway;
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Stream client;
            try
            {
                client = await _listener.AcceptAsync(_stop.Token);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (SocketException)
            {
                continue;
            }
            if (_slots.TryTake(out var full) is not { } slot)
            {
                _ = Task.Run(() => RefuseFullAsync(client, full));
                continue;
            }
            var task = Task.Run(async () =>
            {
                // The slot is given back however the connection ends, an exception in the gateway included.
                using (slot) await ServeAsync(client);
            });
            lock (_lock)
            {
                _connections.RemoveAll(t => t.IsCompleted);
                _connections.Add(task);
            }
        }
    }

    /// <summary>
    /// A connection over the run's or the total cap: logged (one row per run and cap, counted), answered 503 without
    /// reading the request, and closed. Bounded in time, so a client that never reads cannot hold it open.
    /// </summary>
    private async Task RefuseFullAsync(Stream client, GatewayConnectionLimits.Full full)
    {
        await using var stream = client;
        var limits = _host.Connections;
        var why = full == GatewayConnectionLimits.Full.Run
            ? $"too many open connections for this run (at most {limits.MaxPerRun})"
            : $"too many open connections through the gateway across all runs (at most {limits.MaxTotal})";
        try
        {
            Write(GatewayEventKinds.ConnectionLimit, false, null, null, null, 503, why);
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            timer.CancelAfter(TimeSpan.FromSeconds(2));
            await HttpWire.RespondAsync(stream, 503, HttpWire.Reason(503), "application/json",
                Encoding.UTF8.GetBytes(Error($"{why}: close some connections or retry shortly")), false, timer.Token, [new("Retry-After", "1")]);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException
                                      or Microsoft.Data.Sqlite.SqliteException)
        {
        }
    }

    private async Task ServeAsync(Stream client)
    {
        await using var stream = client;
        var ct = _stop.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                WireRequest? head;
                try
                {
                    // Every head, the first and each next one on a kept-alive connection, must arrive in time: a client
                    // that connects and sends nothing, or a byte at a time, cannot hold its slot open. Only the head is
                    // timed; a tunnel or a streamed body after it runs on the run's own token.
                    head = await HttpWire.ReadHeadAsync(stream, _host.Options.RequestHeadTimeout, ct);
                }
                catch (WireException e)
                {
                    Write(GatewayEventKinds.BadRequest, false, null, null, null, e.Status, e.Message);
                    await HttpWire.RespondJsonAsync(stream, e.Status, HttpWire.Reason(e.Status), Error(e.Message), false, ct);
                    return;
                }
                if (head is null) return;
                if (head.Method == "CONNECT")
                {
                    await ConnectAsync(stream, head, ct);
                    return; // the connection was a tunnel, or refused and closed
                }
                if (!await HandleAsync(stream, head, ct)) return;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    /// <summary>One non-CONNECT request. Returns whether the connection may be reused.</summary>
    private async Task<bool> HandleAsync(Stream s, WireRequest head, CancellationToken ct)
    {
        string vhost, pathAndQuery;
        var absolute = head.Target.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        var originForm = !absolute && head.Target.StartsWith('/');
        // The host text as sent is checked before anything parses it (Uri may unescape or map it to another name), and
        // before the certificate checks, the floor, the allowlist or any connection see it.
        var rawHost = absolute || originForm ? PlainHttpHost(head.Target, head.Header("Host")) : null;
        if ((absolute || originForm) && rawHost is null)
        {
            const string why = "the host is missing, carries user info or a bad port, or is not plain ASCII letters, digits, '-' and '.' or a bracketed IPv6 literal";
            Write(GatewayEventKinds.BadRequest, true, null, head.Method, Redact(head.Target), 400, why);
            await DrainAndRespondAsync(s, head, 400, why, ct);
            return false;
        }
        if (absolute && Uri.TryCreate(head.Target, UriKind.Absolute, out var uri))
        {
            vhost = uri.Host;
            pathAndQuery = uri.PathAndQuery;
        }
        else if (originForm && rawHost is not null)
        {
            vhost = rawHost;
            pathAndQuery = head.Target;
        }
        else
        {
            Write(GatewayEventKinds.BadRequest, true, null, head.Method, head.Target, 400, "only absolute-form http:// or origin-form requests; https goes by CONNECT");
            await DrainAndRespondAsync(s, head, 400, "this proxy takes http:// absolute-form requests; use CONNECT for https", ct);
            return false;
        }

        if (head.Has("Expect", "100-continue")) await HttpWire.WriteAsync(s, "HTTP/1.1 100 Continue\r\n\r\n", ct);
        var path = pathAndQuery.Split('?')[0];
        // Every return from here on that is not a complete answer tells the run the call failed (the dispose does).
        using var call = _spec.ModelVhosts.Contains(vhost) && IsModelCall(head.Method, path) ? new ModelCall(_spec.ModelRequest?.Invoke()) : null;
        byte[] body;
        try
        {
            body = await HttpWire.ReadBodyAsync(s, head, _host.Options.MaxRequestBody, ct);
        }
        catch (WireException e)
        {
            call?.Failed(e.Status);
            Write(GatewayEventKinds.BadRequest, false, vhost, head.Method, pathAndQuery, e.Status, e.Message);
            await HttpWire.RespondJsonAsync(s, e.Status, HttpWire.Reason(e.Status), Error(e.Message), false, ct);
            return false;
        }
        var keepAlive = head.KeepAlive;

        // A certificate check (OCSP/CRL) to a built-in host, plain http GET or POST on port 80: forwarded for every run,
        // with no refusal, network ask or Needs you entry. Anything else to those hosts is handled as below.
        if (CertCheckHosts.Find(head.Method, head.Target, head.Headers, body.Length) is { } certCheck)
        {
            await CertCheckAsync(s, head, certCheck, body, ct);
            return false;
        }

        if (vhost.Equals(Vhosts.Bus, StringComparison.OrdinalIgnoreCase))
        {
            await BusAsync(s, head, path, body, keepAlive, ct);
            return keepAlive;
        }

        // yawble-agent.yawble.internal: its upstream is the one its model source names, read below with the credential.
        Uri? upstream = null;
        var agentModel = IsAgentModel(vhost);
        if (!_spec.ModelVhosts.Contains(vhost) || !agentModel && !_host.Options.Upstreams.TryGetValue(vhost, out upstream))
        {
            call?.Failed(403);
            Write(GatewayEventKinds.HostDenied, true, vhost, head.Method, Redact(head.Target), 403, "host not served by this run's gateway");
            // Plain http is never forwarded; a host name off the allowlist is still reported (allowed, it is reachable over https).
            // Only a real outside host is told to use https: a gateway virtual host (*.yawble.internal) has no https address.
            var outside = IsOutsideHost(vhost);
            var bare = vhost.TrimEnd('.'); // a trailing dot names the same host: it must not slip past the virtual-host test
            var miss = bare.Length > 0 && !Vhosts.HostAllowed(vhost, _spec.AllowHosts) && !bare.EndsWith("." + Policy.FloorRules.ReservedSuffix, StringComparison.OrdinalIgnoreCase)
                       && !bare.Equals(Policy.FloorRules.ReservedSuffix, StringComparison.OrdinalIgnoreCase);
            if (miss) CountRefused(vhost);
            var told = miss
                ? $"{vhost} is not reachable from this agent: {await AllowlistRefusalAsync(vhost, head.Method, path, ct)}"
                : $"{vhost} is not reachable from this agent";
            if (outside) told += $". {PlainHttpNote}";
            await HttpWire.RespondJsonAsync(s, 403, "Forbidden", Error(told), keepAlive, ct);
            return keepAlive;
        }

        if (!_spec.HostSignIn)
        {
            var check = _host.Tokens.Check(_spec.RunId, Presented(head));
            if (check != TokenCheck.Valid)
            {
                call?.Failed(401);
                Write(GatewayEventKinds.Unauthorized, true, vhost, head.Method, pathAndQuery, 401, $"{check} run token (Bearer <redacted>)");
                await HttpWire.RespondJsonAsync(s, 401, "Unauthorized", Error("invalid run token"), keepAlive, ct);
                return keepAlive;
            }
        }

        if (!Vhosts.PathAllowlists.TryGetValue(vhost, out var allowed) || !allowed.Contains((head.Method, path)))
        {
            call?.Failed(403);
            Write(GatewayEventKinds.PathDenied, true, vhost, head.Method, pathAndQuery, 403, "path not on the allowlist");
            await HttpWire.RespondJsonAsync(s, 403, "Forbidden", Error($"{head.Method} {path} is not allowed on {vhost}"), keepAlive, ct);
            return keepAlive;
        }

        // grok.yawble.internal: a model request naming a model other than Grok's is refused before anything goes upstream.
        if (IsGrok(vhost) && head.Method == "POST" && GrokModelRefusal(body, RequestContentEncoding(head)) is { } notGrok)
        {
            call?.Failed(403);
            Write(GatewayEventKinds.PathDenied, true, vhost, head.Method, pathAndQuery, 403, notGrok);
            await HttpWire.RespondJsonAsync(s, 403, "Forbidden", Error(notGrok), keepAlive, ct);
            return keepAlive;
        }

        var credential = _spec.HostSignIn ? PassThrough : await CredentialForAsync(vhost);
        if (credential.Problem is not null)
        {
            if (IsGrok(vhost)) _host.GrokSignIn.Refused(_host.Log.Now, credential.Problem, _host.Credentials.StoredGrokSession());
            call?.Failed(401);
            Write(GatewayEventKinds.CredentialProblem, false, vhost, head.Method, pathAndQuery, 401, credential.Problem);
            await HttpWire.RespondJsonAsync(s, 401, "Unauthorized", Error(credential.Problem), keepAlive, ct);
            return keepAlive;
        }

        // The agent model's upstream comes with its credential: the one base URL its source names, https only. The request
        // path is put under that base URL's path; the host is never taken from the request.
        Uri? target = null;
        if (agentModel)
        {
            if (credential.Upstream is not { } baseUrl || !string.Equals(baseUrl.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
            {
                const string notHttps = "the Yawble Agent endpoint must be https://: enter it again in Settings → Agents → Yawble Agent";
                call?.Failed(401);
                Write(GatewayEventKinds.CredentialProblem, false, vhost, head.Method, pathAndQuery, 401, notHttps);
                await HttpWire.RespondJsonAsync(s, 401, "Unauthorized", Error(notHttps), keepAlive, ct);
                return keepAlive;
            }
            upstream = baseUrl;
            target = credential.Target!(pathAndQuery);
        }

        return await ForwardAsync(s, head, vhost, upstream!, pathAndQuery, body, credential, keepAlive, ct, call, target);
    }

    /// <summary>yawble-agent.yawble.internal: Yawble Agent's model calls, to the upstream its model source names.</summary>
    private static bool IsAgentModel(string vhost) => vhost.Equals(Vhosts.YawbleAgent, StringComparison.OrdinalIgnoreCase);

    /// <param name="Extra">More headers the gateway sets (and does not take from the CLI), e.g. Codex's account.</param>
    /// <param name="Upstream">The upstream base URL that comes with this credential (Yawble Agent's model source); null for the fixed vendor hosts.</param>
    /// <param name="Target">Maps the request's path and query to the upstream URL (with <paramref name="Upstream"/>).</param>
    /// <param name="Cloud">The upstream is the Yawble Cloud model proxy (Yawble Agent's only source): its refusals become one sentence (RunGateway.YawbleCloud.cs).</param>
    private sealed record Credential(string? Header, string? Value, string? Problem, string Kind, IReadOnlyDictionary<string, string>? Extra = null,
        Uri? Upstream = null, Func<string, Uri>? Target = null, bool Cloud = false);

    /// <summary>Host sign-in: the CLI's own Authorization / x-api-key go upstream as the CLI sent them.</summary>
    private static readonly Credential PassThrough = new(null, null, null, "the CLI's own host sign-in, passed through");

    private async Task<Credential> CredentialForAsync(string vhost)
    {
        var credentials = _host.Credentials;
        if (IsAgentModel(vhost))
        {
            // Yawble Agent's model source, read now: the Yawble Cloud model proxy of the linked site with its agent token.
            var resolved = credentials.YawbleAgentModel();
            return resolved.Upstream is { } up
                ? new(up.Header, up.Value, null, up.Kind, Upstream: up.BaseUrl, Target: up.Target, Cloud: true)
                : new(null, null, resolved.Problem ?? Credentials.YawbleAgentModel.NoModelSource, "none");
        }
        if (_spec.ClaudeFromHost && vhost.Equals(Vhosts.Model, StringComparison.OrdinalIgnoreCase))
        {
            // The person's own Claude sign-in on this computer, read now (and renewed through the host's claude when it
            // is about to expire). The CLI sent the run token as its OAuth token, so it already sends the OAuth beta.
            var host = await credentials.ClaudeHostTokenAsync(CancellationToken.None);
            return host is null
                ? new(null, null, "Claude is not signed in on this computer, or its sign-in could not be renewed: run 'claude' in your own terminal and sign in", "none")
                : new("Authorization", "Bearer " + host.AccessToken, null, "bearer (host Claude sign-in)");
        }
        if (_spec.CodexFromHost && vhost.Equals(Vhosts.Codex, StringComparison.OrdinalIgnoreCase))
        {
            // The person's own Codex sign-in on this computer, read now; the account goes with it (ChatGPT-Account-Id).
            var codex = await credentials.CodexHostTokenAsync(CancellationToken.None);
            if (codex is null)
                return new(null, null, "Codex is not signed in on this computer, or its sign-in could not be renewed: run 'codex login' in your own terminal", "none");
            var extra = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (codex.AccountId is { Length: > 0 } account) extra["ChatGPT-Account-Id"] = account;
            return new("Authorization", "Bearer " + codex.AccessToken, null, "bearer (host Codex sign-in)", extra);
        }
        if (_spec.CopilotFromHost && vhost.Equals(Vhosts.Copilot, StringComparison.OrdinalIgnoreCase))
        {
            // The person's own Copilot token, read from the OS credential store now (Copilot CLI keeps it there).
            var copilot = credentials.CopilotHostSignIn();
            return copilot.Token is null
                ? new(null, null, copilot.Problem
                    ?? "GitHub Copilot is not signed in on this computer: run 'copilot' in your own terminal and sign in with /login", "none")
                : new("Authorization", "Bearer " + copilot.Token, null, "bearer (host Copilot sign-in)");
        }
        if (vhost.Equals(Vhosts.Model, StringComparison.OrdinalIgnoreCase))
        {
            var (mode, value) = credentials.Claude();
            if (value is null)
            {
                return new(null, null, mode == ClaudeMode.Subscription
                    ? "no Claude credential: run `claude setup-token` and paste the token in Settings"
                    : "no Anthropic API key: add one in Settings", "none");
            }
            return mode == ClaudeMode.Subscription
                ? new("Authorization", "Bearer " + value, null, "bearer (setup-token)")
                : new("x-api-key", value, null, "x-api-key");
        }
        if (vhost.Equals(Vhosts.Xai, StringComparison.OrdinalIgnoreCase))
        {
            var key = credentials.XaiApiKey();
            return key is null ? new(null, null, "no xAI API key: add one in Settings", "none") : new("Authorization", "Bearer " + key, null, "bearer (xai key)");
        }
        // grok.yawble.internal: the host Grok home's session; if it has expired, wait for the keeper.
        var session = credentials.GrokSession();
        if (session is null)
        {
            var refresh = credentials.RefreshGrokAsync(force: false);
            var done = await Task.WhenAny(refresh, Task.Delay(_host.Options.GrokRefreshWait));
            session = done == refresh && refresh.Result.Valid ? credentials.GrokSession() : null;
            if (session is null) return new(null, null, "Grok is not signed in on this computer, or its sign-in could not be renewed", "none");
        }
        return new("Authorization", "Bearer " + session.AccessToken, null, "bearer (grok session)");
    }

    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Authorization", "x-api-key", "api-key", "Content-Length", "Expect",
    };

    private async Task<bool> ForwardAsync(Stream s, WireRequest head, string vhost, Uri upstream, string pathAndQuery, byte[] body,
        Credential credential, bool keepAlive, CancellationToken ct, ModelCall? call, Uri? target = null)
    {
        // The Grok model list is read and filtered here: it is asked for only in encodings the gateway can decode.
        var grokList = IsGrokModelList(vhost, head.Method, pathAndQuery.Split('?')[0]);
        HttpRequestMessage BuildRequest()
        {
        var request = new HttpRequestMessage(new HttpMethod(head.Method), target ?? new Uri(upstream, pathAndQuery));
        if (body.Length > 0 || head.Method is "POST" or "PUT" or "PATCH") request.Content = new ByteArrayContent(body);
        if (grokList) request.Headers.TryAddWithoutValidation("Accept-Encoding", GrokModelsAcceptEncoding);
        foreach (var (name, value) in head.Headers)
        {
            if (HttpWire.HopByHop.Contains(name)) continue;
            if (grokList && name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (NotForwarded.Contains(name) && !(credential.Header is null && IsCredentialHeader(name))) continue;
            if (credential.Extra?.ContainsKey(name) == true) continue;
            if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase))
            {
                request.Content?.Headers.TryAddWithoutValidation(name, value);
            }
            else
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }
        if (credential.Header is not null) request.Headers.TryAddWithoutValidation(credential.Header, credential.Value);
        if (credential.Extra is not null)
            foreach (var (name, value) in credential.Extra) request.Headers.TryAddWithoutValidation(name, value);
        if (credential.Cloud) request.Headers.TryAddWithoutValidation(CloudPacer.RunsHeader, _host.CloudPacer.ActiveRuns.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return request;
        }

        HttpResponseMessage response;
        _spec.ModelActivity?.Invoke();
        try
        {
            response = await SendPacedAsync(BuildRequest, credential.Cloud, ct);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // An upstream that fails or drops the request (a cancellation the gateway did not ask for included) is
            // answered 502, never by closing the CLI's connection with no answer.
            call?.Dispose(); // no status: no connection
            Write(GatewayEventKinds.UpstreamError, false, vhost, head.Method, pathAndQuery, 502, e.Message);
            await HttpWire.RespondJsonAsync(s, 502, "Bad Gateway", Error("the model API could not be reached"), keepAlive, ct);
            return keepAlive;
        }
        using (response)
        {
            var status = (int)response.StatusCode;
            if (call is not null)
            {
                call.Status = status;
                if (status is < 200 or >= 300) call.Failed(status); // told before the CLI has it
            }
            Write(GatewayEventKinds.Forward,false, vhost, head.Method, pathAndQuery, status,
                credential.Header is null ? $"credential: {credential.Kind} <redacted>" : $"credential swapped: {credential.Kind} <redacted>");
            // The Copilot token that was really sent (the store may hold a newer one by now).
            var copilotSent = _spec.CopilotFromHost && vhost.Equals(Vhosts.Copilot, StringComparison.OrdinalIgnoreCase)
                && credential.Value?.StartsWith("Bearer ", StringComparison.Ordinal) == true ? credential.Value["Bearer ".Length..] : null;
            if (copilotSent is not null && status is >= 200 and < 300) _host.Credentials.CopilotSignInAccepted(copilotSent);
            if (status == 401 && !credential.Cloud) UpstreamRefused(vhost, head.Method, pathAndQuery, copilotSent);
            else if (status is >= 200 and < 300 && IsGrok(vhost)) _host.GrokSignIn.Succeeded();
            Launch.UsageReset? limitedBy = null;
            if (status == 429)
            {
                var limitNow = _host.Log.Now;
                limitedBy = Launch.UsageLimitEvidence.FromHeaders(response.Headers, limitNow);
                Write(GatewayEventKinds.RateLimited, false, vhost, head.Method, pathAndQuery, 429, RateLimitDetail(limitedBy, limitNow));
            }
            if (credential.Cloud)
            {
                // The Yawble Cloud proxy refuses before the first byte of an answer: a non-2xx is answered with one sentence.
                // A 2xx (an SSE stream included) goes on below unchanged, an error inside the stream too.
                if (status is < 200 or >= 300)
                    return await CloudRefusalAsync(s, head, vhost, pathAndQuery, body, response, credential, keepAlive, ct);
                _host.Credentials.YawbleCloudCallOk();
            }
            if (status is >= 200 and < 300 && grokList)
                return await GrokModelListAsync(s, head, response, vhost, pathAndQuery, keepAlive, ct);

            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(response.ReasonPhrase ?? HttpWire.Reason(status)).Append("\r\n");
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (HttpWire.HopByHop.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var v in values) sb.Append(name).Append(": ").Append(v).Append("\r\n");
            }
            var noBody = head.Method == "HEAD" || status is 204 or 304 || status < 200;
            var length = response.Content.Headers.ContentLength;
            var chunked = !noBody && length is null;
            if (length is { } l) sb.Append("Content-Length: ").Append(l).Append("\r\n");
            else if (chunked) sb.Append("Transfer-Encoding: chunked\r\n");
            sb.Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n\r\n");
            await HttpWire.WriteAsync(s, sb.ToString(), ct);
            await s.FlushAsync(ct);
            if (noBody) return keepAlive;

            // Unbuffered: every read from upstream is written and flushed at once, so SSE events arrive as they are sent.
            // A model request's bytes are also copied aside for the usage meter, read once the response has ended.
            var meter = head.Method == "POST" ? new Provenance.UsageMeter(string.Join(",", response.Content.Headers.ContentEncoding)) : null;
            // A model list the pickers read (ModelListsSeen): its bytes copied aside too, up to a cap.
            var list = status is >= 200 and < 300 && ModelListsSeen.IsListRequest(vhost, head.Method, pathAndQuery) ? new MemoryStream() : null;
            // A 429's body (unencoded, up to a cap) is copied aside too: Codex and Gemini say when to come back in it.
            // A 400, 402 or 403 is read the same way, but marks only when its body states a limit.
            var bodyOnly = limitedBy is null && status is 400 or 402 or 403;
            var limitBody = (limitedBy is not null || bodyOnly) && response.Content.Headers.ContentEncoding.Count == 0 ? new MemoryStream() : null;
            var scan = call is not null && status is >= 200 and < 300
                ? new ModelAnswerScan(string.Join(",", response.Content.Headers.ContentEncoding)) : null;
            await using var from = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[16 * 1024];
            int n;
            while ((n = await from.ReadAsync(buffer, ct)) > 0)
            {
                _spec.ModelActivity?.Invoke(); // a long answer streaming back is the agent working
                meter?.Add(buffer.AsSpan(0, n));
                scan?.Add(buffer.AsSpan(0, n));
                if (list is not null) { if (list.Length + n > ModelListsSeen.MaxReplyBytes) list = null; else list.Write(buffer, 0, n); }
                if (limitBody is not null) { if (limitBody.Length + n > MaxLimitBody) limitBody = null; else limitBody.Write(buffer, 0, n); }
                if (chunked)
                {
                    await HttpWire.WriteAsync(s, n.ToString("X") + "\r\n", ct);
                    await s.WriteAsync(buffer.AsMemory(0, n), ct);
                    await HttpWire.WriteAsync(s, "\r\n", ct);
                }
                else
                {
                    await s.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                await s.FlushAsync(ct);
            }
            // The body was read to its end: a dropped upstream threw out of the loop instead, and the call counts as failed.
            if (scan is not null) call!.Ended(scan.End());
            // Filed before the response's end reaches the CLI (a streamed one's last chunk), so whatever reads the
            // usage after a request has finished finds it.
            if (meter is not null) RecordUsage(vhost, pathAndQuery, status, meter, IsGrok(vhost) ? GrokRequestModel(body, RequestContentEncoding(head)) : null);
            if (list is not null) _host.ModelLists.Record(vhost, list.ToArray(), string.Join(",", response.Content.Headers.ContentEncoding));
            if (limitBody is not null && bodyOnly)
            {
                var limitNow = _host.Log.Now;
                if (Launch.UsageLimitEvidence.FromBody(System.Text.Encoding.UTF8.GetString(limitBody.ToArray()), limitNow) is { } stated)
                    Write(GatewayEventKinds.RateLimited, false, vhost, head.Method, pathAndQuery, status, RateLimitDetail(stated, limitNow));
            }
            else if (limitBody is not null && limitedBy is not null)
            {
                var limitNow = _host.Log.Now;
                if (Launch.UsageLimitEvidence.FromBody(System.Text.Encoding.UTF8.GetString(limitBody.ToArray()), limitNow) is { } said)
                {
                    var both = Launch.UsageReset.Later(limitedBy, said);
                    if (both != limitedBy)
                        Write(GatewayEventKinds.RateLimited, false, vhost, head.Method, pathAndQuery, 429, RateLimitDetail(both, limitNow));
                }
            }
            _spec.ModelActivity?.Invoke();
            if (chunked) await HttpWire.WriteAsync(s, "0\r\n\r\n", ct);
            await s.FlushAsync(ct);
        }
        return keepAlive;
    }

    /// <summary>
    /// When a 429 says to come back: Retry-After (seconds or a date), Anthropic's unified reset (unix seconds), the
    /// OpenAI-style x-ratelimit-reset-* (seconds, "1m30s"); five minutes when none says.
    /// </summary>
    internal static DateTimeOffset RetryAt(HttpResponseMessage response, DateTimeOffset now) =>
        Launch.UsageLimitEvidence.FromHeaders(response.Headers, now).At ?? now + Launch.TranscriptRateLimit.DefaultWait;

    /// <summary>How much of a 429's body is read for its reset fields.</summary>
    internal const int MaxLimitBody = 64 * 1024;

    /// <summary>
    /// A rate-limited event's detail: the instant to come back (ISO 8601, first), then " kind=usage" or " kind=monthly" for
    /// an account-wide limit and " reset=unknown" when nothing stated the instant (it is then the first unknown wait).
    /// A monthly limit with no instant is "untimed kind=monthly".
    /// </summary>
    internal static string RateLimitDetail(Launch.UsageReset reading, DateTimeOffset now)
    {
        var at = reading.At ?? (reading.Kind == Launch.UsageLimitKinds.Monthly ? (DateTimeOffset?)null : now + Launch.TranscriptRateLimit.DefaultWait);
        var sb = new StringBuilder(at is { } t ? t.ToString("O", System.Globalization.CultureInfo.InvariantCulture) : "untimed");
        if (reading.Kind != Launch.UsageLimitKinds.Rate) sb.Append(" kind=").Append(reading.Kind);
        if (!reading.Known && at is not null) sb.Append(" reset=unknown");
        return sb.ToString();
    }

    /// <summary>
    /// Files what the request used (as reported). Never fails the run: usage is a record, not a gate. A Grok request whose
    /// response names no model is filed under the model the request named (<paramref name="requestModel"/>); the first
    /// Grok model a successful request used is kept as <see cref="GrokModelUsed"/>.
    /// </summary>
    private void RecordUsage(string vhost, string pathAndQuery, int status, Provenance.UsageMeter meter, string? requestModel = null)
    {
        try
        {
            var q = pathAndQuery.IndexOf('?');
            var reading = meter.Read();
            if (reading.Model is null && requestModel is not null) reading = reading with { Model = requestModel };
            if (IsGrok(vhost) && status is >= 200 and < 300
                && new[] { reading.Model, requestModel }.FirstOrDefault(m => IsGrokModel(m) && Agents.AgentModels.IsValidModel(m!)) is { } used)
                Interlocked.CompareExchange(ref _grokModelUsed, used, null);
            _host.Log.WriteUsage(_spec.RunKey, _spec.RunId, _spec.Member, vhost, q < 0 ? pathAndQuery : pathAndQuery[..q], status, reading);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            Write(GatewayEventKinds.UpstreamError, false, vhost, "POST", pathAndQuery, status, "usage not recorded: " + e.Message);
        }
    }

    /// <summary>An upstream 401: the card reason for the person, and for Grok a refresh by the keeper.</summary>
    private void UpstreamRefused(string vhost, string method, string target, string? copilotSent)
    {
        // The session refused, read before a renewal below can replace it.
        var refused = IsGrok(vhost) ? _host.Credentials.StoredGrokSession() : null;
        string reason;
        if (_spec.ClaudeFromHost && vhost.Equals(Vhosts.Model, StringComparison.OrdinalIgnoreCase))
        {
            // The host token was refused although it had not expired: have the host's claude renew it for the next request.
            _ = _host.Credentials.RenewClaudeHostAsync();
            reason = "the Claude sign-in on this computer was refused: the app asked Claude Code to renew it; if this repeats, run 'claude' in your own terminal and sign in";
        }
        else if (_spec.CodexFromHost && vhost.Equals(Vhosts.Codex, StringComparison.OrdinalIgnoreCase))
        {
            _ = _host.Credentials.RenewCodexHostAsync();
            reason = "the Codex sign-in on this computer was refused: the app asked Codex to renew it; if this repeats, run 'codex login' in your own terminal";
        }
        else if (_spec.CopilotFromHost && vhost.Equals(Vhosts.Copilot, StringComparison.OrdinalIgnoreCase))
        {
            if (copilotSent is not null) _host.Credentials.CopilotSignInRefused(copilotSent);
            reason = "GitHub Copilot's sign-in on this computer was refused (expired or revoked): run 'copilot' in your own terminal and sign in again with /login";
        }
        else if (_spec.HostSignIn)
        {
            // Host sign-in: the app holds no credential and renews none; the person's own CLI on the host does.
            reason = vhost.Equals(Vhosts.Model, StringComparison.OrdinalIgnoreCase)
                ? "the Claude sign-in on this computer was refused or has expired: run 'claude' in your own terminal to renew it"
                : "the Grok sign-in on this computer was refused or has expired";
        }
        else if (vhost.Equals(Vhosts.Model, StringComparison.OrdinalIgnoreCase))
        {
            reason = _host.Credentials.Claude().Mode == ClaudeMode.Subscription
                ? "Claude credential expired or revoked: reconnect"
                : "Anthropic API key refused: reconnect";
        }
        else if (vhost.Equals(Vhosts.Xai, StringComparison.OrdinalIgnoreCase))
        {
            reason = "xAI API key refused: reconnect";
        }
        else
        {
            reason = "the Grok sign-in on this computer was refused by xAI: the app asked grok to renew it";
            _ = _host.Credentials.RefreshGrokAsync(force: true);
        }
        if (IsGrok(vhost)) _host.GrokSignIn.Refused(_host.Log.Now, reason, refused);
        Write(GatewayEventKinds.CredentialProblem, false, vhost, method, target, 401, reason);
    }

    /// <summary>grok.yawble.internal: Grok's own sign-in (not the xAI API key vhost).</summary>
    private static bool IsGrok(string vhost) => vhost.Equals(Vhosts.Grok, StringComparison.OrdinalIgnoreCase);

    private async Task BusAsync(Stream s, WireRequest head, string path, byte[] body, bool keepAlive, CancellationToken ct)
    {
        var check = _host.Tokens.Check(_spec.RunId, Bearer(head));
        if (check != TokenCheck.Valid)
        {
            Write(GatewayEventKinds.Unauthorized, true, Vhosts.Bus, head.Method, path, 401, $"{check} run token (Bearer <redacted>)");
            await HttpWire.RespondJsonAsync(s, 401, "Unauthorized", Error("invalid run token"), keepAlive, ct);
            return;
        }
        if (path != "/mcp")
        {
            Write(GatewayEventKinds.PathDenied, false, Vhosts.Bus, head.Method, path, 404, "the bus serves only /mcp");
            await HttpWire.RespondJsonAsync(s, 404, "Not Found", Error("not found"), keepAlive, ct);
            return;
        }
        if (head.Method != "POST")
        {
            // Streamable HTTP: no server-initiated stream.
            await HttpWire.RespondAsync(s, 405, "Method Not Allowed", "text/plain", [], keepAlive, ct, [new("Allow", "POST")]);
            return;
        }
        var reply = await _bus.HandleAsync(body, ct);
        if (reply.Json is null)
        {
            await HttpWire.RespondAsync(s, reply.Status, HttpWire.Reason(reply.Status), "text/plain", [], keepAlive, ct);
            return;
        }
        await HttpWire.RespondJsonAsync(s, reply.Status, HttpWire.Reason(reply.Status), reply.Json, keepAlive, ct);
    }

    // ------------------------------------------------------------------ certificate checks (OCSP/CRL)

    /// <summary>The request headers a certificate check takes upstream; every other one (cookies, credentials, proxy headers) stays here.</summary>
    private static readonly string[] CertCheckHeaders =
        ["Accept", "Accept-Encoding", "Cache-Control", "Content-Type", "If-Modified-Since", "If-None-Match", "Pragma", "User-Agent"];

    /// <summary>Response headers not passed back: the gateway closes the connection after a certificate check.</summary>
    private static readonly HashSet<string> CertCheckDroppedResponse = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Upgrade", "Trailer",
    };

    /// <summary>How long a certificate check may take, from the dial to the last byte of the response.</summary>
    private static readonly TimeSpan CertCheckTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Forwards one certificate check to the host's port 80 (the name the list matched, resolved here; never a loopback,
    /// private or link-local address) with "Connection: close", and passes the response back as sent, then closes the
    /// client's connection. Logged as <see cref="GatewayEventKinds.CertCheck"/>, never as a refusal; no network ask.
    /// </summary>
    private async Task CertCheckAsync(Stream s, WireRequest head, CertCheckHosts.Match check, byte[] body, CancellationToken ct)
    {
        var target = Redact(check.PathAndQuery);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(CertCheckTimeout);
        // A log that cannot be written never takes the client's answer with it.
        void Log(string kind, int? logged, string detail)
        {
            try
            {
                Write(kind, false, check.Host, head.Method, target, logged, detail);
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
            }
        }
        async Task Fail(string why, string? reason = null)
        {
            Log(GatewayEventKinds.UpstreamError, 502, "certificate check: " + why);
            var message = $"the certificate check at {check.Host} could not be reached";
            if (reason is null)
            {
                await HttpWire.RespondJsonAsync(s, 502, "Bad Gateway", Error(message), false, ct);
                return;
            }
            await HttpWire.RespondAsync(s, 502, "Bad Gateway", "application/json",
                Encoding.UTF8.GetBytes(Error($"{message}: {reason}. The host is allowed; this is not a refusal.")), false, ct,
                [new(GatewayReasonHeader, reason)]);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await Dialer.ResolveAsync(check.Host, timer.Token);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            await Fail("name did not resolve", "name did not resolve: " + check.Host);
            return;
        }
        if (addresses.Length == 0)
        {
            await Fail("name did not resolve", "name did not resolve: " + check.Host);
            return;
        }
        if (!_host.Options.AllowPrivateConnectTargets && addresses.Any(IsPrivate))
        {
            await Fail("host resolves to a loopback, private or link-local address");
            return;
        }

        Stream up;
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(timer.Token);
            connect.CancelAfter(_host.Options.ConnectTimeout);
            up = await Dialer.ConnectAsync(addresses, CertCheckHosts.Port, connect.Token);
        }
        catch (Exception e) when (e is SocketException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            await Fail("could not connect", $"could not connect: {check.Host}:{CertCheckHosts.Port}");
            return;
        }
        await using var _ = up;

        // Until the response head goes to the client, every failure is answered with a 502: closing then would leave a
        // client that is still waiting with no status line.
        var answering = false;
        try
        {
            var sb = new StringBuilder();
            sb.Append(head.Method).Append(' ').Append(check.PathAndQuery).Append(" HTTP/1.1\r\n");
            sb.Append("Host: ").Append(check.Host).Append("\r\n");
            foreach (var name in CertCheckHeaders)
                if (head.Header(name) is { } value && value.IndexOfAny(['\r', '\n']) < 0) sb.Append(name).Append(": ").Append(value).Append("\r\n");
            if (body.Length > 0 || head.Method == "POST") sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
            sb.Append("Connection: close\r\n\r\n");
            try
            {
                await HttpWire.WriteAsync(up, sb.ToString(), timer.Token);
                if (body.Length > 0) await up.WriteAsync(body, timer.Token);
                await up.FlushAsync(timer.Token);
            }
            catch (Exception e) when (e is IOException or SocketException)
            {
                // A responder may answer and close before the send has finished: what it answered is still read below,
                // and a connection that holds no answer fails there.
            }

            var (responseHead, status) = await ReadResponseHeadAsync(up, timer.Token);
            Log(GatewayEventKinds.CertCheck, status, $"certificate check (OCSP/CRL), {check.Entry.Authority}: built-in list, plain http port 80");
            answering = true;
            await HttpWire.WriteAsync(s, responseHead, ct);
            var buffer = new byte[16 * 1024];
            long total = 0;
            int n;
            while ((n = await up.ReadAsync(buffer, timer.Token)) > 0)
            {
                total += n;
                if (total > CertCheckHosts.MaxResponseBytes) break;
                await s.WriteAsync(buffer.AsMemory(0, n), ct);
            }
            await s.FlushAsync(ct);
        }
        catch (WireException e)
        {
            await Fail(e.Message);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (!answering) await Fail(e.Message);
            // Mid-response: the client sees the connection close.
            else Log(GatewayEventKinds.UpstreamError, null, "certificate check: " + e.Message);
        }
    }

    /// <summary>The upstream's status line and headers, rewritten for the client (Connection: close), and the status.</summary>
    private static async Task<(string Head, int Status)> ReadResponseHeadAsync(Stream up, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            if (await up.ReadAsync(one, ct) == 0) throw new WireException(502, "connection closed inside the response head");
            buffer.WriteByte(one[0]);
            var len = buffer.Length;
            if (len >= 4)
            {
                var b = buffer.GetBuffer();
                if (b[len - 4] == '\r' && b[len - 3] == '\n' && b[len - 2] == '\r' && b[len - 1] == '\n') break;
            }
            if (len > HttpWire.MaxHeadBytes) throw new WireException(502, "response head too large");
        }
        var lines = Encoding.Latin1.GetString(buffer.GetBuffer(), 0, (int)buffer.Length - 4).Split("\r\n");
        var start = lines[0].Split(' ', 3);
        if (start.Length < 2 || !start[0].StartsWith("HTTP/1.", StringComparison.Ordinal)
            || !int.TryParse(start[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var status)
            || status is < 100 or > 599)
            throw new WireException(502, "malformed response status line");
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(start.Length > 2 ? start[2] : HttpWire.Reason(status)).Append("\r\n");
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new WireException(502, "malformed response header line");
            if (CertCheckDroppedResponse.Contains(line[..colon].Trim())) continue;
            sb.Append(line).Append("\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        return (sb.ToString(), status);
    }

    // ------------------------------------------------------------------ CONNECT

    private async Task ConnectAsync(Stream s, WireRequest head, CancellationToken ct)
    {
        // The run token first: a CONNECT without it learns nothing of the allowlist, asks the person nothing and dials nothing.
        if (_spec.ConnectNeedsToken)
        {
            var check = _host.Tokens.Check(_spec.RunId, ProxyPresented(head));
            if (check != TokenCheck.Valid)
            {
                Write(GatewayEventKinds.Unauthorized, true, null, "CONNECT", head.Target, 407, $"{check} run token (Proxy-Authorization <redacted>)");
                await HttpWire.RespondAsync(s, 407, "Proxy Authentication Required", "application/json",
                    Encoding.UTF8.GetBytes(Error($"CONNECT {head.Target} refused: this run's proxy needs the run token (the proxy URL's password)")), false, ct,
                    [new("Proxy-Authenticate", $"Basic realm=\"{ProxyUser}\"")]);
                return;
            }
        }
        var (host, port, badPort) = SplitAuthority(head.Target);
        async Task Refuse(string why, string? told = null)
        {
            Write(GatewayEventKinds.ConnectDenied, true, null, "CONNECT", head.Target, 403, why);
            await HttpWire.RespondJsonAsync(s, 403, "Forbidden", Error($"CONNECT {head.Target} refused: {told ?? why}"), false, ct);
        }
        // The host is acceptable but the port is not 1 to 5 ASCII digits in 1..65535: a bad request, answered before the
        // port allowlist, the floor, the allowlist or any lookup see it.
        if (badPort)
        {
            const string why = "the port is not 1 to 5 ASCII digits in 1..65535";
            Write(GatewayEventKinds.BadRequest, true, null, "CONNECT", Redact(head.Target), 400, why);
            await HttpWire.RespondJsonAsync(s, 400, "Bad Request", Error($"CONNECT refused: {why}"), false, ct);
            return;
        }
        if (host is null || port is null) { await Refuse("malformed authority"); return; }
        if (!_host.Options.ConnectPorts.Contains(port.Value)) { await Refuse($"port {port} is not allowed"); return; }
        if (Vhosts.IsNeverConnect(host)) { await Refuse("model vendor and sign-in hosts are never reachable directly"); return; }
        // Before the allowlist and Read the web: no team list can open these for this run's mode, and nothing is asked.
        if (Vhosts.OnRunFloor(host, _spec.NeverConnect))
        {
            await Refuse("not reachable in this run's sign-in mode: the gateway holds its credential",
                $"{host} is not reachable in this run's sign-in mode (the gateway holds the sign-in; no allow list can open it)");
            return;
        }
        var allowed = Vhosts.HostAllowed(host, _spec.AllowHosts);
        // Read the web (the team's setting): an https host off the allowlist is read through the gateway, GET/HEAD only
        // (RunGateway.ReadWeb.cs). A name the network asks would never ask about (an IP, a private or app host, a
        // trailing dot, a floor-rule host) is not: it is refused below as without Read the web.
        if (!allowed && ReadWebOn && port == 443 && Integrations.NetworkAskFilter.Problem(host) is null)
        {
            await ReadWebConnectAsync(s, head, NormalizeHost(host), port.Value, Refuse, ct);
            return;
        }
        if (!allowed)
        {
            CountRefused(host);
            await Refuse(NotOnAllowlist, await AllowlistRefusalAsync(host, "CONNECT", null, ct));
            return;
        }

        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dialer.ResolveAsync(host, ct);
        }
        catch (SocketException e)
        {
            await NameDidNotResolveAsync(s, head.Target, host, e.SocketErrorCode, ct);
            return;
        }
        if (addresses.Length == 0)
        {
            await NameDidNotResolveAsync(s, head.Target, host, SocketError.NoData, ct);
            return;
        }
        if (!_host.Options.AllowPrivateConnectTargets && addresses.Any(IsPrivate))
        {
            await Refuse("host resolves to a loopback, private or link-local address");
            return;
        }
        Stream up;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_host.Options.ConnectTimeout);
            up = await Dialer.ConnectAsync(addresses, port.Value, timeout.Token);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            await CouldNotConnectAsync(s, head.Target, e.Message, ct);
            return;
        }
        await using var _ = up;
        Write(GatewayEventKinds.ConnectAllowed, false, null, "CONNECT", head.Target, 200, null);
        await HttpWire.WriteAsync(s, "HTTP/1.1 200 Connection Established\r\n\r\n", ct);
        await s.FlushAsync(ct);
        var a = s.CopyToAsync(up, ct);
        var b = up.CopyToAsync(s, ct);
        await Task.WhenAny(a, b);
    }

    private IConnectDialer Dialer => _host.Options.ConnectDialer ?? SocketConnectDialer.Instance;

    /// <summary>The response header that says why the gateway answered 502 for a host it lets in.</summary>
    public const string GatewayReasonHeader = "X-Yawble-Gateway";

    /// <summary>
    /// An allowed host whose name does not resolve: 502 (never a refusal, never a network ask), logged as
    /// <see cref="GatewayEventKinds.UpstreamError"/>, with <see cref="GatewayReasonHeader"/> naming the host.
    /// </summary>
    private async Task NameDidNotResolveAsync(Stream s, string target, string host, SocketError code, CancellationToken ct)
    {
        Write(GatewayEventKinds.UpstreamError, false, null, "CONNECT", target, 502, "name did not resolve: " + code);
        await HttpWire.RespondAsync(s, 502, "Bad Gateway", "application/json", Encoding.UTF8.GetBytes(Error(
                $"CONNECT {target} failed: name did not resolve: {host}. The host is allowed; its name does not exist in DNS (yet) or " +
                "could not be looked up. This is not a refusal: do not ask for the host again.")), false, ct,
            [new(GatewayReasonHeader, "name did not resolve: " + host)]);
    }

    /// <summary>An allowed host that resolved but did not answer: 502 with <see cref="GatewayReasonHeader"/> naming host:port.</summary>
    private async Task CouldNotConnectAsync(Stream s, string target, string detail, CancellationToken ct)
    {
        Write(GatewayEventKinds.UpstreamError, false, null, "CONNECT", target, 502, detail);
        await HttpWire.RespondAsync(s, 502, "Bad Gateway", "application/json", Encoding.UTF8.GetBytes(Error(
                $"CONNECT {target} failed: could not connect. The host is allowed but did not answer. This is not a refusal: do not ask for the host again.")),
            false, ct, [new(GatewayReasonHeader, "could not connect: " + target)]);
    }

    /// <summary>
    /// A CONNECT target split into host and port. Host and Port are null when the authority is malformed (no ':port',
    /// bad brackets, a host that fails <see cref="IsPlainHostText"/>); BadPort is true when the host is acceptable but
    /// the port text fails <see cref="ParsePort"/>.
    /// </summary>
    private static (string? Host, int? Port, bool BadPort) SplitAuthority(string target)
    {
        string host, portText;
        bool bracketed = target.StartsWith('[');
        if (bracketed)
        {
            var close = target.IndexOf(']');
            if (close < 0 || close + 1 >= target.Length || target[close + 1] != ':') return (null, null, false);
            host = target[1..close];
            portText = target[(close + 2)..];
        }
        else
        {
            var colon = target.LastIndexOf(':');
            if (colon <= 0) return (null, null, false);
            host = target[..colon];
            portText = target[(colon + 1)..];
        }
        if (!IsPlainHostText(host, bracketed)) return (null, null, false);
        return ParsePort(portText) is { } port ? (host, port, false) : (host, null, true);
    }

    /// <summary>
    /// A port as sent: 1 to 5 ASCII digits '0'-'9' and nothing else (no sign, space, NUL, other digits), value 1 to
    /// 65535. Leading zeros are taken ("00080" is 80). Null for anything else.
    /// </summary>
    internal static int? ParsePort(string text)
    {
        if (text.Length is 0 or > 5) return null;
        var value = 0;
        foreach (var c in text)
        {
            if (c is < '0' or > '9') return null;
            value = value * 10 + (c - '0');
        }
        return value is >= 1 and <= 65535 ? value : null;
    }

    /// <summary>
    /// The host a plain-http request names, as sent: for absolute-form the authority of the target (after "http://", up
    /// to the first '/', '?' or '#'), for origin-form the Host header. Split as <see cref="SplitAuthority"/> splits a
    /// CONNECT target, except that the port may be left out (80). Null when the host is missing, carries user info,
    /// has a malformed port, or fails <see cref="IsPlainHostText"/>. A bracketed IPv6 literal comes back in brackets.
    /// </summary>
    internal static string? PlainHttpHost(string target, string? hostHeader)
    {
        string authority;
        if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = target[7..];
            var end = rest.IndexOfAny(['/', '?', '#']);
            authority = end < 0 ? rest : rest[..end];
        }
        else
        {
            authority = hostHeader ?? "";
        }
        if (authority.Length == 0 || authority.Contains('@')) return null;
        string host, portText;
        var bracketed = authority.StartsWith('[');
        if (bracketed)
        {
            var close = authority.IndexOf(']');
            if (close < 0) return null;
            host = authority[1..close];
            if (close + 1 == authority.Length) portText = "80";
            else if (authority[close + 1] == ':') portText = authority[(close + 2)..];
            else return null;
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            host = colon < 0 ? authority : authority[..colon];
            portText = colon < 0 ? "80" : authority[(colon + 1)..];
        }
        if (!IsPlainHostText(host, bracketed)) return null;
        if (ParsePort(portText) is null) return null;
        return bracketed ? "[" + host + "]" : host;
    }

    // A host the gateway takes is plain ASCII letters, digits, '-' and '.', or inside brackets an IPv6 literal (hex
    // digits, ':' and '.' only). Anything else (a NUL, a control character, a space, '%', a non-ASCII character) is
    // refused before the floor and the allowlist see it: the system resolver stops reading at a NUL, so the name it
    // looks up could differ from the name the floor checked.
    private static bool IsPlainHostText(string host, bool bracketed)
    {
        if (host.Length == 0) return false;
        if (bracketed)
            return host.All(c => char.IsAsciiHexDigit(c) || c is ':' or '.')
                && IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6;
        return host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
    }

    public static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 10 || b[0] == 0 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
        }
        return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal;
    }

    // ------------------------------------------------------------------ helpers

    private static string? Bearer(WireRequest head)
    {
        var auth = head.Header("Authorization");
        return auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
    }

    /// <summary>
    /// The run token a CONNECT presents in Proxy-Authorization: Basic (any user, the token as password; what a client
    /// sends from the proxy URL's user and password) or Bearer. Never URL-decoded: the client decodes the URL. Null when
    /// absent or malformed (bad base64, no colon), which the token check reports as Missing.
    /// </summary>
    internal static string? ProxyPresented(WireRequest head)
    {
        var value = head.Header("Proxy-Authorization")?.Trim();
        if (value is null) return null;
        var space = value.IndexOf(' ');
        if (space <= 0) return null;
        var scheme = value[..space];
        var credentials = value[(space + 1)..].Trim();
        if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)) return credentials.Length > 0 ? credentials : null;
        if (!scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)) return null;
        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(credentials));
        }
        catch (FormatException)
        {
            return null;
        }
        var colon = decoded.IndexOf(':');
        return colon < 0 || colon == decoded.Length - 1 ? null : decoded[(colon + 1)..];
    }

    private static bool IsCredentialHeader(string name) =>
        name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) || name.Equals("x-api-key", StringComparison.OrdinalIgnoreCase)
        || name.Equals("api-key", StringComparison.OrdinalIgnoreCase);

    /// <summary>The run token as the CLI presents it: Authorization: Bearer, x-api-key, or api-key (yawble-agent's header).</summary>
    private static string? Presented(WireRequest head) => Unshaped(Bearer(head) ?? head.Header("x-api-key") ?? head.Header("api-key"));

    /// <summary>Copilot presents the run token GitHub-shaped (gho_&lt;run token&gt;); the token itself is what is checked.</summary>
    private static string? Unshaped(string? token) =>
        token is not null && token.StartsWith("gho_" + RunTokenRegistry.Prefix, StringComparison.Ordinal) ? token[4..] : token;

    private static string Redact(string target) => target.Length > 512 ? target[..512] : target;

    /// <summary>What a plain-http refusal adds: the gateway forwards only https (CONNECT), even for an allowed host.</summary>
    public const string PlainHttpNote = "Only https is forwarded: plain http is refused even for an allowed host; use the https:// address.";

    /// <summary>
    /// A real outside host a plain-http refusal may point at its https address: a host the person could be asked to
    /// allow (<see cref="Integrations.NetworkAskFilter"/>). Not a gateway virtual host (*.yawble.internal), an IP address,
    /// a loopback or private-network name, the app's own hosts, or a model vendor or sign-in host: none of those is
    /// reachable over https either, so pointing at https would mislead.
    /// </summary>
    internal static bool IsOutsideHost(string vhost)
    {
        var h = vhost.TrimEnd('.');
        return h.Length > 0 && Integrations.NetworkAskFilter.Problem(h) is null;
    }

    /// <summary>The gateway log's detail for an allowlist miss (GatewayVerdicts and the Logs dialog read it).</summary>
    public const string NotOnAllowlist = "host not on this agent's allowlist";

    /// <summary>
    /// Counts an allowlist miss for the run (<see cref="RefusedHostTally"/>). A host the floor or the run's sign-in mode
    /// closes, which no allow list opens, is not counted, nor is the doctor's quiet self-test.
    /// </summary>
    private void CountRefused(string host, bool readOnly = false)
    {
        if (_spec.Quiet || _spec.RefusedHosts is not { } tally) return;
        var name = host.TrimEnd('.').ToLowerInvariant();
        if (!Vhosts.IsNeverConnect(name) && !Vhosts.OnRunFloor(name, _spec.NeverConnect)) tally.Count(name, readOnly);
    }

    /// <summary>
    /// Reports an allowlist miss to the network asks (never for the doctor's quiet self-test) and returns what the agent is
    /// told. The refused name is never looked up here: a lookup driven by the agent's request would carry whatever it puts
    /// in the name to that domain's DNS server, refused or not. A name that resolves only to private addresses is caught
    /// when the person answers instead (NetworkAskService.AnswerAsync).
    /// </summary>
    private Task<string> AllowlistRefusalAsync(string host, string method, string? path, CancellationToken ct)
    {
        var outcome = HostAskOutcome.None;
        if (!_spec.Quiet && _host.Refusals is { } refusals)
        {
            try
            {
                outcome = refusals.Refused(_spec.Member, host.TrimEnd('.').ToLowerInvariant(), method, path);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // The ask store failing must never turn a refusal into anything else: it stays a plain refusal.
                outcome = HostAskOutcome.None;
            }
        }
        return Task.FromResult(AllowlistText(host, outcome));
    }

    /// <summary>What the agent reads in the 403 for an allowlist miss, by what became of the ask.</summary>
    public static string AllowlistText(string host, HostAskOutcome outcome) => outcome switch
    {
        HostAskOutcome.Asked or HostAskOutcome.Pending =>
            $"{NotOnAllowlist}. The person is asked to allow {host} (Needs you). Call the request_host tool (host, reason) to say what you need it for, " +
            $"then hand back blocked on {host}: a host the person allows is reachable from your next run. Do not retry in a loop or try another site.",
        HostAskOutcome.Denied =>
            $"{NotOnAllowlist}. The person denied {host} for you in the last 24 hours. Do not try another site: carry on without it, or hand back blocked on {host}.",
        HostAskOutcome.AllowedNextRun =>
            $"{NotOnAllowlist} for this run; the person has allowed {host} from your next run. Hand back blocked on {host} so the work is retried in a new run; do not retry in this one.",
        _ => NotOnAllowlist,
    };

    private static string Error(string message) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "error",
            ["error"] = new Dictionary<string, string> { ["type"] = "yawble_gateway", ["message"] = message },
        });

    private async Task DrainAndRespondAsync(Stream s, WireRequest head, int status, string message, CancellationToken ct)
    {
        try
        {
            await HttpWire.ReadBodyAsync(s, head, _host.Options.MaxRequestBody, ct);
        }
        catch (WireException)
        {
        }
        await HttpWire.RespondJsonAsync(s, status, HttpWire.Reason(status), Error(message), false, ct);
    }

    private void Write(string kind, bool guardrail, string? vhost, string? method, string? target, int? status, string? detail)
    {
        if (!_spec.Quiet)
            WriteLog(kind, guardrail, vhost, method, target, status, detail);
    }

    private void WriteLog(string kind, bool guardrail, string? vhost, string? method, string? target, int? status, string? detail) =>
        _host.Log.Write(new GatewayEvent(_spec.RunId, _spec.Member, _host.Log.Now, kind, guardrail, vhost, method, target, status, detail));

    /// <summary>Stops listening, revokes the run token and closes every connection the run had open.</summary>
    public async ValueTask DisposeAsync()
    {
        _host.Tokens.Revoke(_spec.RunId);
        _host.CloudPacer.Forget(_spec.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await _stop.CancelAsync();
        _listener.Stop();
        Task[] open;
        lock (_lock) open = [.. _connections];
        try
        {
            await Task.WhenAll(open.Append(_accept ?? Task.CompletedTask)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
        }
        _stop.Dispose();
    }
}
