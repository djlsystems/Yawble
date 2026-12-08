using System.Net;
using System.Net.Sockets;
using System.Text;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Bypass inputs against the Cursor floor beyond CursorFloorTests: repeated trailing dots, bracketed authorities, odd
/// ports, whitespace, a NUL inside the name under an allowed domain, non-ASCII look-alikes on a policy, the network ask
/// filter, and the system resolver's handling of a NUL in a name.
/// </summary>
public class CursorFloorVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Allow =
    [
        "cursor.sh", "www.cursor.sh", "api2.cursor.sh", "cursorapi.com", "*.cursor.sh",
        "*.cursorapi.com", "cursor.sh.", "*.example.org", "notcursor.sh",
    ];

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true);
        foreach (var host in new[] { "cursor.sh", "www.cursor.sh", "api2.cursor.sh", "cursorapi.com", "notcursor.sh", "ok.example.org" })
            f.Dialer!.AddName(host, IPAddress.Loopback);
        f.Dialer!.Serve(443, async s =>
        {
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            await s.WriteAsync(buf.AsMemory(0, n));
        });
        return f;
    }

    public static TheoryData<string> Targets() =>
    [
        "cursor.sh..:443", "cursor.sh...:443", "CURSOR.SH..:443", "[cursor.sh]:443", "[CURSOR.SH.]:443",
        "[api2.cursor.sh..]:443", "cursor.sh:0", "cursor.sh:65536", "cursor.sh:99999999999", "cursor.sh:-443",
        "cursor.sh:+443", "cursor.sh:0443", "cursor.sh:443:443", "cursor.sh", "cursor.sh.:", "cursor.sh\t:443",
        "cursor.sh.\t:443", "\tcursor.sh:443", "cursorapi.com:80", "Www.Cursor.Sh.:443", "x.y.z.cursorapi.com.:443",
        "cursor.sh:\t443",
    ];

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task ABypassFormOfACursorHost_IsNeverResolvedNorDialed(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(1, allowHosts: Allow);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n");
        client.Dispose();

        Assert.False(status.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), status);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.DoesNotContain(f.Log.Read(1), e => e.Kind == GatewayEventKinds.ConnectAllowed);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task ABypassForm_WithReadTheWebOn_IsNeverRead(string target)
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name("cursor.sh", [ReadWebDialer.Public]);
        f.Dialer.Name("api2.cursor.sh", [ReadWebDialer.Public]);
        f.Dialer.Name("cursorapi.com", [ReadWebDialer.Public]);
        var gateway = f.Run(2, ReadWebFixture.On, ["notcursor.sh"]);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n");
        client.Dispose();

        Assert.False(status.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), status);
        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
    }

    // Read the web on, with no allowHosts: the plain Cursor names are refused before any read, and nobody is asked.
    [Theory]
    [InlineData("cursor.sh")]
    [InlineData("www.cursor.sh")]
    [InlineData("api2.cursor.sh")]
    [InlineData("cursorapi.com")]
    public async Task ACursorHost_WithReadTheWebOn_IsRefusedAndNobodyAsked(string host)
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name(host, [ReadWebDialer.Public]);
        var gateway = f.Run(5, ReadWebFixture.On);

        var (status, _, client) = await ReadWebFixture.ConnectAsync(gateway, host);
        client.Dispose();

        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
    }

    // A NUL ends the name for the system resolver on some platforms; the gateway must not hand such a name to it.
    [Theory]
    [InlineData("cursor.sh\0.example.org:443")]
    [InlineData("api2.cursor.sh\0.example.org:443")]
    public async Task ACursorHostThenANulUnderAnAllowedDomain_IsNeverResolved(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(3, allowHosts: Allow);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: x\r\n\r\n");
        client.Dispose();

        Assert.False(status.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), status);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
    }

    // What the real resolver does with a NUL in the name: if it stops at the NUL, the name above reaches cursor.sh.
    [Fact]
    public async Task TheSystemResolver_WithANulInTheName()
    {
        IPAddress[]? got = null;
        Exception? error = null;
        try { got = await SocketConnectDialer.Instance.ResolveAsync("localhost\0.example.org", Ct); }
        catch (Exception e) { error = e; }
        TestContext.Current.SendDiagnosticMessage(
            $"resolve localhost\\0.example.org: {(got is null ? "error " + error?.GetType().Name + ": " + error?.Message : string.Join(",", got.Select(a => a.ToString())))}");
    }

    // Latin-1 look-alikes of localhost (they reach the gateway as sent, Latin-1 decoded). System resolvers differ: macOS's
    // folds them onto localhost, and Linux's (systemd-resolved, nss-myhostname) answers every *.localhost with loopback.
    // So the gateway refuses the name itself, before the floor, the allowlist or any lookup: here the name is listed,
    // private targets are allowed and the fake resolver maps it onto loopback, so only that check can refuse it.
    [Theory]
    [InlineData("lºcalhost")]
    [InlineData("local­host")]
    [InlineData("ª.localhost")]
    public async Task ALatin1LookAlikeOfLocalhost_IsRefusedBeforeTheResolver(string name)
    {
        await using var f = await FixtureAsync();
        f.Dialer!.AddName(name, IPAddress.Loopback);
        await using var gateway = f.StartRun(10, allowHosts: [.. Allow, name]);

        var status = await SendConnectAsync(gateway, name + ":443");

        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Contains(f.Log.Read(10), e => e.Kind == GatewayEventKinds.ConnectDenied && e.Detail == "malformed authority");
    }

    [Theory]
    [InlineData("cursor.sh..")]
    [InlineData("cursor.sh...")]
    [InlineData("\tcursor.sh\t")]
    [InlineData("cursor.sh.:443")]
    [InlineData("CURSOR.SH")]
    [InlineData("a.b.cursorapi.com")]
    public void NoNetworkAskIsMadeForACursorForm(string host) => Assert.NotNull(NetworkAskFilter.Problem(host));

    [Theory]
    [InlineData("cursor.sh")]
    [InlineData("api2.cursor.sh")]
    [InlineData("cursorapi.com")]
    public void AParsedHostListRefusesEachCursorHost(string host)
    {
        var list = NetworkAskFilter.ParseHosts([host, $"https://{host}/x", host.ToUpperInvariant() + "."]);
        Assert.Empty(list.Hosts);
        Assert.Equal(3, list.Refused.Count);
    }

    [Theory]
    [InlineData("cursor.sh..")]
    [InlineData("*.cursor.sh..")]
    [InlineData("*.api2.cursor.sh")]
    [InlineData("*.x.cursorapi.com")]
    [InlineData("cursor.sh\0.example.org")]
    public void NoPolicyCanListAnOddFormOfACursorHost(string host) => Assert.NotNull(FloorRules.HostProblem(host));

    [Theory]
    [InlineData("notcursor.sh:443")]
    [InlineData("ok.example.org:443")]
    public async Task ALookAlikeOrAnAllowedDomainHost_StillTunnels(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(4, allowHosts: Allow);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n");
        client.Dispose();

        Assert.StartsWith("HTTP/1.1 200", status);
        Assert.Single(f.Dialer!.Dialed);
    }

    // ------------------------------------------------------------------ the CONNECT host charset

    private static readonly string[] FloorHosts = ["cursor.sh", "api.anthropic.com", "api.x.ai"];

    // Inside a floor host, then under the allowed *.example.org: the name the floor and allowlist see differs from the
    // one a resolver that stops at the character would look up.
    private static readonly string[] Inside = ["\0", "\r", "\n", "\t", "%00", " "];

    // Non-ASCII look-alikes of a floor host: a Latin-1 ordinal indicator and soft hyphen (sent as Latin-1), a fullwidth
    // dot and an ideographic dot (sent as UTF-8, so the gateway reads non-ASCII Latin-1 bytes).
    private static readonly string[] NonAscii =
    [
        "cursºr.com", "cur­sor.com", "cursor．com", "cursor。com",
        "api.anthrºpic.com", "api.x.a­i", "api．x.ai", "api.anthropic。com",
    ];

    public static TheoryData<string> BadCharacterHosts()
    {
        var data = new TheoryData<string>();
        foreach (var h in FloorHosts)
            foreach (var c in Inside)
                data.Add(h + c + ".example.org");
        foreach (var h in NonAscii)
        {
            data.Add(h);
            data.Add(h + ".example.org");
        }
        return data;
    }

    private static Task<GatewayFixture> CharsetFixtureAsync() => FixtureAsync();

    // Each bad host is listed exactly too, so only the charset check can refuse the bare non-ASCII forms.
    private static string[] CharsetAllow() => [.. Allow, .. NonAscii, "127.0.0.1", "::1"];

    // Latin-1 when every character fits (the gateway reads the request as Latin-1), else UTF-8.
    private static async Task<string> SendConnectAsync(RunGateway gateway, string authority)
    {
        var stream = await ProxyClient.ConnectAsync(gateway.Port);
        await using var _ = stream;
        var hostEncoding = authority.All(c => c <= 'ÿ') ? Encoding.Latin1 : Encoding.UTF8;
        byte[] bytes =
        [
            .. Encoding.ASCII.GetBytes("CONNECT "), .. hostEncoding.GetBytes(authority),
            .. Encoding.ASCII.GetBytes(" HTTP/1.1\r\n" + ProxyClient.ProxyAuthorizationLine(gateway.ProxyUrl) + "Host: x\r\n\r\n"),
        ];
        await stream.WriteAsync(bytes, Ct);
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') line.Append((char)one[0]);
        return line.ToString();
    }

    [Theory]
    [MemberData(nameof(BadCharacterHosts))]
    public async Task AHostWithAControlSpacePercentOrNonAsciiCharacter_IsRefused_NothingResolvedNorDialed(string host)
    {
        await using var f = await CharsetFixtureAsync();
        foreach (var h in FloorHosts) f.Dialer!.AddName(h, IPAddress.Loopback);
        await using var gateway = f.StartRun(6, allowHosts: CharsetAllow());

        var status = await SendConnectAsync(gateway, host + ":443");

        Assert.StartsWith("HTTP/1.1 4", status);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.DoesNotContain(f.Log.Read(6), e => e.Kind == GatewayEventKinds.ConnectAllowed);
        // A request line the parser still reads (no CR, LF or space) reaches the CONNECT check and is refused there.
        if (!host.Contains('\r') && !host.Contains('\n') && !host.Contains(' '))
        {
            Assert.StartsWith("HTTP/1.1 403", status);
            Assert.Contains(f.Log.Read(6), e => e.Kind == GatewayEventKinds.ConnectDenied && e.Detail == "malformed authority");
        }
    }

    [Theory]
    [MemberData(nameof(BadCharacterHosts))]
    public async Task AHostWithABadCharacter_WithReadTheWebOn_IsNeverReadNorAsked(string host)
    {
        await using var f = await ReadWebFixture.StartAsync();
        foreach (var h in FloorHosts) f.Dialer.Name(h, [ReadWebDialer.Public]);
        var gateway = f.Run(7, ReadWebFixture.On, ["*.example.org"]);

        var status = await SendConnectAsync(gateway, host + ":443");

        Assert.StartsWith("HTTP/1.1 4", status);
        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
    }

    [Theory]
    [InlineData("ok.example.org:443", "ok.example.org")]
    [InlineData("notcursor.sh:443", "notcursor.sh")]
    [InlineData("127.0.0.1:443", null)]
    [InlineData("[::1]:443", null)]
    public async Task APlainHostOrAnIpLiteral_StillTunnels(string target, string? resolved)
    {
        await using var f = await CharsetFixtureAsync();
        await using var gateway = f.StartRun(8, allowHosts: CharsetAllow());

        var status = await SendConnectAsync(gateway, target);

        Assert.StartsWith("HTTP/1.1 200", status);
        Assert.Equal(resolved is null ? [] : [resolved], f.Dialer!.Resolved.ToArray());
        Assert.Single(f.Dialer.Dialed);
    }

    [Theory]
    [InlineData("[cursor.sh]:443")]
    [InlineData("[::1%00]:443")]
    [InlineData("[::1\0]:443")]
    [InlineData("[127.0.0.1]:443")]
    [InlineData("[::g]:443")]
    [InlineData("[]:443")]
    public async Task ABracketedAuthority_ThatIsNotAnIpv6Literal_IsMalformed(string target)
    {
        await using var f = await CharsetFixtureAsync();
        await using var gateway = f.StartRun(9, allowHosts: [.. CharsetAllow(), "[cursor.sh]", "127.0.0.1"]);

        var status = await SendConnectAsync(gateway, target);

        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Contains(f.Log.Read(9), e => e.Kind == GatewayEventKinds.ConnectDenied && e.Detail == "malformed authority");
    }

    [Theory]
    [InlineData("cursºr.com")]
    [InlineData("cur­sor.com")]
    [InlineData("cursor．com")]
    [InlineData("cursor。com")]
    [InlineData("api.anthrºpic.com")]
    [InlineData("api．x.ai")]
    [InlineData("café.example.org")]
    [InlineData("a\tb.example.org")]
    [InlineData("a%00.example.org")]
    public void NoPolicyCanListANonAsciiOrOddCharacterExactHost(string host) => Assert.NotNull(FloorRules.HostProblem(host));

    [Theory]
    [InlineData("ok.example.org")]
    [InlineData("xn--caf-dma.example.org")]
    [InlineData("a-b.example.org")]
    public void APlainAsciiExactHost_IsStillAllowedOnAPolicy(string host) => Assert.Null(FloorRules.HostProblem(host));
}
