using System.Diagnostics;
using System.Net;
using System.Text;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Read the web in the run's gateway: a CONNECT to an https host off the allowlist, for a team with it on, is read
/// through the gateway's own TLS with this computer's CA, GET/HEAD only. Each way around it we know of is a test here. In memory only: fake sites with a test root, a fake resolver, fake secrets; no port is bound.
/// </summary>
public sealed class ReadWebTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Host = "docs.example.com";

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(10, Ct);
        }
    }

    private static string StatusLine(string response) => response.Split("\r\n")[0];

    [Fact]
    public async Task Get_IsReadThroughTheGateway_AndLoggedWithMaskedUrlAndBytes()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(1, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/page?q=cats&token=FAKE-secret-query-value-123", "Proxy-Authorization: Basic eDp5\r\n"));
        Assert.StartsWith("HTTP/1.1 200", response);
        Assert.EndsWith("hello", response);
        var (sni, head) = Assert.Single(f.Sites.Seen);
        Assert.Equal(Host, sni);
        Assert.Equal("GET", head.Method);
        Assert.Equal("/page?q=cats&token=FAKE-secret-query-value-123", head.Target);
        Assert.Null(head.Header("Proxy-Authorization")); // never forwarded
        // Dialed exactly the address it checked, once.
        Assert.Equal(["93.184.216.34:443"], f.Dialer.Dialed.ToArray());
        var row = Assert.Single(f.Base.Log.Read(1), e => e.Kind == GatewayEventKinds.ReadWeb);
        Assert.Equal("Alpha/m1", row.Member);
        Assert.Equal(Host, row.Vhost);
        Assert.Equal("GET", row.Method);
        Assert.Equal(200, row.Status);
        Assert.Equal(5, row.Bytes);
        Assert.StartsWith("https://docs.example.com/page?q=cats&token=", row.Target);
        Assert.DoesNotContain("FAKE-secret-query-value-123", row.Target);
    }

    [Fact]
    public async Task Head_IsRead()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(2, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, $"HEAD / HTTP/1.1\r\nHost: {Host}\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200", response);
        Assert.Equal("HEAD", Assert.Single(f.Sites.Seen).Head.Method);
    }

    [Fact]
    public async Task GetWithBody_IsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(3, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, $"GET / HTTP/1.1\r\nHost: {Host}\r\nContent-Length: 5\r\n\r\nhello");
        Assert.StartsWith("HTTP/1.1 400", response);
        Assert.Contains("Content-Length", response);
        Assert.Empty(f.Sites.Seen);
        Assert.Contains(f.Base.Log.Read(3), e => e.Kind == GatewayEventKinds.ReadWebDenied && e.Status == 400);
    }

    [Theory]
    [InlineData("Content-Length: 0\r\nContent-Length: 5\r\n")]
    [InlineData("Content-Length: +0\r\n")]
    [InlineData("Content-Length: -1\r\n")]
    public async Task GetWithOddContentLength_IsRefused(string lines)
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(31, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, $"GET / HTTP/1.1\r\nHost: {Host}\r\n{lines}\r\n");
        Assert.StartsWith("HTTP/1.1 400", response);
        Assert.Empty(f.Sites.Seen);
    }

    [Fact]
    public async Task GetWithZeroContentLength_IsRead()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(32, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/", "Content-Length: 0\r\n"));
        Assert.StartsWith("HTTP/1.1 200", response);
    }

    [Fact]
    public async Task HeadWithChunkedBody_IsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(4, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, $"HEAD / HTTP/1.1\r\nHost: {Host}\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", response);
        Assert.Contains("Transfer-Encoding", response);
        Assert.Empty(f.Sites.Seen);
    }

    [Theory]
    [InlineData("get")]
    [InlineData("Get")]
    [InlineData("hEAD")]
    public async Task OddCaseMethod_IsRefused(string method)
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(5, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, $"{method} / HTTP/1.1\r\nHost: {Host}\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", response);
        Assert.Contains("case-sensitive", response);
        Assert.Empty(f.Sites.Seen);
    }

    [Theory]
    [InlineData("X-HTTP-Method-Override: POST")]
    [InlineData("x-http-method-override: DELETE")]
    [InlineData("X-HTTP-Method: PUT")]
    [InlineData("X-Method-Override: PATCH")]
    public async Task MethodOverrideHeader_IsRefused(string header)
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(6, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/", header + "\r\n"));
        Assert.StartsWith("HTTP/1.1 403", response);
        Assert.Empty(f.Sites.Seen);
    }

    [Fact]
    public async Task Post_IsRefused403NamingMethodAndHost_WithOneAskPerHostAndRun()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(7, ReadWebFixture.On);
        var first = await f.ReadAsync(gateway, Host, $"POST /form HTTP/1.1\r\nHost: {Host}\r\nContent-Length: 3\r\n\r\na=b");
        Assert.StartsWith("HTTP/1.1 403", first);
        Assert.Contains("POST to docs.example.com is not allowed", first);
        Assert.Contains("request_host", first); // the ask text of the existing path
        var second = await f.ReadAsync(gateway, Host, $"DELETE /x HTTP/1.1\r\nHost: {Host}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403", second);
        Assert.Contains("already asked", second);
        var ask = Assert.Single(f.Refusals.Calls);
        Assert.Equal(("Alpha/m7", Host, "POST", "/form"), ask);
        Assert.Empty(f.Sites.Seen);
    }

    [Fact]
    public async Task Url_OfExactly2048Bytes_IsRead_And2049_IsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(8, ReadWebFixture.On);
        var prefix = $"https://{Host}";
        var target2048 = "/" + new string('a', RunGateway.MaxUrlBytes - prefix.Length - 1);
        Assert.Equal(2048, Encoding.UTF8.GetByteCount(prefix + target2048));
        Assert.StartsWith("HTTP/1.1 200", await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, target2048)));
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, target2048 + "b"));
        Assert.StartsWith("HTTP/1.1 414", response);
        Assert.Single(f.Sites.Seen);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("fd00::1")]
    [InlineData("fe80::1")]
    [InlineData("0.0.0.0")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("2002:a00:1::1")]
    [InlineData("::10.0.0.1")]
    [InlineData("224.0.0.1")]
    public async Task NameResolvingToANonPublicAddress_IsRefusedAndNeverDialed(string address)
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name("sneaky.example.com", [IPAddress.Parse(address)]);
        var gateway = f.Run(9, ReadWebFixture.On);
        var (status, _, client) = await ReadWebFixture.ConnectAsync(gateway, "sneaky.example.com");
        client.Dispose();
        Assert.Contains(" 403 ", status);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Contains(f.Base.Log.Read(9), e => e.Kind == GatewayEventKinds.ConnectDenied);
    }

    [Fact]
    public async Task NameWithOnePublicAndOnePrivateAddress_IsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name("mixed.example.com", [ReadWebDialer.Public, IPAddress.Parse("10.0.0.9")]);
        var gateway = f.Run(10, ReadWebFixture.On);
        var (status, _, client) = await ReadWebFixture.ConnectAsync(gateway, "mixed.example.com");
        client.Dispose();
        Assert.Contains(" 403 ", status);
        Assert.Empty(f.Dialer.Dialed);
    }

    [Fact]
    public async Task Rebinding_FirstLookupPublicThenPrivate_DialsOnlyTheCheckedAddress_AndTheNextConnectIsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name("rebind.example.com", [ReadWebDialer.Public], [IPAddress.Loopback]);
        var gateway = f.Run(11, ReadWebFixture.On);
        // Two requests on one tunnel: one lookup, both dialed to the address that was checked.
        var (status, stream, client) = await ReadWebFixture.ConnectAsync(gateway, "rebind.example.com");
        using (client)
        {
            Assert.Contains(" 200 ", status);
            var tls = await ReadWebFixture.TlsAsync(stream, "rebind.example.com", f.Ca.PublicCertificate());
            await tls.WriteAsync(Encoding.ASCII.GetBytes("GET /one HTTP/1.1\r\nHost: rebind.example.com\r\n\r\n"), Ct);
            var buf = new byte[256];
            var got = new StringBuilder();
            while (!got.ToString().EndsWith("hello", StringComparison.Ordinal))
            {
                var n = await tls.ReadAsync(buf, Ct);
                Assert.True(n > 0, "the tunnel closed after the first request: " + got);
                got.Append(Encoding.ASCII.GetString(buf, 0, n));
            }
            var second = await ReadWebFixture.ExchangeAsync(tls, "GET /two HTTP/1.1\r\nHost: rebind.example.com\r\nConnection: close\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 200", second);
            await ReadWebFixture.CloseAsync(tls);
        }
        Assert.Single(f.Dialer.Resolved, h => h == "rebind.example.com");
        Assert.All(f.Dialer.Dialed, d => Assert.Equal("93.184.216.34:443", d));
        Assert.Equal(2, f.Sites.Seen.Count);
        // A new CONNECT looks the name up again and is refused on the private answer.
        var (again, _, c2) = await ReadWebFixture.ConnectAsync(gateway, "rebind.example.com");
        c2.Dispose();
        Assert.Contains(" 403 ", again);
        Assert.All(f.Dialer.Dialed, d => Assert.Equal("93.184.216.34:443", d));
    }

    [Fact]
    public async Task RedirectFromPublicToPrivate_IsNotFollowed_AndTheNextHopIsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name("inside.example.com", [IPAddress.Parse("10.0.0.7")]);
        var gateway = f.Run(12, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/redirect"));
        Assert.StartsWith("HTTP/1.1 302", response);
        Assert.Contains("Location: https://inside.example.com/", response);
        Assert.Single(f.Sites.Seen); // the gateway did not follow it
        var (status, _, client) = await ReadWebFixture.ConnectAsync(gateway, "inside.example.com");
        client.Dispose();
        Assert.Contains(" 403 ", status);
        Assert.Equal(["93.184.216.34:443"], f.Dialer.Dialed.ToArray());
    }

    [Fact]
    public async Task UpstreamCertificateInvalid_IsRefused_NeverPassedThrough()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(13, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, "badcert.example.com", ReadWebFixture.Get("badcert.example.com", "/"));
        Assert.StartsWith("HTTP/1.1 502", response);
        Assert.Contains("certificate", response);
        Assert.DoesNotContain("hello", response);
        Assert.Empty(f.Sites.Seen);
        Assert.Contains(f.Base.Log.Read(13), e => e.Kind == GatewayEventKinds.ReadWebDenied && e.Status == 502 && e.Detail!.Contains("certificate"));
    }

    [Fact]
    public async Task ResponseOverTheCap_WithNoLength_IsCutAndLogged()
    {
        await using var f = await ReadWebFixture.StartAsync(maxResponse: 1500);
        var gateway = f.Run(14, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/big"));
        Assert.StartsWith("HTTP/1.1 200", response);
        Assert.DoesNotContain("\r\n0\r\n\r\n", response); // no last chunk: the client sees a cut response
        var body = response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        Assert.Equal(1500, body.Count(c => c == 'a'));
        var row = Assert.Single(f.Base.Log.Read(14), e => e.Kind == GatewayEventKinds.ReadWebDenied);
        Assert.Contains("cut", row.Detail);
        Assert.Equal(1500, row.Bytes);
    }

    [Fact]
    public async Task ResponseOverTheCap_WithALength_IsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync(maxResponse: 1500);
        var gateway = f.Run(15, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/biglen"));
        Assert.StartsWith("HTTP/1.1 502", response);
        Assert.DoesNotContain("bbbb", response);
        Assert.Contains(f.Base.Log.Read(15), e => e.Kind == GatewayEventKinds.ReadWebDenied && e.Detail!.Contains("cap"));
    }

    [Fact]
    public async Task RunTotal_OnceSpent_RefusesTheNextRequest()
    {
        await using var f = await ReadWebFixture.StartAsync(maxResponse: 10_000, maxRun: 5);
        var gateway = f.Run(16, ReadWebFixture.On);
        Assert.StartsWith("HTTP/1.1 200", await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/")));
        var response = await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/"));
        Assert.StartsWith("HTTP/1.1 403", response);
        Assert.Contains("total", response);
        Assert.Single(f.Sites.Seen);
    }

    [Fact]
    public async Task HostHeaderOfAnotherHost_IsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(17, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, "GET / HTTP/1.1\r\nHost: metadata.example.net\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 421", response);
        Assert.Empty(f.Sites.Seen);
    }

    [Fact]
    public async Task AbsoluteFormInsideTheTunnel_IsRefused()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(18, ReadWebFixture.On);
        var response = await f.ReadAsync(gateway, Host, "GET https://other.example.org/ HTTP/1.1\r\nHost: docs.example.com\r\nConnection: close\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 400", response);
        Assert.Empty(f.Sites.Seen);
    }

    [Fact]
    public async Task ClientThatAbortsTheHandshake_GivesAClearLogLine()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(19, ReadWebFixture.On);
        var (status, stream, client) = await ReadWebFixture.ConnectAsync(gateway, Host);
        Assert.Contains(" 200 ", status);
        // A pinning client: it refuses the stand-in certificate.
        var tls = new System.Net.Security.SslStream(stream, leaveInnerStreamOpen: true);
        await Assert.ThrowsAnyAsync<Exception>(() => tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
        {
            TargetHost = Host,
            RemoteCertificateValidationCallback = (_, _, _, _) => false,
        }, Ct));
        await ReadWebFixture.CloseAsync(tls);
        client.Dispose();
        await WaitForAsync(() => f.Base.Log.Read(19).Any(e => e.Kind == GatewayEventKinds.ReadWebHandshake), "the handshake log line");
        var row = f.Base.Log.Read(19).Single(e => e.Kind == GatewayEventKinds.ReadWebHandshake);
        Assert.Contains("passthrough", row.Detail);
        Assert.Contains(Host, row.Detail);
    }

    [Fact]
    public async Task PassthroughHost_IsAPlainTunnel()
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Server = ReadWebDialer.EchoAsync;
        var gateway = f.Run(20, new ReadWebTeamSetting(true, [Host]));
        var (status, stream, client) = await ReadWebFixture.ConnectAsync(gateway, Host);
        using (client)
        {
            Assert.Contains(" 200 ", status);
            await stream.WriteAsync("ping"u8.ToArray(), Ct);
            var buf = new byte[4];
            await stream.ReadExactlyAsync(buf, Ct);
            Assert.Equal("ping", Encoding.ASCII.GetString(buf)); // bytes go through untouched: no TLS from the gateway
        }
        Assert.Contains(f.Base.Log.Read(20), e => e.Kind == GatewayEventKinds.ConnectAllowed && e.Detail!.Contains("passthrough"));
    }

    [Fact]
    public async Task PassthroughHost_StillHasItsAddressChecked()
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name("pinned.example.com", [IPAddress.Parse("192.168.1.10")]);
        var gateway = f.Run(21, new ReadWebTeamSetting(true, ["pinned.example.com"]));
        var (status, _, client) = await ReadWebFixture.ConnectAsync(gateway, "pinned.example.com");
        client.Dispose();
        Assert.Contains(" 403 ", status);
        Assert.Empty(f.Dialer.Dialed);
    }

    [Fact]
    public async Task ReadWebOff_ConnectOffTheAllowlist_IsRefusedAsToday_AndAnAllowedHostIsABlindTunnel()
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Server = ReadWebDialer.EchoAsync;
        f.Dialer.Name("allowed.example.com", [ReadWebDialer.Public]);
        foreach (var setting in new ReadWebTeamSetting?[] { null, ReadWebTeamSetting.Off })
        {
            var gateway = f.Run(setting is null ? 22 : 23, setting, allowHosts: ["allowed.example.com"]);
            var (status, _, client) = await ReadWebFixture.ConnectAsync(gateway, Host);
            client.Dispose();
            Assert.Contains(" 403 ", status);
            var (ok, stream, c2) = await ReadWebFixture.ConnectAsync(gateway, "allowed.example.com");
            using (c2)
            {
                Assert.Contains(" 200 ", ok);
                await stream.WriteAsync("ping"u8.ToArray(), Ct);
                var buf = new byte[4];
                await stream.ReadExactlyAsync(buf, Ct);
                Assert.Equal("ping", Encoding.ASCII.GetString(buf));
            }
        }
        Assert.DoesNotContain(f.Base.Log.Read(), e => e.Kind.StartsWith("read-web", StringComparison.Ordinal));
        Assert.Empty(f.Sites.Seen);
        // Nothing of the CA was made or read for runs with it off.
        Assert.Null(f.Store.Get(ReadWebCa.KeyName));
    }

    [Theory]
    [InlineData("10.0.0.5")]
    [InlineData("93.184.216.34")]
    [InlineData("localhost")]
    [InlineData("intranet.corp")]
    [InlineData("api.anthropic.com")]
    [InlineData("docs.example.com.")]
    public async Task NamesTheAsksNeverAskAbout_AreNotReadThrough(string host)
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(24, ReadWebFixture.On);
        var (status, _, client) = await ReadWebFixture.ConnectAsync(gateway, host);
        client.Dispose();
        Assert.Contains(" 403 ", status);
        Assert.Empty(f.Dialer.Dialed);
    }

    [Fact]
    public async Task GroupedQuery_SumsRequestsAndBytesPerHost_ForTheTeam()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(25, ReadWebFixture.On);
        await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/a"));
        await f.ReadAsync(gateway, Host, ReadWebFixture.Get(Host, "/b"));
        f.Base.Log.Write(new GatewayEvent(99, "Beta/x", f.Base.Log.Now, GatewayEventKinds.ReadWeb, false, Host, "GET", "https://docs.example.com/", 200) { Bytes = 1000 });
        var totals = f.Base.Log.ReadWebHosts("alpha");
        var row = Assert.Single(totals);
        Assert.Equal(new ReadWebHostTotal(Host, 2, 10), row);
        Assert.Equal(new ReadWebHostTotal(Host, 1, 1000), Assert.Single(f.Base.Log.ReadWebHosts("Beta")));
    }

    [Theory]
    [InlineData("93.184.216.34", true)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", true)]
    [InlineData("2002:5db8:d822::1", true)] // 6to4 of a public address
    [InlineData("172.16.0.1", false)]
    [InlineData("192.168.0.1", false)]
    [InlineData("100.127.255.255", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("198.18.0.1", false)]
    [InlineData("::", false)]
    [InlineData("ff02::1", false)]
    [InlineData("2001::1", false)] // Teredo
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::ffff:100.64.0.1", false)]
    public void AddressCheck(string address, bool readable) =>
        Assert.Equal(readable, RunGateway.ReadWebAddressProblem(IPAddress.Parse(address)) is null);
}
