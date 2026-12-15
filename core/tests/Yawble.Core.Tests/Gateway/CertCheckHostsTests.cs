using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Certificate checks (OCSP/CRL): a plain-http GET or POST on port 80 to a built-in host reaches it from every run,
/// with no refusal row and no network ask; every bypass input (a lookalike, a trailing dot, user info, a Host header naming
/// another host, another port, CONNECT, another method, a Microsoft path outside /pki/) is refused as before. All on the
/// in-memory gateway: names resolve from a table and port 80 is a fake server, no socket.
/// </summary>
public class CertCheckHostsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    /// <summary>The network asks as the gateway reports to them: every refusal it would have asked the person about.</summary>
    private sealed class RecordingRefusals : IHostRefusals
    {
        public ConcurrentQueue<string> Hosts { get; } = new();

        public HostAskOutcome Refused(string member, string host, string method, string? path)
        {
            Hosts.Enqueue(host);
            return HostAskOutcome.Asked;
        }
    }

    private sealed record Seen(string Method, string Target, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[] Body);

    private sealed class Rig : IAsyncDisposable
    {
        public required GatewayFixture F { get; init; }
        public required RunGateway Gateway { get; init; }
        public RecordingRefusals Refusals { get; } = new();
        public ConcurrentQueue<Seen> Upstream { get; } = new();

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            await F.DisposeAsync();
        }
    }

    /// <summary>A gateway whose run allows no host at all, every listed name resolving to a public address, port 80 a fake CA.</summary>
    private static async Task<Rig> StartAsync(long run, IPAddress? address = null)
    {
        var f = await GatewayFixture.StartAsync();
        var rig = new Rig { F = f, Gateway = f.StartRun(run, allowHosts: []) };
        f.Host.Refusals = rig.Refusals;
        foreach (var name in new[]
                 {
                     "ocsp.digicert.com", "crl3.digicert.com", "crl4.digicert.com", "x1.c.lencr.org", "x2.c.lencr.org", "ye.c.lencr.org",
                     "ye1.c.lencr.org", "yr1.c.lencr.org", "yr2.c.lencr.org", "r3.o.lencr.org", "r3.i.lencr.org",
                     "ocsp.rootg2.amazontrust.com", "crl.rootg2.amazontrust.com", "ocsp.rootca1.amazontrust.com", "ocsp.r2m04.amazontrust.com",
                     "crl.r2m04.amazontrust.com", "ocsp.globalsign.com", "ocsp2.globalsign.com", "crl.globalsign.com", "c.pki.goog", "o.pki.goog",
                     "ocsp.sectigo.com", "ocsp.comodoca.com", "ocsp.entrust.net", "isrg.trustid.ocsp.identrust.com", "www.microsoft.com",
                     "crl.microsoft.com", "ocsp.msocsp.com", "evil.example", "xocsp.digicert.com", "ocsp.digicert.com.evil.example", "lencr.org",
                     "lencr.org.evil.example",
                 })
            f.Dialer!.AddName(name, address ?? Public);
        f.Dialer!.Serve(80, async server =>
        {
            var head = await HttpWire.ReadHeadAsync(server, CancellationToken.None);
            if (head is null) return;
            var body = await HttpWire.ReadBodyAsync(server, head, 1 << 20, CancellationToken.None);
            rig.Upstream.Enqueue(new Seen(head.Method, head.Target, head.Headers, body));
            await HttpWire.WriteAsync(server,
                "HTTP/1.1 200 OK\r\nContent-Type: application/ocsp-response\r\nContent-Length: 6\r\nConnection: keep-alive\r\nKeep-Alive: timeout=5\r\n\r\nSIGNED",
                CancellationToken.None);
            await server.FlushAsync(CancellationToken.None);
        });
        return rig;
    }

    /// <summary>A raw request's status line and everything after it, read to the end or to the first complete JSON error.</summary>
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
                timer.CancelAfter(TimeSpan.FromSeconds(30)); // a busy machine is slow, never silent
                int n;
                try
                {
                    n = await stream.ReadAsync(buffer, timer.Token);
                }
                catch (OperationCanceledException) when (!Ct.IsCancellationRequested && !Encoding.UTF8.GetString(bytes.ToArray()).Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    // Not even a whole head arrived: that is a partial reply, not a refusal that ended the connection.
                    Assert.Fail($"no complete reply head within 30 s; read so far ({bytes.Count} bytes): {Encoding.UTF8.GetString(bytes.ToArray())}");
                    throw;
                }
                catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    break; // a refusal on a kept-alive connection: nothing more comes
                }
                if (n == 0) break;
                bytes.AddRange(buffer.AsSpan(0, n).ToArray());
                var text = Encoding.UTF8.GetString(bytes.ToArray());
                var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0 && text.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) is { } cl
                    && text.Length - end - 4 >= int.Parse(cl["Content-Length:".Length..].Trim())) break;
            }
            return (status, Encoding.UTF8.GetString(bytes.ToArray()));
        }
    }

    private static string Get(string url, string? host = null) =>
        $"GET {url} HTTP/1.1\r\n{(host is null ? "" : $"Host: {host}\r\n")}User-Agent: Microsoft-CryptoAPI/10.0\r\n\r\n";

    private static void AssertPassedWithoutAsking(Rig rig, long run)
    {
        Assert.Empty(rig.Refusals.Hosts);
        var events = rig.F.Log.Read(run);
        Assert.DoesNotContain(events, e => e.Guardrail);
        Assert.DoesNotContain(events, e => e.Kind is GatewayEventKinds.HostDenied or GatewayEventKinds.ConnectDenied or GatewayEventKinds.PathDenied);
        Assert.Contains(events, e => e.Kind == GatewayEventKinds.CertCheck && e.Status == 200);
    }

    // ------------------------------------------------------------------ listed hosts pass

    public static TheoryData<string> RevocationHosts =>
    [
        "http://ocsp.digicert.com/MFEwTzBNMEswSTAJBgUrDgMCGgUABBQ", "http://crl3.digicert.com/DigiCertGlobalRootG2.crl",
        "http://crl4.digicert.com/x.crl", "http://x1.c.lencr.org/", "http://x2.c.lencr.org/", "http://ye.c.lencr.org/1.crl",
        "http://ye1.c.lencr.org/", "http://yr1.c.lencr.org/", "http://yr2.c.lencr.org/", "http://r3.o.lencr.org/", "http://r3.i.lencr.org/",
        "http://ocsp.rootg2.amazontrust.com/", "http://crl.rootg2.amazontrust.com/rootg2.crl", "http://ocsp.rootca1.amazontrust.com/",
        "http://ocsp.r2m04.amazontrust.com/", "http://crl.r2m04.amazontrust.com/r2m04.crl", "http://ocsp.globalsign.com/rootr1",
        "http://ocsp2.globalsign.com/gsrsaovsslca2018", "http://crl.globalsign.com/root.crl", "http://c.pki.goog/r/r1.crl", "http://o.pki.goog/wr2",
        "http://ocsp.sectigo.com/", "http://ocsp.comodoca.com/", "http://ocsp.entrust.net/", "http://isrg.trustid.ocsp.identrust.com/",
        "http://www.microsoft.com/pki/certs/MicRooCerAut2011_2011_03_22.crt", "http://crl.microsoft.com/pki/crl/products/MicRooCerAut2011_2011_03_22.crl",
        "http://ocsp.msocsp.com/",
    ];

    [Theory]
    [MemberData(nameof(RevocationHosts))]
    public async Task AListedHost_IsForwardedOnPort80_WithNoRefusalAndNoAsk(string url)
    {
        await using var rig = await StartAsync(1);
        var uri = new Uri(url);
        var (status, rest) = await SendAsync(rig.Gateway, Get(url, uri.Host));
        Assert.Equal("HTTP/1.1 200 OK", status);
        Assert.EndsWith("SIGNED", rest);
        Assert.Contains("Connection: close", rest);
        Assert.DoesNotContain("keep-alive", rest, StringComparison.OrdinalIgnoreCase);

        var seen = Assert.Single(rig.Upstream);
        Assert.Equal("GET", seen.Method);
        Assert.Equal(uri.PathAndQuery, seen.Target); // origin-form upstream
        Assert.Equal(uri.Host, seen.Headers.Single(h => h.Key == "Host").Value);
        Assert.Equal("Microsoft-CryptoAPI/10.0", seen.Headers.Single(h => h.Key == "User-Agent").Value);
        Assert.Contains(rig.F.Dialer!.Dialed, d => d.Port == 80);
        AssertPassedWithoutAsking(rig, 1);
    }

    [Fact]
    public async Task AnOcspPost_CarriesItsBodyAndContentType_AndNoCredentialOrProxyHeader()
    {
        await using var rig = await StartAsync(2);
        const string ocsp = "0Q0O0M0K0I0\t\u0006\u0005+";
        var request = "POST http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\nContent-Type: application/ocsp-request\r\n"
                      + $"Content-Length: {Encoding.Latin1.GetByteCount(ocsp)}\r\nAuthorization: Bearer secret\r\nCookie: a=b\r\nProxy-Authorization: Basic eDp5\r\n\r\n{ocsp}";
        var (status, rest) = await SendAsync(rig.Gateway, request);
        Assert.Equal("HTTP/1.1 200 OK", status);
        Assert.EndsWith("SIGNED", rest);
        var seen = Assert.Single(rig.Upstream);
        Assert.Equal("POST", seen.Method);
        Assert.Equal(ocsp, Encoding.Latin1.GetString(seen.Body));
        Assert.Equal("application/ocsp-request", seen.Headers.Single(h => h.Key == "Content-Type").Value);
        Assert.DoesNotContain(seen.Headers, h => h.Key is "Authorization" or "Cookie" or "Proxy-Authorization");
        AssertPassedWithoutAsking(rig, 2);
    }

    [Theory]
    [InlineData("http://ocsp.digicert.com:80/x", "ocsp.digicert.com:80")] // an explicit :80
    [InlineData("http://ocsp.digicert.com/x", null)] // no Host header at all
    [InlineData("http://OCSP.DigiCert.COM/x", "Ocsp.Digicert.Com")] // upper case: the same name
    [InlineData("http://YE1.C.LENCR.ORG/x", "ye1.c.lencr.org:80")]
    [InlineData("HTTP://ocsp.digicert.com/x", "ocsp.digicert.com")] // the scheme's case
    public async Task TheSameHostWrittenAnotherWay_StillPasses_AndGoesUpstreamInLowerCase(string url, string? host)
    {
        await using var rig = await StartAsync(3);
        var (status, _) = await SendAsync(rig.Gateway, Get(url, host));
        Assert.Equal("HTTP/1.1 200 OK", status);
        var seen = Assert.Single(rig.Upstream);
        var expected = new Uri(url).Host.ToLowerInvariant();
        Assert.Equal(expected, seen.Headers.Single(h => h.Key == "Host").Value);
        Assert.Equal("/x", seen.Target);
        AssertPassedWithoutAsking(rig, 3);
    }

    [Fact]
    public async Task RepeatedChecks_AreOneCountedRow()
    {
        await using var rig = await StartAsync(4);
        for (var i = 0; i < 3; i++)
            Assert.Equal("HTTP/1.1 200 OK", (await SendAsync(rig.Gateway, Get("http://x1.c.lencr.org/", "x1.c.lencr.org"))).Status);
        var row = Assert.Single(rig.F.Log.Read(4), e => e.Kind == GatewayEventKinds.CertCheck);
        Assert.Equal(3, row.Count);
    }

    [Fact]
    public async Task AListedHostResolvingToAPrivateAddress_IsNeverDialed()
    {
        await using var rig = await StartAsync(5, IPAddress.Parse("10.0.0.7"));
        var (status, _) = await SendAsync(rig.Gateway, Get("http://ocsp.digicert.com/", "ocsp.digicert.com"));
        Assert.StartsWith("HTTP/1.1 502", status);
        Assert.Empty(rig.F.Dialer!.Dialed);
        Assert.Empty(rig.Refusals.Hosts);
    }

    // ------------------------------------------------------------------ bypass inputs: refused as today

    public static TheoryData<string, string> Bypasses => new()
    {
        // what is sent, why it must not pass
        { Get("http://ocsp.digicert.com.evil.example/", "ocsp.digicert.com.evil.example"), "a listed name as a prefix of another" },
        { Get("http://xocsp.digicert.com/", "xocsp.digicert.com"), "a lookalike where only the exact name is listed" },
        { Get("http://evilocsp.digicert.com/", "evilocsp.digicert.com"), "a lookalike where only the exact name is listed" },
        { Get("http://lencr.org.evil.example/", "lencr.org.evil.example"), "a wildcard's suffix as a prefix of another" },
        { Get("http://lencr.org/", "lencr.org"), "a wildcard never matches its apex" },
        { Get("http://evillencr.org/", "evillencr.org"), "a wildcard matches by label boundary only" },
        { Get("http://ocsp.digicert.com./", "ocsp.digicert.com."), "a trailing dot" },
        { Get("http://OCSP.DIGICERT.COM.EVIL.EXAMPLE/", "OCSP.DIGICERT.COM.EVIL.EXAMPLE"), "upper case lookalike" },
        { Get("http://ocsp.digicert.com@evil.example/", "evil.example"), "user info: the host is evil.example" },
        { Get("http://evil.example@ocsp.digicert.com/", "ocsp.digicert.com"), "user info on a listed host" },
        { Get("http://ocsp.digicert.com/", "evil.example"), "a Host header naming another host" },
        { Get("http://ocsp.digicert.com/", "ocsp.digicert.com:8080"), "a Host header naming another port" },
        { "GET http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\nHost: evil.example\r\n\r\n", "two Host headers" },
        { Get("http://ocsp.digicert.com:8080/", "ocsp.digicert.com:8080"), "port 8080" },
        { Get("http://ocsp.digicert.com:443/", "ocsp.digicert.com:443"), "port 443" },
        { Get("http://ocsp.digicert.com:080/", "ocsp.digicert.com"), "a port written another way" },
        { Get("http://ocsp.digicert.com:/", "ocsp.digicert.com"), "an empty port" },
        { "PUT http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\nContent-Length: 0\r\n\r\n", "PUT" },
        { "DELETE http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "DELETE" },
        { "HEAD http://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "HEAD" },
        { Get("http://www.microsoft.com/en-us/", "www.microsoft.com"), "a microsoft.com path outside /pki/" },
        { Get("http://www.microsoft.com/", "www.microsoft.com"), "microsoft.com's root" },
        { Get("http://www.microsoft.com/pkix/x", "www.microsoft.com"), "a path that only begins like /pki" },
        { Get("http://www.microsoft.com/pki/../en-us/", "www.microsoft.com"), "a dot-dot out of /pki/" },
        { Get("http://www.microsoft.com/pki/%2e%2e/en-us/", "www.microsoft.com"), "an escaped dot-dot out of /pki/" },
        { Get("http://www.microsoft.com/pki/..%2fen-us/", "www.microsoft.com"), "an escaped slash out of /pki/" },
        { Get("http://xn--csp-yed.digicert.com/", "xn--csp-yed.digicert.com"), "an IDN lookalike (Cyrillic o) in its ASCII form" },
        { Get("http://ocsp.digicert.com%2eevil.example/", "ocsp.digicert.com"), "an escaped dot in the authority" },
        { "GET / HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "origin-form: only absolute-form passes" },
        { "GET https://ocsp.digicert.com/ HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n", "https absolute-form" },
    };

    [Theory]
    [MemberData(nameof(Bypasses))]
    public async Task ABypassInput_IsRefusedAsToday_AndNothingIsDialed(string request, string why)
    {
        await using var rig = await StartAsync(6);
        var (status, _) = await SendAsync(rig.Gateway, request);
        Assert.True(status.StartsWith("HTTP/1.1 403", StringComparison.Ordinal) || status.StartsWith("HTTP/1.1 400", StringComparison.Ordinal),
            $"{why}: {status}");
        Assert.Empty(rig.Upstream);
        Assert.DoesNotContain(rig.F.Dialer!.Dialed, d => d.Port == 80);
        Assert.DoesNotContain(rig.F.Log.Read(6), e => e.Kind == GatewayEventKinds.CertCheck);
    }

    [Fact]
    public async Task AUnicodeLookalikeHost_IsRefused()
    {
        await using var rig = await StartAsync(7);
        // "оcsp.digicert.com" with a Cyrillic о (U+043E); the raw request line carries it as a non-ASCII byte.
        var (status, stream, client) = await ProxyClient.RawAsync(rig.Gateway, "GET http://оcsp.digicert.com/ HTTP/1.1\r\n\r\n");
        using (client)
        {
            Assert.False(status.StartsWith("HTTP/1.1 200", StringComparison.Ordinal), status);
        }
        Assert.Empty(rig.Upstream);
        Assert.Null(CertCheckHosts.Find("GET", "http://оcsp.digicert.com/", [], 0));
        // IDN normalisation gives its own xn-- name, never the listed one.
        Assert.StartsWith("xn--", CertCheckHosts.Normalise("оcsp.digicert.com"));
        Assert.Null(CertCheckHosts.Find("GET", "http://" + CertCheckHosts.Normalise("оcsp.digicert.com") + "/", [], 0));
    }

    [Theory]
    [InlineData("CONNECT ocsp.digicert.com:443 HTTP/1.1\r\nHost: ocsp.digicert.com:443\r\n\r\n", "host not on this agent's allowlist")]
    [InlineData("CONNECT ocsp.digicert.com:80 HTTP/1.1\r\nHost: ocsp.digicert.com:80\r\n\r\n", "port 80 is not allowed")]
    [InlineData("CONNECT x1.c.lencr.org:443 HTTP/1.1\r\nHost: x1.c.lencr.org:443\r\n\r\n", "host not on this agent's allowlist")]
    public async Task ConnectToAListedHost_IsRefusedAsToday(string request, string detail)
    {
        await using var rig = await StartAsync(8);
        var (status, _) = await SendAsync(rig.Gateway, request);
        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Empty(rig.F.Dialer!.Dialed);
        Assert.Contains(rig.F.Log.Read(8), e => e.Kind == GatewayEventKinds.ConnectDenied && e.Detail == detail);
        Assert.DoesNotContain(rig.F.Log.Read(8), e => e.Kind == GatewayEventKinds.CertCheck);
    }

    [Fact]
    public async Task OffTheListPlainHttp_IsStillAskedAbout()
    {
        await using var rig = await StartAsync(9);
        var (status, _) = await SendAsync(rig.Gateway, Get("http://xocsp.digicert.com/", "xocsp.digicert.com"));
        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Equal("xocsp.digicert.com", Assert.Single(rig.Refusals.Hosts));
        Assert.Contains(rig.F.Log.Read(9), e => e.Kind == GatewayEventKinds.HostDenied && e.Vhost == "xocsp.digicert.com");
    }

    // ------------------------------------------------------------------ the list itself

    [Fact]
    public void EveryCommonRevocationHost_IsOnTheList_AndTheListMatchesByLabelBoundary()
    {
        foreach (var url in RevocationHosts.Select(r => (string)r.Data))
        {
            var uri = new Uri(url);
            Assert.NotNull(CertCheckHosts.Find("GET", url, [new("Host", uri.Host)], 0));
        }
        Assert.True(CertCheckHosts.Matches("*.lencr.org", "x1.c.lencr.org"));
        Assert.False(CertCheckHosts.Matches("*.lencr.org", "lencr.org"));
        Assert.False(CertCheckHosts.Matches("*.lencr.org", "xlencr.org"));
        Assert.False(CertCheckHosts.Matches("ocsp.digicert.com", "xocsp.digicert.com"));
        Assert.Null(CertCheckHosts.Find("GET", "http://ocsp.digicert.com/", [], CertCheckHosts.MaxRequestBody + 1));
    }

    [Fact]
    public void TheListAsTheWindowReadsIt_HasItsShape()
    {
        var json = CertCheckHosts.ToJson();
        Assert.Equal(80, json["port"]!.GetValue<int>());
        Assert.Equal(["GET", "POST"], json["methods"]!.AsArray().Select(m => m!.GetValue<string>()));
        var hosts = json["hosts"]!.AsArray();
        Assert.Equal(CertCheckHosts.Entries.Count, hosts.Count);
        Assert.All(hosts, h =>
        {
            Assert.False(string.IsNullOrEmpty(h!["pattern"]!.GetValue<string>()));
            Assert.False(string.IsNullOrEmpty(h["authority"]!.GetValue<string>()));
            Assert.True(h.AsObject().ContainsKey("pathPrefix"));
        });
        var microsoft = hosts.Single(h => h!["pattern"]!.GetValue<string>() == "*.microsoft.com");
        Assert.Equal("/pki/", microsoft!["pathPrefix"]!.GetValue<string>());
        Assert.Null(hosts.Single(h => h!["pattern"]!.GetValue<string>() == "*.lencr.org")!["pathPrefix"]);
        // Every entry is a valid name as the gateway compares them: lower case ASCII, a wildcard only as the first label.
        Assert.All(CertCheckHosts.Entries, e =>
            Assert.Equal(e.Pattern.TrimStart('*', '.'), CertCheckHosts.Normalise(e.Pattern.TrimStart('*', '.'))));
        _ = JsonNode.Parse(json.ToJsonString());
    }
}
