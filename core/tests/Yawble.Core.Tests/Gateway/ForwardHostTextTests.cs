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

    // ------------------------------------------------------------------ CONNECT is unchanged

    [Theory]
    [InlineData("ok.example.org:443", "HTTP/1.1 200")]
    [InlineData("[::1]:443", "HTTP/1.1 200")]
    [InlineData("cursor.com\0.example.org:443", "HTTP/1.1 403")]
    [InlineData("cursor.com%00.example.org:443", "HTTP/1.1 403")]
    [InlineData("[::1]:443:443", "HTTP/1.1 403")]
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
}
