using System.Net;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// The plain-http forward path takes the same host characters as CONNECT: an absolute-form target's authority, or an
/// origin-form request's Host header, as sent, is plain ASCII letters, digits, '-' and '.', or a bracketed IPv6
/// literal. Anything else (a NUL raw or %00, a control character, a space, '%', a non-ASCII look-alike, user info) is
/// answered 400 with a BadRequest row before any certificate check, floor, allowlist or upstream sees it.
/// </summary>
public class ForwardHostTextTests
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
        f.Dialer.Serve(443, async s =>
        {
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            await s.WriteAsync(buf.AsMemory(0, n));
        });
        return f;
    }

    private static readonly string[] Floor = ["cursor.com", "api.anthropic.com", Vhosts.Model];

    // Each bad form of a host, as the authority of the target or the Host header.
    public static TheoryData<string> BadHosts()
    {
        var data = new TheoryData<string>();
        foreach (var h in Floor)
        {
            foreach (var c in new[] { "\0", "%00", "\t", "\x7f", " ", "%" })
                data.Add(h + c + ".example.org");
            data.Add("user@" + h);
            data.Add(h + "%2e"); // a percent-encoded trailing dot
        }
        data.Add("cursor%2ecom");
        data.Add("%63ursor.com");
        data.Add("сursor.com"); // a Cyrillic es for the c
        data.Add("cursor．com"); // a fullwidth full stop
        data.Add("cursor.com。"); // an ideographic full stop
        data.Add("cursºor.com"); // a Latin-1 ordinal indicator
        data.Add("u:p@ok.example.org");
        data.Add("ok.example.org:");
        data.Add("ok.example.org:0");
        data.Add("ok.example.org:65536");
        data.Add("ok.example.org:80:80");
        data.Add("[::1");
        data.Add("[::1]x");
        data.Add("[cursor.com]");
        data.Add("[::1%00]");
        data.Add("[127.0.0.1]");
        return data;
    }

    // Latin-1 when every character fits (the gateway reads the request as Latin-1), else UTF-8.
    private static async Task<(string Status, string After)> SendAsync(RunGateway gateway, string request)
    {
        var stream = await ProxyClient.ConnectAsync(gateway.Port);
        await using var _ = stream;
        var encoding = request.All(c => c <= 'ÿ') ? Encoding.Latin1 : Encoding.UTF8;
        await stream.WriteAsync(encoding.GetBytes(request), Ct);
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') line.Append((char)one[0]);
        // The rest of the head and a short JSON body: read what the gateway sends before it closes or goes quiet.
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

    private static void AssertRefused(GatewayFixture f, long run, string status)
    {
        Assert.StartsWith("HTTP/1.1 400", status);
        var rows = f.Log.Read(run);
        Assert.Contains(rows, e => e.Kind == GatewayEventKinds.BadRequest && e.Status == 400);
        Assert.DoesNotContain(rows, e => e.Kind is GatewayEventKinds.HostDenied or GatewayEventKinds.CertCheck or GatewayEventKinds.Unauthorized
            or GatewayEventKinds.PathDenied or GatewayEventKinds.CredentialProblem);
        Assert.Empty(f.Upstream.Requests);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
    }

    [Theory]
    [MemberData(nameof(BadHosts))]
    public async Task AnAbsoluteFormTargetWithABadHost_Is400_NothingDialed(string host)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(1, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway,
            $"GET http://{host}/v1/models HTTP/1.1\r\nHost: ok.example.org\r\nAuthorization: Bearer {gateway.Token.Value}\r\n\r\n");

        AssertRefused(f, 1, status);
    }

    [Theory]
    [MemberData(nameof(BadHosts))]
    public async Task AnOriginFormRequestWithABadHostHeader_Is400_NothingDialed(string host)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(2, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway,
            $"GET /v1/models HTTP/1.1\r\nHost: {host}\r\nAuthorization: Bearer {gateway.Token.Value}\r\n\r\n");

        AssertRefused(f, 2, status);
    }

    // A request line and Host header the parser reads: the refusal is the host check's, with its own detail.
    [Theory]
    [InlineData("GET http://cursor%2ecom/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com\0.example.org/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://user@ok.example.org/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor%2ecom\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1]:80:80\r\n\r\n")]
    public async Task TheRefusal_IsTheHostChecks(string request)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(3, allowHosts: Allow);

        var (status, rest) = await SendAsync(gateway, request);

        AssertRefused(f, 3, status);
        Assert.Contains(f.Log.Read(3), e => e.Kind == GatewayEventKinds.BadRequest && e.Guardrail && e.Detail!.Contains("not plain ASCII"));
        Assert.Contains("not plain ASCII", rest);
    }

    [Theory]
    [InlineData("GET / HTTP/1.1\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: \r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: :80\r\n\r\n")]
    [InlineData("GET http:/// HTTP/1.1\r\nHost: ok.example.org\r\n\r\n")]
    [InlineData("GET http://:80/ HTTP/1.1\r\nHost: ok.example.org\r\n\r\n")]
    public async Task AMissingOrEmptyHost_Is400(string request)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(4, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway, request);

        AssertRefused(f, 4, status);
    }

    // A refused request's body is read off the connection (as the other 400 does) before the answer.
    [Fact]
    public async Task ARefusedRequestsBody_IsDrained()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(5, allowHosts: Allow);

        var (status, rest) = await SendAsync(gateway,
            "POST http://cursor%2ecom/ HTTP/1.1\r\nHost: x\r\nContent-Length: 11\r\n\r\nhello world");

        AssertRefused(f, 5, status);
        Assert.Contains("not plain ASCII", rest);
    }

    // ------------------------------------------------------------------ plain hosts are handled as before

    [Theory]
    [InlineData("GET http://{0}/v1/models HTTP/1.1\r\nHost: {0}\r\n")]
    [InlineData("GET http://{0}:80/v1/models HTTP/1.1\r\nHost: {0}\r\n")]
    [InlineData("GET http://{0}:8080/v1/models HTTP/1.1\r\nHost: {0}\r\n")]
    [InlineData("GET http://{0}/v1/models HTTP/1.1\r\n")]
    [InlineData("GET /v1/models HTTP/1.1\r\nHost: {0}\r\n")]
    [InlineData("GET /v1/models HTTP/1.1\r\nHost: {0}:80\r\n")]
    public async Task AModelVhost_PlainOrWithAPort_IsStillServed(string requestLine)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(6, allowHosts: Allow);

        var request = string.Format(requestLine, Vhosts.Model) + $"Authorization: Bearer {gateway.Token.Value}\r\nConnection: close\r\n\r\n";
        var (status, _) = await SendAsync(gateway, request);

        Assert.StartsWith("HTTP/1.1 200", status);
        Assert.Single(f.Upstream.Requests);
        Assert.DoesNotContain(f.Log.Read(6), e => e.Kind == GatewayEventKinds.BadRequest);
    }

    [Theory]
    [InlineData("GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\n\r\n")]
    [InlineData("GET http://example.com:8080/ HTTP/1.1\r\nHost: example.com\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n")]
    [InlineData("GET http://[::1]/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://[::1]:8080/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1]\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1]:80\r\n\r\n")]
    [InlineData("GET http://127.0.0.1/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://cursor.com/ HTTP/1.1\r\nHost: cursor.com\r\n\r\n")]
    [InlineData("GET http://cursor.com./ HTTP/1.1\r\nHost: cursor.com.\r\n\r\n")] // a trailing dot: plain characters, refused as before
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com.\r\n\r\n")]
    [InlineData("GET http://api.anthropic.com./ HTTP/1.1\r\nHost: x\r\n\r\n")]
    public async Task APlainOutsideHostOrIpLiteral_IsRefused403AsBefore_NothingDialed(string request)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(7, allowHosts: Allow);

        var (status, rest) = await SendAsync(gateway, request);

        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Contains("is not reachable from this agent", rest);
        var rows = f.Log.Read(7);
        Assert.Contains(rows, e => e.Kind == GatewayEventKinds.HostDenied);
        Assert.DoesNotContain(rows, e => e.Kind == GatewayEventKinds.BadRequest);
        Assert.Empty(f.Upstream.Requests);
        Assert.Empty(f.Dialer!.Dialed);
    }

    [Theory]
    [InlineData("GET http://[::1]:8080/ HTTP/1.1\r\nHost: x\r\n\r\n", "[::1]")]
    [InlineData("GET / HTTP/1.1\r\nHost: [::1]:80\r\n\r\n", "[::1]")]
    [InlineData("GET / HTTP/1.1\r\nHost: Example.COM:8080\r\n\r\n", "Example.COM")]
    [InlineData("GET http://Example.COM/ HTTP/1.1\r\nHost: x\r\n\r\n", "example.com")]
    public async Task TheRefusedHostIsLoggedAsBefore(string request, string vhost)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(8, allowHosts: Allow);

        await SendAsync(gateway, request);

        Assert.Contains(f.Log.Read(8), e => e.Kind == GatewayEventKinds.HostDenied && e.Vhost == vhost);
    }

    // ------------------------------------------------------------------ the helper itself

    [Theory]
    [InlineData("http://ok.example.org/x", null, "ok.example.org")]
    [InlineData("HTTP://ok.example.org:8080/x", null, "ok.example.org")]
    [InlineData("http://ok.example.org", null, "ok.example.org")]
    [InlineData("http://ok.example.org?q", null, "ok.example.org")]
    [InlineData("http://ok.example.org#f", null, "ok.example.org")]
    [InlineData("http://[::1]/", null, "[::1]")]
    [InlineData("http://[::1]:8080/", null, "[::1]")]
    [InlineData("http://[fe80::1:2]:80/", null, "[fe80::1:2]")]
    [InlineData("/x", "ok.example.org", "ok.example.org")]
    [InlineData("/x", "ok.example.org:80", "ok.example.org")]
    [InlineData("/x", "[::1]:80", "[::1]")]
    [InlineData("/x", "[::1]", "[::1]")]
    [InlineData("http://ok.example.org/x", "\0bad", "ok.example.org")] // absolute-form: the Host header is not what is judged
    [InlineData("/x", null, null)]
    [InlineData("/x", "", null)]
    [InlineData("/x", "user@ok.example.org", null)]
    [InlineData("/x", "ok.example.org,ok.example.org", null)]
    [InlineData("/x", "[::1]:80:80", null)]
    [InlineData("/x", "::1", null)]
    [InlineData("http://ok.example.org\\@evil.example/", null, null)]
    [InlineData("http://ok.example.org%2f@evil.example/", null, null)]
    [InlineData("http://evil.example@ok.example.org/", null, null)]
    public void PlainHttpHost_ReadsTheHostAsSent(string target, string? hostHeader, string? expected) =>
        Assert.Equal(expected, RunGateway.PlainHttpHost(target, hostHeader));

    // ------------------------------------------------------------------ CONNECT's host check is unchanged

    [Theory]
    [InlineData("ok.example.org:443", "HTTP/1.1 200")]
    [InlineData("[::1]:443", "HTTP/1.1 200")]
    [InlineData("cursor.com\0.example.org:443", "HTTP/1.1 403")]
    [InlineData("cursor.com%00.example.org:443", "HTTP/1.1 403")]
    [InlineData("[::1]443", "HTTP/1.1 403")]
    [InlineData("ok.example.org", "HTTP/1.1 403")] // CONNECT still needs a port
    public async Task Connect_IsUnchanged(string target, string expected)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(9, allowHosts: [.. Allow, "::1"]);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: x\r\n\r\n");
        client.Dispose();

        Assert.StartsWith(expected, status);
        if (expected.EndsWith("403"))
        {
            Assert.Empty(f.Dialer!.Dialed);
            Assert.Contains(f.Log.Read(9), e => e.Kind == GatewayEventKinds.ConnectDenied && e.Detail == "malformed authority");
        }
        else
        {
            Assert.Single(f.Dialer!.Dialed);
        }
    }

    // ------------------------------------------------------------------ the port: 1 to 5 ASCII digits, 1..65535

    // Port texts that reach the gateway as sent (no space, CR or LF to break the request line).
    private static readonly string[] BadPortsOnTheWire =
        ["+80", "-80", "80\0", "%38%30", "0x50", "8_0", "٨٠", "８０", "", "0", "65536", "123456", "000080", "99999"];

    public static TheoryData<string> BadPorts() => [.. BadPortsOnTheWire];

    // A CONNECT whose request line carries a run token, sent as UTF-8 so a non-ASCII port arrives as its own bytes.
    private static async Task<string> ConnectAsync(RunGateway gateway, string target)
    {
        var request = $"CONNECT {target} HTTP/1.1\r\n{ProxyClient.ProxyAuthorizationLine(gateway.ProxyUrl)}Host: x\r\n\r\n";
        var (status, _) = await SendAsync(gateway, request);
        return status;
    }

    private static void AssertBadConnectPort(GatewayFixture f, long run, string status)
    {
        Assert.StartsWith("HTTP/1.1 400", status);
        var rows = f.Log.Read(run);
        Assert.Contains(rows, e => e.Kind == GatewayEventKinds.BadRequest && e.Status == 400 && e.Detail!.Contains("port"));
        Assert.DoesNotContain(rows, e => e.Kind is GatewayEventKinds.ConnectDenied or GatewayEventKinds.ConnectAllowed);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
    }

    [Theory]
    [MemberData(nameof(BadPorts))]
    public async Task Connect_AnAllowedHostWithABadPort_Is400_NothingResolvedOrDialed(string port)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(10, allowHosts: Allow);

        AssertBadConnectPort(f, 10, await ConnectAsync(gateway, "ok.example.org:" + port));
    }

    // After a bracketed literal everything past "]:" is the port text, so a second port is a bad port.
    [Theory]
    [MemberData(nameof(BadPorts))]
    [InlineData("443:443")]
    public async Task Connect_ABracketedIpv6WithABadPort_Is400_NothingDialed(string port)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(11, allowHosts: [.. Allow, "::1"]);

        AssertBadConnectPort(f, 11, await ConnectAsync(gateway, "[::1]:" + port));
    }

    [Theory]
    [InlineData("cursor.com:443\0")]
    [InlineData("cursor.com:+443")]
    [InlineData("api.anthropic.com:0443\0")]
    public async Task Connect_AFloorHostWithABadPort_Is400_NeverDialed(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(12, allowHosts: [.. Allow, "cursor.com", "api.anthropic.com"]);

        AssertBadConnectPort(f, 12, await ConnectAsync(gateway, target));
    }

    // A well-formed port is judged as before: 443 (with or without leading zeros) tunnels, any other is refused by the
    // port allowlist; a bad host or a missing port is still the 403 malformed authority.
    [Theory]
    [InlineData("ok.example.org:443", "HTTP/1.1 200", null)]
    [InlineData("ok.example.org:00443", "HTTP/1.1 200", null)]
    [InlineData("ok.example.org:1", "HTTP/1.1 403", "port 1 is not allowed")]
    [InlineData("ok.example.org:80", "HTTP/1.1 403", "port 80 is not allowed")]
    [InlineData("ok.example.org:00080", "HTTP/1.1 403", "port 80 is not allowed")]
    [InlineData("ok.example.org:65535", "HTTP/1.1 403", "port 65535 is not allowed")]
    [InlineData("ok.example.org\0:+443", "HTTP/1.1 403", "malformed authority")]
    [InlineData("[::1]", "HTTP/1.1 403", "malformed authority")]
    [InlineData("[cursor.com]:+443", "HTTP/1.1 403", "malformed authority")]
    [InlineData(":443", "HTTP/1.1 403", "malformed authority")]
    [InlineData("ok.example.org:443:443", "HTTP/1.1 403", "malformed authority")] // split at the last ':', the host keeps a ':'
    public async Task Connect_AWellFormedPortOrABadHost_IsJudgedAsBefore(string target, string expected, string? detail)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(13, allowHosts: Allow);

        var status = await ConnectAsync(gateway, target);

        Assert.StartsWith(expected, status);
        var rows = f.Log.Read(13);
        Assert.DoesNotContain(rows, e => e.Kind == GatewayEventKinds.BadRequest);
        if (detail is null)
        {
            Assert.Single(f.Dialer!.Dialed);
            Assert.Equal(443, f.Dialer.Dialed.Single().Port);
        }
        else
        {
            Assert.Empty(f.Dialer!.Dialed);
            Assert.Contains(rows, e => e.Kind == GatewayEventKinds.ConnectDenied && e.Detail == detail);
        }
    }

    [Theory]
    [MemberData(nameof(BadPorts))]
    public async Task PlainHttp_AnAbsoluteFormTargetWithABadPort_Is400_NothingDialed(string port)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(14, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway, $"GET http://ok.example.org:{port}/x HTTP/1.1\r\nHost: ok.example.org\r\n\r\n");

        AssertRefused(f, 14, status);
    }

    [Theory]
    [MemberData(nameof(BadPorts))]
    [InlineData(" 80")]
    public async Task PlainHttp_AHostHeaderWithABadPort_Is400_NothingDialed(string port)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(15, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway, $"GET /x HTTP/1.1\r\nHost: ok.example.org:{port}\r\n\r\n");

        AssertRefused(f, 15, status);
    }

    [Theory]
    [InlineData("GET http://cursor.com:80\0/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: cursor.com:+80\r\n\r\n")]
    [InlineData("GET http://{0}:+80/v1/models HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET /v1/models HTTP/1.1\r\nHost: {0}:80\0\r\n\r\n")]
    public async Task PlainHttp_AFloorOrModelHostWithABadPort_Is400_NothingReached(string request)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(16, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway, string.Format(request, Vhosts.Model));

        AssertRefused(f, 16, status);
    }

    [Theory]
    [InlineData("GET http://{0}:1/v1/models HTTP/1.1\r\nHost: {0}\r\n")]
    [InlineData("GET http://{0}:00080/v1/models HTTP/1.1\r\nHost: {0}\r\n")]
    [InlineData("GET http://{0}:65535/v1/models HTTP/1.1\r\nHost: {0}\r\n")]
    [InlineData("GET /v1/models HTTP/1.1\r\nHost: {0}:00080\r\n")]
    [InlineData("GET /v1/models HTTP/1.1\r\nHost: {0}:65535\r\n")]
    public async Task PlainHttp_AModelVhostWithAWellFormedPort_IsStillServed(string requestLine)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(17, allowHosts: Allow);

        var request = string.Format(requestLine, Vhosts.Model) + $"Authorization: Bearer {gateway.Token.Value}\r\nConnection: close\r\n\r\n";
        var (status, _) = await SendAsync(gateway, request);

        Assert.StartsWith("HTTP/1.1 200", status);
        Assert.Single(f.Upstream.Requests);
        Assert.DoesNotContain(f.Log.Read(17), e => e.Kind == GatewayEventKinds.BadRequest);
    }

    [Theory]
    [InlineData("GET http://example.com:1/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://example.com:00080/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET http://example.com:65535/ HTTP/1.1\r\nHost: x\r\n\r\n")]
    [InlineData("GET / HTTP/1.1\r\nHost: example.com:00080\r\n\r\n")]
    public async Task PlainHttp_AnOutsideHostWithAWellFormedPort_IsRefused403AsBefore(string request)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(18, allowHosts: Allow);

        var (status, _) = await SendAsync(gateway, request);

        Assert.StartsWith("HTTP/1.1 403", status);
        var rows = f.Log.Read(18);
        Assert.Contains(rows, e => e.Kind == GatewayEventKinds.HostDenied);
        Assert.DoesNotContain(rows, e => e.Kind == GatewayEventKinds.BadRequest);
        Assert.Empty(f.Dialer!.Dialed);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("80", 80)]
    [InlineData("00080", 80)]
    [InlineData("443", 443)]
    [InlineData("65535", 65535)]
    [InlineData("+80", null)]
    [InlineData("-80", null)]
    [InlineData(" 80", null)]
    [InlineData("80 ", null)]
    [InlineData("80\0", null)]
    [InlineData("\080", null)]
    [InlineData("8\t0", null)]
    [InlineData("%38%30", null)]
    [InlineData("0x50", null)]
    [InlineData("8_0", null)]
    [InlineData("8,0", null)]
    [InlineData("8.0", null)]
    [InlineData("٨٠", null)]
    [InlineData("８０", null)]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData("00000", null)]
    [InlineData("65536", null)]
    [InlineData("99999", null)]
    [InlineData("123456", null)]
    [InlineData("000080", null)]
    public void ParsePort_TakesOneToFiveAsciiDigitsInRange(string text, int? expected) =>
        Assert.Equal(expected, RunGateway.ParsePort(text));

    [Theory]
    [InlineData("/x", "ok.example.org:00080", "ok.example.org")]
    [InlineData("/x", "ok.example.org:65535", "ok.example.org")]
    [InlineData("http://ok.example.org:1/", null, "ok.example.org")]
    [InlineData("/x", "ok.example.org:+80", null)]
    [InlineData("/x", "ok.example.org: 80", null)]
    [InlineData("/x", "ok.example.org:80 ", null)]
    [InlineData("/x", "ok.example.org:80\0", null)]
    [InlineData("/x", "[::1]:+80", null)]
    [InlineData("/x", "[::1]:", null)]
    [InlineData("http://ok.example.org:000080/", null, null)]
    [InlineData("http://ok.example.org:٨٠/", null, null)]
    public void PlainHttpHost_ABadPortIsNull(string target, string? hostHeader, string? expected) =>
        Assert.Equal(expected, RunGateway.PlainHttpHost(target, hostHeader));
}
