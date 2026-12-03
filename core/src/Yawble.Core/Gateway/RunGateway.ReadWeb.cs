using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Yawble.Core.Gateway;

/// <summary>
/// Read the web: for a run whose team has it on (<see cref="RunGatewaySpec.ReadWeb"/>), a CONNECT to an https host that
/// is not on the run's allowlist is not refused but read through the gateway:
/// <list type="number">
/// <item>The name is resolved once and EVERY address checked (<see cref="ReadWebAddressProblem"/>): loopback, private,
/// link-local (169.254.169.254), CGNAT, ULA, IPv4-mapped/compatible/NAT64/6to4 forms of those, multicast and reserved are
/// refused. The gateway then dials exactly the addresses it checked, never resolving again (no DNS rebinding).</item>
/// <item>A passthrough host (the team's list) is a plain tunnel to those addresses, as an allowlisted host is.</item>
/// <item>Otherwise the gateway answers the TLS handshake itself with a certificate for the host signed by this computer's
/// Read the web CA (<see cref="ReadWebCa"/>; only that team's runs trust it) and reads each request inside: GET or HEAD
/// exactly (methods are case-sensitive), no body (any Content-Length above 0 or any Transfer-Encoding), no
/// method-override header, a URL of at most <see cref="MaxUrlBytes"/> bytes, the Host the tunnel was opened for. Each is
/// sent to the real site over TLS validated against the system's roots (any certificate error refuses the request: it is
/// never passed through), redirects are not followed (the client's next hop is a new CONNECT, checked again), and the
/// response is passed back up to the per-response and per-run caps. Anything else is a 403 naming the method and host,
/// with ONE network ask per host and run (the existing ask path, <see cref="IHostRefusals"/>).</item>
/// </list>
/// Every request is logged (gateway_events kind read-web or read-web-denied): run, member (Team/Name), method, the full
/// URL with secret-looking query values masked, status and bytes.
/// </summary>
public sealed partial class RunGateway
{
    /// <summary>The longest URL (https://host/path?query, in UTF-8 bytes) read through Read the web.</summary>
    public const int MaxUrlBytes = 2048;

    /// <summary>Headers that ask a server to treat a GET as another method: refused inside a Read the web tunnel.</summary>
    public static readonly IReadOnlyList<string> MethodOverrideHeaders = ["X-HTTP-Method-Override", "X-HTTP-Method", "X-Method-Override"];

    private long _readWebBytes;
    private readonly HashSet<string> _readWebAsked = new(StringComparer.OrdinalIgnoreCase);

    private bool ReadWebOn => _spec.ReadWeb is { On: true } && _host.ReadWebCa is not null;

    /// <summary>Response bytes this run has read through Read the web.</summary>
    internal long ReadWebBytes => Interlocked.Read(ref _readWebBytes);

    private static string NormalizeHost(string host) => host.ToLowerInvariant();

    private async Task ReadWebConnectAsync(Stream s, WireRequest head, string host, int port, Func<string, string?, Task> refuse, CancellationToken ct)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dialer.ResolveAsync(host, ct);
        }
        catch (SocketException e)
        {
            await refuse("name did not resolve: " + e.SocketErrorCode, null);
            return;
        }
        if (addresses.Length == 0)
        {
            await refuse("name did not resolve", null);
            return;
        }
        foreach (var a in addresses)
        {
            if (ReadWebAddressProblem(a) is { } problem)
            {
                await refuse($"read the web: {host} resolves to {a}, {problem}",
                    $"{host} resolves to {problem}: such an address is never reached from a run");
                return;
            }
        }

        if (_spec.ReadWeb!.Passthrough.Contains(host, StringComparer.OrdinalIgnoreCase))
        {
            await PassthroughAsync(s, head, addresses, port, ct);
            return;
        }

        var ca = _host.ReadWebCa!;
        X509Certificate2 leaf;
        try
        {
            leaf = ca.LeafFor(host);
        }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or Credentials.CredentialStoreException or IOException or UnauthorizedAccessException)
        {
            Write(GatewayEventKinds.UpstreamError, false, host, "CONNECT", head.Target, 502, "read the web: no certificate could be made: " + e.Message);
            await HttpWire.RespondJsonAsync(s, 502, "Bad Gateway", Error($"CONNECT {head.Target}: Read the web could not start (its certificate authority is not available)"), false, ct);
            return;
        }
        Write(GatewayEventKinds.ConnectAllowed, false, host, "CONNECT", head.Target, 200, "read the web: read through the gateway (GET and HEAD only)");
        await HttpWire.WriteAsync(s, "HTTP/1.1 200 Connection Established\r\n\r\n", ct);
        await s.FlushAsync(ct);

        await using var tls = new SslStream(s, leaveInnerStreamOpen: true);
        try
        {
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(_host.Options.ReadWebHandshakeTimeout);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = leaf,
                ClientCertificateRequired = false,
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            }, timer.Token);
        }
        catch (Exception e) when (e is AuthenticationException or IOException or OperationCanceledException or System.ComponentModel.Win32Exception && !ct.IsCancellationRequested)
        {
            HandshakeRefused(host, head.Target, e.GetType().Name);
            return;
        }

        using var upstream = new HttpClient(ReadWebHandler(addresses, port), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            WireRequest? inner;
            try
            {
                inner = await HttpWire.ReadHeadAsync(tls, _host.Options.RequestHeadTimeout, ct);
            }
            catch (WireException e)
            {
                Write(GatewayEventKinds.BadRequest, false, host, null, null, e.Status, "read the web: " + e.Message);
                await HttpWire.RespondJsonAsync(tls, e.Status, HttpWire.Reason(e.Status), Error(e.Message), false, ct);
                return;
            }
            catch (Exception e) when (first && e is AuthenticationException or IOException && !ct.IsCancellationRequested)
            {
                // TLS 1.3: the gateway's side of the handshake ends before the client has checked the certificate, so a
                // client that refuses it says so (an alert) on the first read.
                HandshakeRefused(host, head.Target, e.GetType().Name);
                return;
            }
            if (inner is null)
            {
                // Closed right after the handshake without a request: how a client that refused the certificate without
                // an alert ends (an idle kept-alive tunnel closes after its requests, not before the first).
                if (first) HandshakeRefused(host, head.Target, "the connection closed before any request");
                return;
            }
            first = false;
            if (!await ReadWebRequestAsync(tls, inner, host, port, upstream, ct)) return;
        }
    }

    /// <summary>
    /// The client refused the stand-in certificate: it pins its certificates, or it does not use the CA the run was given
    /// (a program with its own trust store). Its own TLS error is what the run sees; the log line says what the person can do.
    /// </summary>
    private void HandshakeRefused(string host, string target, string what) =>
        Write(GatewayEventKinds.ReadWebHandshake, true, host, "CONNECT", target, 502,
            $"read the web: the client ended the TLS handshake for {host} (it pins its certificates or does not trust the Read the web CA): " +
            $"{what}. The person can make {host} a passthrough host (a plain tunnel) for this team.");

    private async Task PassthroughAsync(Stream s, WireRequest head, IPAddress[] addresses, int port, CancellationToken ct)
    {
        Stream up;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_host.Options.ConnectTimeout);
            up = await Dialer.ConnectAsync(addresses, port, timeout.Token);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            Write(GatewayEventKinds.UpstreamError, false, null, "CONNECT", head.Target, 502, e.Message);
            await HttpWire.RespondJsonAsync(s, 502, "Bad Gateway", Error("could not connect"), false, ct);
            return;
        }
        await using var _ = up;
        Write(GatewayEventKinds.ConnectAllowed, false, null, "CONNECT", head.Target, 200, "read the web: passthrough host (a plain tunnel)");
        await HttpWire.WriteAsync(s, "HTTP/1.1 200 Connection Established\r\n\r\n", ct);
        await s.FlushAsync(ct);
        await Task.WhenAny(s.CopyToAsync(up, ct), up.CopyToAsync(s, ct));
    }

    /// <summary>
    /// The upstream client of one tunnel: it dials only the addresses checked at CONNECT (ConnectCallback; no DNS of its
    /// own), validates the site's certificate (the system's roots; a test's roots in tests), follows no redirect, keeps
    /// the bytes as sent (no decompression) and holds no cookies.
    /// </summary>
    private SocketsHttpHandler ReadWebHandler(IPAddress[] addresses, int port)
    {
        var roots = _host.Options.ReadWebUpstreamRoots;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = _host.Options.ConnectTimeout,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectCallback = async (_, ct) =>
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_host.Options.ConnectTimeout);
                return await Dialer.ConnectAsync(addresses, port, timeout.Token);
            },
        };
        if (roots is not null)
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, errors) => ValidAgainst(cert, errors, roots),
            };
        return handler;
    }

    /// <summary>A test's validation: the same checks as the system's (name, chain, dates), against the given roots only.</summary>
    private static bool ValidAgainst(X509Certificate? cert, SslPolicyErrors errors, X509Certificate2Collection roots)
    {
        if (cert is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        var c2 = cert as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return chain.Build(c2);
    }

    /// <summary>One request inside a Read the web tunnel. Returns whether the tunnel may read another.</summary>
    private async Task<bool> ReadWebRequestAsync(Stream tls, WireRequest head, string host, int port, HttpClient upstream, CancellationToken ct)
    {
        var authority = port == 443 ? host : $"{host}:{port}";
        var method = head.RawMethod ?? head.Method;
        var target = head.Target;
        var url = target.StartsWith('/') ? $"https://{authority}{target}" : target;
        var shown = MaskUrl(url);
        var path = target.StartsWith('/') ? target.Split('?')[0] : null;

        async Task<bool> Deny(int status, string why, bool ask = false)
        {
            var told = $"{method} {Redact(shown)} refused: {why}";
            if (ask) told += ". " + await ReadWebAskAsync(host, head.Method, path, ct);
            WriteEvent(GatewayEventKinds.ReadWebDenied, true, host, method, shown, status, why, null);
            // The connection closes: a refused request may carry a body that was not read.
            await HttpWire.RespondJsonAsync(tls, status, HttpWire.Reason(status), Error(told), false, ct);
            return false;
        }

        if (!target.StartsWith('/'))
            return await Deny(400, "inside a Read the web tunnel a request names a path (origin form), not a full URL");
        if (method is not ("GET" or "HEAD"))
        {
            if (method.Equals("GET", StringComparison.OrdinalIgnoreCase) || method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                return await Deny(400, $"the method '{method}' is not GET or HEAD (method names are case-sensitive)");
            return await Deny(403, $"Read the web only reads: GET and HEAD. {method} to {host} is not allowed", ask: true);
        }
        foreach (var name in MethodOverrideHeaders)
            if (head.Headers.Any(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return await Deny(403, $"the {name} header is refused: Read the web only reads (GET and HEAD)");
        if (head.Headers.Any(h => h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)))
            return await Deny(400, "a request body (Transfer-Encoding) is refused: Read the web sends GET and HEAD without one");
        var lengths = head.Headers.Where(h => h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
        if (lengths.Count > 1 || lengths.Count == 1 && !(long.TryParse(lengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length == 0))
            return await Deny(400, "a request body (Content-Length) is refused: Read the web sends GET and HEAD without one");
        if (Encoding.UTF8.GetByteCount(url) > MaxUrlBytes)
            return await Deny(414, $"the URL is longer than {MaxUrlBytes} bytes");
        var hostHeader = head.Header("Host");
        if (head.Headers.Count(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) > 1
            || hostHeader is not null && !hostHeader.Equals(authority, StringComparison.OrdinalIgnoreCase) && !hostHeader.Equals($"{host}:{port}", StringComparison.OrdinalIgnoreCase))
            return await Deny(421, $"the Host header is not {host}: a tunnel reads only the host it was opened for");
        var room = Math.Min(_host.Options.ReadWebMaxResponseBytes, _host.Options.ReadWebMaxRunBytes - ReadWebBytes);
        if (room <= 0)
            return await Deny(403, $"this run has read its total of {_host.Options.ReadWebMaxRunBytes} bytes through Read the web");

        using var request = new HttpRequestMessage(new HttpMethod(method), url) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        foreach (var (name, value) in head.Headers)
        {
            if (HttpWire.HopByHop.Contains(name) || name.Equals("Host", StringComparison.OrdinalIgnoreCase) || name.Equals("Expect", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)) continue;
            request.Headers.TryAddWithoutValidation(name, value);
        }

        HttpResponseMessage response;
        try
        {
            response = await upstream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e) when (!ct.IsCancellationRequested)
        {
            var certificate = e.HttpRequestError == HttpRequestError.SecureConnectionError || e.InnerException is AuthenticationException;
            var why = certificate
                ? $"the TLS connection to {host} failed or its certificate did not validate against this computer's trusted roots: refused, never passed through"
                : $"{host} could not be reached ({e.HttpRequestError})";
            WriteEvent(GatewayEventKinds.ReadWebDenied, certificate, host, method, shown, 502, why, null);
            await HttpWire.RespondJsonAsync(tls, 502, "Bad Gateway", Error($"{method} {Redact(shown)}: {why}"), false, ct);
            return false;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            WriteEvent(GatewayEventKinds.ReadWebDenied, false, host, method, shown, 504, "timed out", null);
            await HttpWire.RespondJsonAsync(tls, 504, "Gateway Timeout", Error($"{method} {Redact(shown)}: {host} did not answer in time"), false, ct);
            return false;
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var declared = response.Content.Headers.ContentLength;
            var noBody = method == "HEAD" || status is 204 or 304 || status < 200;
            if (!noBody && declared is { } big && big > room)
            {
                var why = big > _host.Options.ReadWebMaxResponseBytes
                    ? $"the response is {big} bytes, over the {_host.Options.ReadWebMaxResponseBytes}-byte cap per response"
                    : $"the response is {big} bytes, more than this run has left of its {_host.Options.ReadWebMaxRunBytes}-byte total";
                WriteEvent(GatewayEventKinds.ReadWebDenied, true, host, method, shown, 502, why, 0);
                await HttpWire.RespondJsonAsync(tls, 502, "Bad Gateway", Error($"{method} {Redact(shown)}: {why}"), false, ct);
                return false;
            }

            var keepAlive = head.KeepAlive;
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(response.ReasonPhrase ?? HttpWire.Reason(status)).Append("\r\n");
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (HttpWire.HopByHop.Contains(name) || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Alt-Svc", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var v in values) sb.Append(name).Append(": ").Append(v).Append("\r\n");
            }
            var chunked = !noBody && declared is null;
            if (declared is { } l) sb.Append("Content-Length: ").Append(l).Append("\r\n");
            else if (chunked) sb.Append("Transfer-Encoding: chunked\r\n");
            sb.Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n\r\n");
            await HttpWire.WriteAsync(tls, sb.ToString(), ct);
            await tls.FlushAsync(ct);
            if (noBody)
            {
                WriteEvent(GatewayEventKinds.ReadWeb, false, host, method, shown, status, null, 0);
                return keepAlive;
            }

            long sent = 0;
            await using var from = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[16 * 1024];
            int n;
            while ((n = await from.ReadAsync(buffer, ct)) > 0)
            {
                if (sent + n > room)
                {
                    // Over the cap mid-stream (no length was declared): what fits goes out, then the connection is cut
                    // without the last chunk, so the client sees a truncated response, never a complete-looking one.
                    var fits = (int)(room - sent);
                    if (fits > 0)
                    {
                        await WriteChunkAsync(tls, buffer, fits, chunked, ct);
                        sent += fits;
                        Interlocked.Add(ref _readWebBytes, fits);
                    }
                    WriteEvent(GatewayEventKinds.ReadWebDenied, true, host, method, shown, status,
                        $"response cut at {sent} bytes: over the cap ({_host.Options.ReadWebMaxResponseBytes} bytes per response, {_host.Options.ReadWebMaxRunBytes} per run)", sent);
                    return false;
                }
                await WriteChunkAsync(tls, buffer, n, chunked, ct);
                sent += n;
                Interlocked.Add(ref _readWebBytes, n);
            }
            if (chunked) await HttpWire.WriteAsync(tls, "0\r\n\r\n", ct);
            await tls.FlushAsync(ct);
            WriteEvent(GatewayEventKinds.ReadWeb, false, host, method, shown, status, null, sent);
            return keepAlive;
        }
    }

    private static async Task WriteChunkAsync(Stream s, byte[] buffer, int n, bool chunked, CancellationToken ct)
    {
        if (chunked)
        {
            await HttpWire.WriteAsync(s, n.ToString("X", CultureInfo.InvariantCulture) + "\r\n", ct);
            await s.WriteAsync(buffer.AsMemory(0, n), ct);
            await HttpWire.WriteAsync(s, "\r\n", ct);
        }
        else
        {
            await s.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        await s.FlushAsync(ct);
    }

    /// <summary>The network ask for a host whose non-read request was refused: once per host and run, through the existing ask path.</summary>
    private async Task<string> ReadWebAskAsync(string host, string method, string? path, CancellationToken ct)
    {
        bool first;
        lock (_readWebAsked) first = _readWebAsked.Add(host);
        return first
            ? await AllowlistRefusalAsync(host, method, path, ct)
            : $"{host} is only readable (GET and HEAD) for this run; the person was already asked about it in this run. Do not retry in a loop.";
    }

    /// <summary>The URL as logged and told: user:password and secret-looking query values masked, then every known secret.</summary>
    internal static string MaskUrl(string url) => Connections.SecretScrubber.Scrub(Integrations.McpImporter.MaskUrl(url, []));

    private void WriteEvent(string kind, bool guardrail, string? host, string? method, string? target, int? status, string? detail, long? bytes)
    {
        if (_spec.Quiet) return;
        _host.Log.Write(new GatewayEvent(_spec.RunId, _spec.Member, _host.Log.Now, kind, guardrail, host, method, target, status, detail) { Bytes = bytes });
    }

    /// <summary>
    /// Why Read the web never reaches <paramref name="address"/> (null when it may): every non-public range, also in its
    /// IPv6 forms (IPv4-mapped, IPv4-compatible, NAT64 64:ff9b::/96, 6to4 2002::/16, Teredo), and any IPv6 address
    /// outside global unicast 2000::/3.
    /// </summary>
    public static string? ReadWebAddressProblem(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IsPrivate(address)) return "a loopback, private, link-local, carrier-grade NAT or unspecified address";
        var b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork) return V4Problem(b);
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return "not an IP address";
        if (address.IsIPv6Multicast) return "a multicast address";
        if (b.Take(12).All(x => x == 0)) return "an IPv4-compatible IPv6 address";
        if (b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) // NAT64 64:ff9b::/96 and 64:ff9b:1::/48
            return "a NAT64 address";
        if (b[0] == 0x20 && b[1] == 0x02) // 6to4: the IPv4 address is bytes 2..5
            return V4Problem(b[2..6]) is { } inner ? $"a 6to4 address of {inner}" : null;
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0) return "a Teredo address";
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return "a documentation address";
        if ((b[0] & 0xE0) != 0x20) return "not a global unicast IPv6 address";
        return null;
    }

    private static string? V4Problem(byte[] b)
    {
        var v4 = new IPAddress(b);
        if (IsPrivate(v4)) return "a loopback, private, link-local, carrier-grade NAT or unspecified address";
        if (b[0] >= 224) return "a multicast, reserved or broadcast address";
        if (b[0] == 192 && b[1] == 0 && b[2] == 0) return "an IETF protocol address (192.0.0.0/24)";
        if (b[0] == 198 && b[1] is 18 or 19) return "a benchmarking address (198.18.0.0/15)";
        if (b[0] == 192 && b[1] == 0 && b[2] == 2 || b[0] == 198 && b[1] == 51 && b[2] == 100 || b[0] == 203 && b[1] == 0 && b[2] == 113)
            return "a documentation address";
        return null;
    }
}
