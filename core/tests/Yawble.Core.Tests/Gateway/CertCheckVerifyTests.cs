using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// A tester's verify of the built-in certificate-check (OCSP/CRL) hosts, end to end through a run's gateway
/// (in memory: names resolve from a table, every port is a recording fake server, no socket). Every entry of
/// Gateway/CertCheckHosts.cs passes a plain-http absolute-form GET and POST on port 80 with no refusal row, no network ask
/// (the Needs you entry) and a counted cert-check row; *.microsoft.com only under /pki/. Every bypass input (lookalikes,
/// other ports, CONNECT, other methods, trailing dot, user info, %-encoding, IDN, a second or differing Host header, a
/// private resolved address, /pki/ cut short or elsewhere) is refused as for any other host and nothing reaches port 80.
/// </summary>
public class CertCheckVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    private sealed class RecordingRefusals : IHostRefusals
    {
        public ConcurrentQueue<string> Hosts { get; } = new();

        public HostAskOutcome Refused(string member, string host, string method, string? path)
        {
            Hosts.Enqueue(host);
            return HostAskOutcome.Asked;
        }
    }

    private sealed record Seen(int Port, string Method, string Target, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);

    private sealed class Rig : IAsyncDisposable
    {
        public required GatewayFixture F { get; init; }
        public required RunGateway Gateway { get; init; }
        public required long Run { get; init; }
        public RecordingRefusals Refusals { get; } = new();
        public ConcurrentQueue<Seen> Upstream { get; } = new();

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            await F.DisposeAsync();
        }
    }

    /// <summary>A concrete name for each entry: the exact name, or two names under a wildcard (one and two labels deep).</summary>
    private static IEnumerable<string> NamesOf(CertCheckHosts.Entry e) =>
        e.Pattern.StartsWith("*.", StringComparison.Ordinal) ? ["verify" + e.Pattern[1..], "a.b" + e.Pattern[1..]] : [e.Pattern];

    private static string PathOf(CertCheckHosts.Entry e) => e.PathPrefix is { } p ? p + "crl/verify.crl" : "/MFEwTzBNMEswSTAJBgUrDgMCGgUABBQ";

    private static readonly string[] Lookalikes =
    [
        "evil-lencr.org", "lencr.org.evil.com", "lencr.org", "ocsp.digicert.com.evil.example", "xocsp.digicert.com", "digicert.com",
        "www.microsoft.com.evil.example", "microsoft.com", "evilpki.goog", "pki.goog", "amazontrust.com.evil.example", "ocsp.identrust.com",
        "ocsp.msocsp.com.evil.example", "evil.example", "93.184.216.34",
    ];

    /// <summary>A gateway whose run allows no host at all; every listed and lookalike name resolves; ports 80, 443 and 8080 record.</summary>
    private static async Task<Rig> StartAsync(long run, params IPAddress[] addresses)
    {
        var f = await GatewayFixture.StartAsync();
        var rig = new Rig { F = f, Gateway = f.StartRun(run, allowHosts: []), Run = run };
        f.Host.Refusals = rig.Refusals;
        var resolved = addresses.Length == 0 ? [Public] : addresses;
        foreach (var name in CertCheckHosts.Entries.SelectMany(NamesOf).Concat(Lookalikes).Concat(["ocsp.digicert.com", "www.microsoft.com", "crl3.digicert.com", "x1.c.lencr.org", "r3.o.lencr.org", "o.pki.goog", "oneocsp.microsoft.com"]))
            f.Dialer!.AddName(name, resolved);
        foreach (var port in new[] { 80, 443, 8080 })
        {
            var p = port;
            f.Dialer!.Serve(p, async server =>
            {
                var head = await HttpWire.ReadHeadAsync(server, CancellationToken.None);
                if (head is null) return;
                var body = await HttpWire.ReadBodyAsync(server, head, 1 << 20, CancellationToken.None);
                rig.Upstream.Enqueue(new Seen(p, head.Method, head.Target, head.Headers, body));
                await HttpWire.WriteAsync(server,
                    "HTTP/1.1 200 OK\r\nContent-Type: application/ocsp-response\r\nContent-Length: 6\r\nConnection: keep-alive\r\n\r\nSIGNED",
                    CancellationToken.None);
                await server.FlushAsync(CancellationToken.None);
            });
        }
        return rig;
    }

    private static async Task<(string Status, string After)> SendAsync(RunGateway gateway, string request)
    {
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, request);
        using (client)
        {
            var bytes = new List<byte>();
            var buffer = new byte[4096];
            while (true)
            {
                using var timer = CancellationTokenSource.CreateLinkedTokenSource(Ct);
                timer.CancelAfter(TimeSpan.FromSeconds(30)); // a busy machine is slow, never silent: running out of it fails below
                int n;
                try
                {
                    n = await stream.ReadAsync(buffer, timer.Token);
                }
                catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
                {
                    Assert.Fail($"no reply within 30 s; read so far ({bytes.Count} bytes): {Encoding.Latin1.GetString(bytes.ToArray())}");
                    throw;
                }
                catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    break;
                }
                if (n == 0) break;
                bytes.AddRange(buffer.AsSpan(0, n).ToArray());
                var text = Encoding.Latin1.GetString(bytes.ToArray());
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0 && text.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } cl
                    && text.Length - end - 4 >= int.Parse(cl["Content-Length:".Length..].Trim())) break;
            }
            return (status, Encoding.Latin1.GetString(bytes.ToArray()));
        }
    }

    private static string Get(string url, string? host) =>
        $"GET {url} HTTP/1.1\r\n{(host is null ? "" : $"Host: {host}\r\n")}User-Agent: Microsoft-CryptoAPI/10.0\r\n\r\n";

    private static string OcspPost(string url, string host, string body = "0Q0O0M0K0I0\t") =>
        $"POST {url} HTTP/1.1\r\nHost: {host}\r\nContent-Type: application/ocsp-request\r\nContent-Length: {Encoding.Latin1.GetByteCount(body)}\r\n" +
        $"User-Agent: Microsoft-CryptoAPI/10.0\r\n\r\n{body}";

    private static void AssertPassed(Rig rig, string status, string method, string host, string pathAndQuery)
    {
        Assert.Equal("HTTP/1.1 200 OK", status);
        var seen = Assert.Single(rig.Upstream);
        Assert.Equal((80, method, pathAndQuery), (seen.Port, seen.Method, seen.Target));
        Assert.Equal(host, seen.Headers.Single(h => h.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)).Value);
        Assert.Empty(rig.Refusals.Hosts); // no network ask, so nothing in Needs you
        var events = rig.F.Log.Read(rig.Run);
        Assert.DoesNotContain(events, e => IsRefusal(e) || e.Guardrail);
        Assert.Contains(events, e => e.Kind == GatewayEventKinds.CertCheck && e.Status == 200 && e.Vhost == host);
    }

    private static bool IsRefusal(GatewayEvent e) =>
        e.Kind is GatewayEventKinds.HostDenied or GatewayEventKinds.ConnectDenied or GatewayEventKinds.PathDenied or GatewayEventKinds.BadRequest
            or GatewayEventKinds.Unauthorized;

    private static void AssertNothingForwarded(Rig rig, string status, string why)
    {
        Assert.False(status.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), $"{why}: {status}");
        Assert.DoesNotContain(rig.Upstream, s => s.Port == 80);
        Assert.DoesNotContain(rig.F.Dialer!.Dialed, d => d.Port == 80);
        Assert.DoesNotContain(rig.F.Log.Read(rig.Run), e => e.Kind == GatewayEventKinds.CertCheck);
    }

    // ------------------------------------------------------------------ every listed host passes, GET and POST

    public static TheoryData<string, string, string> EveryEntry()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var e in CertCheckHosts.Entries)
            foreach (var name in NamesOf(e))
                foreach (var method in new[] { "GET", "POST" })
                    data.Add(method, name, PathOf(e));
        return data;
    }

    [Theory]
    [MemberData(nameof(EveryEntry))]
    public async Task EveryEntryOfTheList_PassesPlainHttpOnPort80_WithNoRefusalNoAskNoNeedsYou(string method, string host, string path)
    {
        await using var rig = await StartAsync(1);
        var url = $"http://{host}{path}";
        var (status, rest) = await SendAsync(rig.Gateway, method == "GET" ? Get(url, host) : OcspPost(url, host));
        AssertPassed(rig, status, method, host, path);
        Assert.EndsWith("SIGNED", rest);
        if (method == "POST") Assert.Equal("0Q0O0M0K0I0\t", Encoding.Latin1.GetString(rig.Upstream.Single().Body));
    }

    [Fact]
    public void EveryHostTheSpecNames_IsOnTheList()
    {
        // The revocation hosts Windows asks for common https sites, and the major certificate authorities.
        foreach (var host in new[]
                 {
                     "ocsp.digicert.com", "crl3.digicert.com", "x1.c.lencr.org", "x2.c.lencr.org", "ye.c.lencr.org", "ye1.c.lencr.org",
                     "yr1.c.lencr.org", "yr2.c.lencr.org", "r3.i.lencr.org", "r3.o.lencr.org", "ocsp.rootg2.amazontrust.com", "crl.rootg2.amazontrust.com",
                     "ocsp.rootca1.amazontrust.com", "ocsp.r2m04.amazontrust.com", "crl.r2m04.amazontrust.com", "ocsp.globalsign.com",
                     "ocsp2.globalsign.com", "crl.globalsign.com", "c.pki.goog", "o.pki.goog", "ocsp.sectigo.com", "ocsp.entrust.net",
                     "crl.microsoft.com", "ocsp.msocsp.com", "ocsp.comodoca.com", "isrg.trustid.ocsp.identrust.com",
                 })
            Assert.True(CertCheckHosts.Find("GET", $"http://{host}{(host.EndsWith("microsoft.com", StringComparison.Ordinal) ? "/pki/x" : "/")}", [], 0) is not null, host);
        foreach (var authority in new[] { "Let's Encrypt", "DigiCert", "Amazon Trust Services", "GlobalSign", "Google Trust Services", "Sectigo", "Entrust", "Microsoft", "IdenTrust", "Comodo" })
            Assert.Contains(CertCheckHosts.Entries, e => e.Authority == authority);
    }

    // ------------------------------------------------------------------ the addendum's two end-to-end lines

    /// <summary>Addendum test 1: an OCSP POST and a CRL GET, absolute-form http to a listed host on port 80, get through.</summary>
    [Fact]
    public async Task Addendum1_AnOcspPostAndACrlGet_GetThrough_WithNoRefusalRowNoAskNoNeedsYou()
    {
        await using (var rig = await StartAsync(2))
        {
            var (status, rest) = await SendAsync(rig.Gateway, OcspPost("http://ocsp.digicert.com/", "ocsp.digicert.com"));
            AssertPassed(rig, status, "POST", "ocsp.digicert.com", "/");
            Assert.EndsWith("SIGNED", rest);
            Assert.Equal("application/ocsp-request", rig.Upstream.Single().Headers.Single(h => h.Key == "Content-Type").Value);
        }
        await using (var rig = await StartAsync(3))
        {
            var (status, _) = await SendAsync(rig.Gateway, Get("http://crl3.digicert.com/DigiCertGlobalRootG2.crl", "crl3.digicert.com"));
            AssertPassed(rig, status, "GET", "crl3.digicert.com", "/DigiCertGlobalRootG2.crl");
        }
    }

    public static TheoryData<string, string> Addendum2Requests => new()
    {
        { "PUT http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\nContent-Length: 2\r\n\r\nhi", "PUT" },
        { "DELETE http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "DELETE" },
        { "PATCH http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\nContent-Length: 0\r\n\r\n", "PATCH" },
        { "HEAD http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "HEAD" },
        { "OPTIONS http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "OPTIONS" },
        { "TRACE http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "TRACE" },
        { Get("http://www.microsoft.com/en-us/", "www.microsoft.com"), "microsoft.com outside /pki/" },
        { Get("http://oneocsp.microsoft.com/ocsp", "oneocsp.microsoft.com"), "microsoft.com OCSP outside /pki/ (the stated gap)" },
        { Get("http://ocsp.digicert.com:443/", "ocsp.digicert.com:443"), "port 443" },
        { Get("http://ocsp.digicert.com:8080/", "ocsp.digicert.com:8080"), "port 8080" },
        { "CONNECT ocsp.digicert.com:443 HTTP/1.1\r\nHost: ocsp.digicert.com:443\r\n\r\n", "CONNECT :443" },
        { "CONNECT ocsp.digicert.com:80 HTTP/1.1\r\nHost: ocsp.digicert.com:80\r\n\r\n", "CONNECT :80" },
        { Get("http://ocsp.digicert.com.evil.example/", "ocsp.digicert.com.evil.example"), "lookalike" },
        { OcspPost("http://ocsp.digicert.com.evil.example/", "ocsp.digicert.com.evil.example"), "lookalike POST" },
    };

    /// <summary>Addendum test 2: each is refused as for any other host: an ask and a refusal row, never a cert-check row or port 80.</summary>
    [Theory]
    [MemberData(nameof(Addendum2Requests))]
    public async Task Addendum2_EachOtherRequestToACertificateHost_IsRefused(string request, string why)
    {
        await using var rig = await StartAsync(4);
        var (status, _) = await SendAsync(rig.Gateway, request);
        AssertNothingForwarded(rig, status, why);
        Assert.Empty(rig.Upstream); // nor 443 nor 8080
        Assert.Contains(rig.F.Log.Read(4), IsRefusal);
    }

    // ------------------------------------------------------------------ bypass inputs (Find, then end to end)

    public static TheoryData<string, string> FindBypasses => new()
    {
        // lookalikes
        { "GET|http://evil-lencr.org/|", "evil-lencr.org" },
        { "GET|http://lencr.org.evil.com/|", "lencr.org.evil.com" },
        { "GET|http://lencr.org/|", "bare suffix lencr.org" },
        { "GET|http://ocsp.digicert.com.evil.example/|", "listed name as prefix" },
        { "GET|http://xocsp.digicert.com/|", "exact name with a prefix" },
        { "GET|http://digicert.com/|", "parent of an exact name" },
        { "GET|http://microsoft.com/pki/x|", "bare suffix microsoft.com" },
        { "GET|http://www.microsoft.com.evil.example/pki/x|", "microsoft lookalike" },
        { "GET|http://ocsp.identrust.com/|", "bare suffix of *.ocsp.identrust.com" },
        { "GET|http://93.184.216.34/|", "an address" },
        { "GET|http://[::1]/|", "an IPv6 literal" },
        // ports
        { "GET|http://ocsp.digicert.com:443/|", "port 443" },
        { "GET|http://ocsp.digicert.com:8080/|", "port 8080" },
        { "GET|http://ocsp.digicert.com:080/|", "port 080" },
        { "GET|http://ocsp.digicert.com:/|", "empty port" },
        { "GET|http://ocsp.digicert.com:80:80/|", "two ports" },
        { "GET|http://ocsp.digicert.com:0/|", "port 0" },
        { "GET|http://ocsp.digicert.com:+80/|", "port +80" },
        // methods
        { "CONNECT|ocsp.digicert.com:443|", "CONNECT" },
        { "CONNECT|http://ocsp.digicert.com/|", "CONNECT absolute" },
        { "PUT|http://ocsp.digicert.com/|", "PUT" },
        { "DELETE|http://ocsp.digicert.com/|", "DELETE" },
        { "HEAD|http://ocsp.digicert.com/|", "HEAD" },
        { "OPTIONS|http://ocsp.digicert.com/|", "OPTIONS" },
        { "PATCH|http://ocsp.digicert.com/|", "PATCH" },
        // trailing dot
        { "GET|http://ocsp.digicert.com./|", "trailing dot" },
        { "GET|http://ocsp.digicert.com.:80/|", "trailing dot and port" },
        { "GET|http://ocsp.digicert.com/|ocsp.digicert.com.", "trailing dot in Host" },
        { "GET|http://x1.c.lencr.org../|", "two trailing dots" },
        { "GET|http://x1..c.lencr.org/|", "empty label" },
        // user info
        { "GET|http://user@ocsp.digicert.com/|", "user" },
        { "GET|http://u:p@ocsp.digicert.com/|", "user and password" },
        { "GET|http://ocsp.digicert.com@evil.example/|", "listed name as user" },
        { "GET|http://evil.example@ocsp.digicert.com/|", "other name as user" },
        { "GET|http://ocsp.digicert.com:80@evil.example/|", "listed name and port as user" },
        // %-encoding and odd characters
        { "GET|http://ocsp%2edigicert.com/|", "%2e in the host" },
        { "GET|http://%6fcsp.digicert.com/|", "%6f in the host" },
        { "GET|http://ocsp.digicert.com%2f@evil.example/|", "%2f in the authority" },
        { "GET|http://ocsp.digicert.com\\@evil.example/|", "backslash" },
        { "GET|http://ocsp.digicert.com /|", "space" },
        { "GET|http://ocsp.digicert.com\t/|", "tab" },
        { "GET|http://ocsp.digicert.com#@evil.example/|", "fragment" },
        { "GET|http://ocsp.digicert.com?/|", "query right after the host" },
        // IDN and case
        { "GET|http://оcsp.digicert.com/|", "Cyrillic o" },
        { "GET|http://ｏcsp.digicert.com/|", "fullwidth o in the target" },
        { "GET|http://ocsp.digicert.com。/|", "ideographic full stop" },
        { "GET|http://xn--csp-ted.digicert.com/|", "an xn-- name" },
        // Host header
        { "GET|http://ocsp.digicert.com/|evil.example", "differing Host" },
        { "GET|http://ocsp.digicert.com/|ocsp.digicert.com:443", "Host on another port" },
        { "GET|http://ocsp.digicert.com/|ocsp.digicert.com,ocsp.digicert.com", "two Host headers, the same" },
        { "GET|http://ocsp.digicert.com/|ocsp.digicert.com,evil.example", "two Host headers, differing" },
        { "GET|http://ocsp.digicert.com/|user@ocsp.digicert.com", "user info in Host" },
        // not absolute-form http
        { "GET|https://ocsp.digicert.com/|", "https scheme" },
        { "GET|//ocsp.digicert.com/|", "scheme-relative" },
        { "GET|/|ocsp.digicert.com", "origin-form" },
        { "GET|http:/ocsp.digicert.com/|", "one slash" },
        { "GET|ftp://ocsp.digicert.com/|", "ftp" },
        // /pki/ cut short or elsewhere
        { "GET|http://www.microsoft.com/pki|", "/pki cut short" },
        { "GET|http://www.microsoft.com/pk/|", "/pk/" },
        { "GET|http://www.microsoft.com/|", "root" },
        { "GET|http://www.microsoft.com|", "no path" },
        { "GET|http://www.microsoft.com/x/pki/crl|", "/pki/ elsewhere" },
        { "GET|http://www.microsoft.com/?/pki/|", "/pki/ in the query" },
        { "GET|http://www.microsoft.com/x?p=/pki/|", "/pki/ in a query value" },
        { "GET|http://www.microsoft.com/pki/../en-us|", "/pki/.." },
        { "GET|http://www.microsoft.com/pki/./../x|", "/pki/./.." },
        { "GET|http://www.microsoft.com/pki/%2e%2e/x|", "/pki/%2e%2e" },
        { "GET|http://www.microsoft.com/pki/.%2E/x|", "/pki/.%2E" },
        { "GET|http://www.microsoft.com/pki/%2E./x|", "/pki/%2E." },
        { "GET|http://www.microsoft.com/pki%2f../x|", "/pki%2f.." },
        { "GET|http://www.microsoft.com/pki/%5c../x|", "/pki/%5c.." },
        { "GET|http://www.microsoft.com/pki//../x|", "/pki//.." },
        { "GET|http://www.microsoft.com/pki/..|", "/pki/.. at the end" },
        { "GET|http://www.microsoft.com/%70ki/x|", "%70ki" },
    };

    private static (string Method, string Target, List<KeyValuePair<string, string>> Headers) ParseCase(string c)
    {
        var parts = c.Split('|');
        var headers = parts[2].Length == 0 ? [] : parts[2].Split(',').Select(h => new KeyValuePair<string, string>("Host", h)).ToList();
        return (parts[0], parts[1], headers);
    }

    [Theory]
    [MemberData(nameof(FindBypasses))]
    public void ABypassInput_IsNoCertificateCheck(string input, string why)
    {
        var (method, target, headers) = ParseCase(input);
        Assert.True(CertCheckHosts.Find(method, target, headers, 0) is null, why);
    }

    [Theory]
    [MemberData(nameof(FindBypasses))]
    public async Task ABypassInput_EndToEnd_IsNotForwardedToPort80(string input, string why)
    {
        var (method, target, headers) = ParseCase(input);
        if (target.Any(c => c > 0x7e || c is ' ' or '\t')) return; // cannot be sent on an ASCII request line; Find covers it
        await using var rig = await StartAsync(5);
        var request = new StringBuilder($"{method} {target} HTTP/1.1\r\n");
        foreach (var h in headers) request.Append("Host: ").Append(h.Value).Append("\r\n");
        if (method is "POST" or "Post" or "PUT" or "PATCH") request.Append("Content-Length: 0\r\n");
        request.Append("\r\n");
        var (status, _) = await SendAsync(rig.Gateway, request.ToString());
        AssertNothingForwarded(rig, status, why);
    }

    /// <summary>
    /// Pinned (not a bypass): the gateway's wire reader upper-cases the method (HttpWire, before this change), so "get" and
    /// "Post" are read as GET and POST and pass as certificate checks; upstream sees the upper-case method only.
    /// Find itself takes only the exact upper-case names.
    /// </summary>
    [Theory]
    [InlineData("get", "GET")]
    [InlineData("Post", "POST")]
    public async Task ALowerCaseMethod_IsReadAsItsUpperCase_AndGoesUpstreamUpperCase(string sent, string upstream)
    {
        Assert.Null(CertCheckHosts.Find(sent, "http://ocsp.digicert.com/", [], 0));
        await using var rig = await StartAsync(12);
        var (status, _) = await SendAsync(rig.Gateway, $"{sent} http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\nContent-Length: 0\r\n\r\n");
        AssertPassed(rig, status, upstream, "ocsp.digicert.com", "/");
    }

    [Fact]
    public void AnOversizedBody_IsNoCertificateCheck()
    {
        Assert.NotNull(CertCheckHosts.Find("POST", "http://ocsp.digicert.com/", [], CertCheckHosts.MaxRequestBody));
        Assert.Null(CertCheckHosts.Find("POST", "http://ocsp.digicert.com/", [], CertCheckHosts.MaxRequestBody + 1));
    }

    // ------------------------------------------------------------------ the same name, written other ways, still passes

    [Theory]
    [InlineData("http://OCSP.DIGICERT.COM/x", "OCSP.DIGICERT.COM", "ocsp.digicert.com")]
    [InlineData("http://ocsp.digicert.com:80/x", "ocsp.digicert.com:80", "ocsp.digicert.com")]
    [InlineData("http://ocsp.digicert.com/x", null, "ocsp.digicert.com")]
    [InlineData("hTTp://X1.c.LENCR.org/x", "x1.C.lencr.ORG:80", "x1.c.lencr.org")]
    [InlineData("http://WWW.Microsoft.COM/PKI/x", "www.microsoft.com", "www.microsoft.com")] // the /pki/ prefix is matched without case
    public async Task CaseAndAnExplicitPort80_AreTheSameName(string url, string? host, string upstreamHost)
    {
        await using var rig = await StartAsync(6);
        var (status, _) = await SendAsync(rig.Gateway, Get(url, host));
        var path = url[(url.IndexOf('/', 8))..];
        AssertPassed(rig, status, "GET", upstreamHost, path);
    }

    [Fact]
    public async Task AnAtSignInThePath_StillGoesToTheListedHostOnly()
    {
        await using var rig = await StartAsync(7);
        var (status, _) = await SendAsync(rig.Gateway, Get("http://ocsp.digicert.com/@evil.example/x", "ocsp.digicert.com"));
        AssertPassed(rig, status, "GET", "ocsp.digicert.com", "/@evil.example/x");
        Assert.All(rig.F.Dialer!.Dialed, d => Assert.Equal((Public.ToString(), 80), d));
    }

    // ------------------------------------------------------------------ what goes upstream

    [Fact]
    public async Task OnlyTheFewRequestHeadersGoUpstream_NoCredentialProxyOrForwardingHeader()
    {
        await using var rig = await StartAsync(8);
        var request = "POST http://o.pki.goog/wr2 HTTP/1.1\r\nHost: o.pki.goog\r\nContent-Type: application/ocsp-request\r\nContent-Length: 3\r\n"
                      + "Authorization: Bearer secret-token\r\nProxy-Authorization: Basic eDpzZWNyZXQ=\r\nCookie: s=1\r\nX-Forwarded-For: 10.0.0.1\r\n"
                      + "X-Api-Key: k\r\nUpgrade: websocket\r\nConnection: keep-alive, Upgrade\r\nTransfer-Encoding-Hint: x\r\nAccept: */*\r\n\r\nabc";
        var (status, rest) = await SendAsync(rig.Gateway, request);
        AssertPassed(rig, status, "POST", "o.pki.goog", "/wr2");
        var sent = rig.Upstream.Single().Headers.Select(h => h.Key).ToList();
        Assert.Equal(["Host", "Accept", "Content-Type", "Content-Length", "Connection"], sent);
        Assert.Equal("close", rig.Upstream.Single().Headers.Single(h => h.Key == "Connection").Value);
        Assert.Contains("Connection: close", rest);
        Assert.DoesNotContain("keep-alive", rest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(rig.F.Log.Read(8), e => (e.Detail ?? "").Contains("secret", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ a private resolved address

    [Theory]
    [InlineData("10.0.0.7")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.1.1")]
    [InlineData("172.16.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("::ffff:10.0.0.7")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    public async Task AListedHostResolvingToAPrivateAddress_IsNeverDialed_NorAsked(string address)
    {
        await using var rig = await StartAsync(9, IPAddress.Parse(address));
        var (status, _) = await SendAsync(rig.Gateway, Get("http://ocsp.digicert.com/", "ocsp.digicert.com"));
        Assert.StartsWith("HTTP/1.1 502", status);
        Assert.Empty(rig.F.Dialer!.Dialed);
        Assert.Empty(rig.Upstream);
        Assert.Empty(rig.Refusals.Hosts);
        Assert.DoesNotContain(rig.F.Log.Read(9), e => e.Kind == GatewayEventKinds.CertCheck);
    }

    [Fact]
    public async Task APublicAndAPrivateAddressTogether_IsNeverDialed()
    {
        await using var rig = await StartAsync(10, Public, IPAddress.Parse("10.0.0.7"));
        var (status, _) = await SendAsync(rig.Gateway, Get("http://ocsp.digicert.com/", "ocsp.digicert.com"));
        Assert.StartsWith("HTTP/1.1 502", status);
        Assert.Empty(rig.F.Dialer!.Dialed);
    }

    // ------------------------------------------------------------------ counted rows

    [Fact]
    public async Task RepeatedChecks_AreOneCountedRowPerHostAndStatus()
    {
        await using var rig = await StartAsync(11);
        for (var i = 0; i < 4; i++) await SendAsync(rig.Gateway, Get("http://x1.c.lencr.org/", "x1.c.lencr.org"));
        await SendAsync(rig.Gateway, OcspPost("http://r3.o.lencr.org/", "r3.o.lencr.org"));
        var rows = rig.F.Log.Read(11).Where(e => e.Kind == GatewayEventKinds.CertCheck).ToList();
        Assert.Equal(4, rows.Single(r => r.Vhost == "x1.c.lencr.org").Count);
        Assert.Equal(1, rows.Single(r => r.Vhost == "r3.o.lencr.org").Count);
        Assert.All(rows, r => Assert.False(IsRefusal(r) || r.Guardrail));
    }

    // ------------------------------------------------------------------ network.certCheckHosts

    [Fact]
    public void NetworkCertCheckHosts_HasItsJsonShape()
    {
        var json = JsonNode.Parse(CertCheckHosts.ToJson().ToJsonString())!.AsObject();
        Assert.Equal(["port", "methods", "hosts"], json.Select(p => p.Key));
        Assert.Equal(80, json["port"]!.GetValue<int>());
        Assert.Equal(["GET", "POST"], json["methods"]!.AsArray().Select(m => m!.GetValue<string>()));
        var hosts = json["hosts"]!.AsArray();
        Assert.Equal(CertCheckHosts.Entries.Count, hosts.Count);
        Assert.Equal(CertCheckHosts.Entries.Count, hosts.Select(h => h!["pattern"]!.GetValue<string>()).Distinct().Count());
        foreach (var (h, e) in hosts.Zip(CertCheckHosts.Entries))
        {
            Assert.Equal(["pattern", "authority", "pathPrefix"], h!.AsObject().Select(p => p.Key));
            Assert.Equal(e.Pattern, h["pattern"]!.GetValue<string>());
            Assert.Equal(e.Authority, h["authority"]!.GetValue<string>());
            Assert.Equal(e.PathPrefix, h["pathPrefix"]?.GetValue<string>());
        }
        Assert.Equal(["*.microsoft.com"], CertCheckHosts.Entries.Where(e => e.PathPrefix is not null).Select(e => e.Pattern));
        Assert.Equal("/pki/", CertCheckHosts.Entries.Single(e => e.Pattern == "*.microsoft.com").PathPrefix);
    }

    [Fact]
    public void NetworkCertCheckHosts_IsAnRpcTheShellKnows()
    {
        var root = Binaries.RepoRoot;
        Assert.Contains("\"network.certCheckHosts\" =>", File.ReadAllText(Path.Combine(root, "core", "src", "Yawble.Core", "Ipc", "RpcDispatcher.cs")));
        Assert.Contains("'network.certCheckHosts'", File.ReadAllText(Path.Combine(root, "shell", "src", "shared", "methods.ts")));
    }
}
