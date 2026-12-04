using System.Net;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// The plain-http forward path's host check against inputs beyond ForwardHostTextTests: an upper-case scheme, a
/// backslash, an IPv6 zone, odd port spellings, a padded or doubled Host header, a very long host, hex and punycode
/// names, and the plain trailing dot. None is answered 5xx, and none resolves or dials a name.
/// </summary>
public class ForwardHostTextVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Allow = ["*.example.org", "example.com", "registry.npmjs.org"];

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true);
        f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
        foreach (var host in new[] { "cursor.com", "api.anthropic.com", "ok.example.org", "example.com" })
            f.Dialer!.AddName(host, IPAddress.Loopback);
        f.Dialer!.Serve(80, async s =>
        {
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            await s.WriteAsync(buf.AsMemory(0, n));
        });
        return f;
    }

    private static async Task<(string Status, string After)> SendAsync(RunGateway gateway, string request)
    {
        var stream = await ProxyClient.ConnectAsync(gateway.Port);
        await using var _ = stream;
        var encoding = request.All(c => c <= 'ÿ') ? Encoding.Latin1 : Encoding.UTF8;
        await stream.WriteAsync(encoding.GetBytes(request), Ct);
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') line.Append((char)one[0]);
        var rest = new List<byte>();
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        quiet.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            while (await stream.ReadAsync(one, quiet.Token) == 1) rest.Add(one[0]);
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
        }
        return (line.ToString(), Encoding.Latin1.GetString(rest.ToArray()));
    }

    private static void AssertNothingReached(GatewayFixture f)
    {
        Assert.Empty(f.Upstream.Requests);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
    }

    // Each is refused by the host check: 400 with its BadRequest row and nothing resolved or dialed.
    [Theory]
    [InlineData("GET HTTP://cursor%2ecom/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET HtTp://cursor.com\0.example.org/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com\\.example.org/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://ok.example.org\\cursor.com/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com\\.example.org\r\n\r\n")]
    [InlineData("GET http://[fe80::1%25eth0]/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://[fe80::1%25eth0]:80/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: [fe80::1%25eth0]:80\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: [fe80::1%eth0]\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: ok.example.org:-80\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: ok.example.org:0x50\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: ok.example.org:99999999999\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: ok.example.org:８０\r\n\r\n")]
    [InlineData("GET http://cursor.com:80:/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com%2e:80/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com%2E/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com\t/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://:@cursor.com/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com.\0\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com: 80\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com:+80\r\n\r\n")]
    [InlineData("GET http://cursor.com:+80/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com:80\0\r\n\r\n")]
    [InlineData("GET http://cursor.com:80\0/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    public async Task AnOddHost_Is400ByTheHostCheck_NothingReached(string request)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(1, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway, request);

        Assert.StartsWith("HTTP/1.1 400", status);
        Assert.Contains(f.Log.Read(1), e => e.Kind == GatewayEventKinds.BadRequest && e.Status == 400);
        Assert.DoesNotContain(f.Log.Read(1), e => e.Kind is GatewayEventKinds.HostDenied or GatewayEventKinds.CertCheck);
        AssertNothingReached(f);
    }

    // Each is answered without a 5xx and without anything resolved or dialed (a 400 or a 403, whichever the gateway
    // takes it for); the status each gets is written to the test output.
    [Theory]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com \r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost:  cursor.com\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com:80 \r\n\r\n")] // the header value's trailing space is trimmed by the parser
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com:080\r\n\r\n")]
    [InlineData("GET http://cursor.com:080/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com:00080/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: example.com\r\nHost: cursor.com\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: example.com\r\nHost: cursor.com\0.example.org\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com\0.example.org\r\nHost: example.com\r\n\r\n")]
    [InlineData("GET http://0x7f.1/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://2130706433/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://xn--ursor-6ve.com/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com../ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://.cursor.com/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://[::ffff:127.0.0.1]/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http:\\\\cursor.com/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET https://cursor.com/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET //cursor.com/ HTTP/1.1\r\nHost: cursor.com\r\n\r\n")]
    [InlineData("GET * HTTP/1.1\r\nHost: cursor.com\r\n\r\n")]
    public async Task AnOddButCharsetLegalOrOtherFormHost_IsNeither5xxNorDialed(string request)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(2, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway, request);

        TestContext.Current.TestOutputHelper?.WriteLine($"{request.Split("\r\n")[0]} | {string.Join(" / ", request.Split("\r\n").Skip(1).Where(l => l.Length > 0))} -> {status}");
        Assert.Matches("^HTTP/1\\.1 4\\d\\d", status);
        AssertNothingReached(f);
    }

    // A very long host is refused without a 5xx and without a lookup, as the target and as the Host header.
    [Theory]
    [InlineData(300)]
    [InlineData(5000)]
    [InlineData(60000)]
    public async Task AVeryLongHost_IsRefused_NothingReached(int length)
    {
        var host = string.Join('.', Enumerable.Repeat("a", length / 2)) + ".cursor.com";
        foreach (var request in new[]
                 {
                     $"GET http://{host}/ HTTP/1.1\r\nHost: x\r\n\r\n",
                     $"GET / HTTP/1.1\r\nHost: {host}\r\n\r\n",
                 })
        {
            await using var f = await FixtureAsync();
            await using var gateway = f.StartRun(3, allowHosts: Allow);
            var (status, _) = await SendAsync(gateway, request);
            TestContext.Current.TestOutputHelper?.WriteLine($"length {host.Length} {request[..6]} -> {status}");
            Assert.Matches("^HTTP/1\\.1 4\\d\\d", status);
            AssertNothingReached(f);
        }
    }

    // A plain trailing dot is not a character the check refuses (CONNECT takes it too): it stays 403 HostDenied, with
    // no name looked up and nothing dialed; the percent-encoded dot is the host check's 400.
    [Theory]
    [InlineData("GET http://cursor.com./ HTTP/1.1\r\nHost: x\r\n\r\n", "403")]
    [InlineData("GET HTTP://CURSOR.COM./ HTTP/1.1\r\nHost: x\r\n\r\n", "403")]
    [InlineData("GET http://cursor.com.:80/ HTTP/1.1\r\nHost: x\r\n\r\n", "403")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com.\r\n\r\n", "403")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com.:80\r\n\r\n", "403")]
    [InlineData("GET http://api.anthropic.com./ HTTP/1.1\r\nHost: x\r\n\r\n", "403")]
    [InlineData("GET http://cursor.com%2e/ HTTP/1.1\r\nHost: x\r\n\r\n", "400")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com%2e\r\n\r\n", "400")]
    public async Task ATrailingDot_PlainIs403EncodedIs400_NothingResolvedOrDialed(string request, string expected)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(4, allowHosts: [.. Allow, "*.cursor.com"]);

        var (status, _) = await SendAsync(gateway, request);

        Assert.StartsWith("HTTP/1.1 " + expected, status);
        var rows = f.Log.Read(4);
        Assert.Contains(rows, e => e.Kind == (expected == "403" ? GatewayEventKinds.HostDenied : GatewayEventKinds.BadRequest));
        AssertNothingReached(f);
    }

    // CONNECT's port is 1 to 5 ASCII digits: a sign or a trailing NUL in the port is a 400 with a BadRequest row, for an
    // allowed host and a floor host alike, with nothing resolved or dialed; leading zeros still tunnel to that port.
    [Theory]
    [InlineData("ok.example.org:443\0", "HTTP/1.1 400")]
    [InlineData("ok.example.org:+443", "HTTP/1.1 400")]
    [InlineData("cursor.com:443\0", "HTTP/1.1 400")]
    [InlineData("cursor.com:+443", "HTTP/1.1 400")]
    [InlineData("ok.example.org:0443", "HTTP/1.1 200")]
    public async Task Connect_PortSpellings_KeepTheHostAsChecked(string target, string expected)
    {
        await using var f = await FixtureAsync();
        f.Dialer!.Serve(443, async s =>
        {
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            await s.WriteAsync(buf.AsMemory(0, n));
        });
        await using var gateway = f.StartRun(5, allowHosts: Allow);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: x\r\n\r\n");
        client.Dispose();

        Assert.StartsWith(expected, status);
        if (expected.EndsWith("400"))
        {
            Assert.Contains(f.Log.Read(5), e => e.Kind == GatewayEventKinds.BadRequest && e.Status == 400);
            Assert.DoesNotContain(f.Log.Read(5), e => e.Kind is GatewayEventKinds.ConnectDenied or GatewayEventKinds.ConnectAllowed);
            Assert.Empty(f.Dialer.Resolved);
            Assert.Empty(f.Dialer.Dialed);
        }
        else
        {
            Assert.All(f.Dialer.Resolved, r => Assert.Equal("ok.example.org", r));
            Assert.Single(f.Dialer.Dialed);
            Assert.All(f.Dialer.Dialed, d => Assert.Equal(443, d.Port));
        }
    }

    // The helper's answers on the same inputs, so a reading is pinned beside the wire result.
    [Theory]
    [InlineData("HTTP://Ok.Example.Org/", null, "Ok.Example.Org")]
    [InlineData("/x", "ok.example.org:+80", null)]
    [InlineData("/x", "ok.example.org:080", "ok.example.org")]
    [InlineData("/x", "ok.example.org:80 ", null)]
    [InlineData("/x", "ok.example.org: 80", null)]
    [InlineData("/x", "ok.example.org:-80", null)]
    [InlineData("/x", "ok.example.org:８０", null)]
    [InlineData("/x", "ok.example.org ", null)]
    [InlineData("/x", "[fe80::1%25eth0]", null)]
    [InlineData("/x", "ok.example.org\\x", null)]
    [InlineData("/x", "ok.example.org.", "ok.example.org.")]
    [InlineData("http://ok.example.org:/", null, null)]
    [InlineData("http://[::1]:/", null, null)]
    [InlineData("http://[]/", null, null)]
    public void PlainHttpHost_OddInputs(string target, string? hostHeader, string? expected) =>
        Assert.Equal(expected, RunGateway.PlainHttpHost(target, hostHeader));
}
