using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Yawble.Core.Gateway;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Cursor's hosts (cursor.com, cursor.sh, cursorapi.com and every host under them) are on the floor: a CONNECT to one is
/// refused whatever the run's allowHosts list, with or without the run token, in upper case, with a trailing dot or with
/// its port; no policy can list one. A look-alike that is not Cursor's, an allowed host and the grok vhost still pass.
/// In memory: the fake dialer resolves every name here to 127.0.0.1 and serves an echo on 443, so a host the floor let
/// through would open a tunnel.
/// </summary>
public class CursorFloorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] CursorHosts =
        ["cursor.com", "www.cursor.com", "cursor.sh", "api2.cursor.sh", "cursorapi.com", "repo42.cursorapi.com"];

    private static readonly string[] LookAlikes = ["notcursor.com", "cursor.com.example.org", "cursor.shop", "mycursorapi.com"];

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true);
        foreach (var host in CursorHosts.Concat(LookAlikes)) f.Dialer!.AddName(host, IPAddress.Loopback);
        f.Dialer!.Serve(443, async s =>
        {
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            await s.WriteAsync(buf.AsMemory(0, n));
        });
        return f;
    }

    // Every Cursor host and pattern, as a policy that tried to open them would list them.
    private static readonly string[] AllowEverything =
    [
        .. CursorHosts, "*.cursor.com", "*.cursor.sh", "*.cursorapi.com", "cursor.com.", "CURSOR.COM",
        .. LookAlikes, "localhost",
    ];

    public static TheoryData<string> CursorTargets()
    {
        var data = new TheoryData<string>();
        foreach (var host in CursorHosts) data.Add($"{host}:443");
        data.Add("CURSOR.COM:443");
        data.Add("Api2.Cursor.SH:443");
        data.Add("cursor.com.:443");
        data.Add("api2.cursor.sh.:443");
        data.Add("WWW.CURSOR.COM.:443");
        data.Add("cursorapi.com..:443");
        return data;
    }

    [Theory]
    [MemberData(nameof(CursorTargets))]
    public async Task ConnectToACursorHost_IsRefusedByTheFloor_EvenWhenAllowListed(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(1, allowHosts: AllowEverything);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n");
        client.Dispose();

        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        var denied = Assert.Single(f.Log.Read(1), e => e.Kind == GatewayEventKinds.ConnectDenied);
        Assert.Equal(target, denied.Target);
        Assert.Contains("never reachable", denied.Detail);
        Assert.True(denied.Guardrail);
    }

    [Theory]
    [MemberData(nameof(CursorTargets))]
    public async Task ConnectToACursorHost_WithoutTheRunToken_IsRefusedToo(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(2, allowHosts: AllowEverything);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n", runToken: false);
        client.Dispose();

        Assert.False(status.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), status);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
    }

    [Theory]
    [InlineData("notcursor.com")]
    [InlineData("cursor.com.example.org")]
    [InlineData("cursor.shop")]
    [InlineData("mycursorapi.com")]
    [InlineData("localhost")]
    public async Task ALookAlikeOrAnAllowedHost_StillOpensATunnel(string host)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(3, allowHosts: AllowEverything);

        var (status, stream, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n");
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            while (await ReadLineAsync(stream) != "") { }
            await stream.WriteAsync("ping"u8.ToArray(), Ct);
            var buf = new byte[4];
            await stream.ReadExactlyAsync(buf, Ct);
            Assert.Equal("ping", Encoding.ASCII.GetString(buf));
        }
        Assert.DoesNotContain(f.Log.Read(3), e => e.Kind == GatewayEventKinds.ConnectDenied);
    }

    [Fact]
    public async Task TheGrokVhost_StillServesARun()
    {
        await using var f = await FixtureAsync();
        FakeSecrets.WriteGrokAuth(f.GrokHome, FakeSecrets.GrokSession1, f.Clock.Now.AddHours(1));
        await using var gateway = f.StartRun(4, allowHosts: AllowEverything);
        using var http = ProxyClient.For(gateway);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{Vhosts.Grok}/v1/models");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        using var resp = await http.SendAsync(req, Ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Single(f.Upstream.Requests);
    }

    [Theory]
    [InlineData("cursor.com")]
    [InlineData("www.cursor.com")]
    [InlineData("cursor.sh")]
    [InlineData("api2.cursor.sh")]
    [InlineData("cursorapi.com")]
    [InlineData("repo42.cursorapi.com")]
    [InlineData("CURSOR.COM")]
    [InlineData("Api2.Cursor.Sh")]
    [InlineData("cursor.com.")]
    [InlineData("api2.cursor.sh..")]
    [InlineData("cursor.com:443")]
    [InlineData("api2.cursor.sh.:443")]
    [InlineData(" cursor.com ")]
    public void IsNeverConnect_CatchesEveryFormOfACursorHost(string host)
    {
        Assert.True(Vhosts.IsNeverConnect(host));
        Assert.False(Vhosts.HostAllowed(host, [host, host.Trim(), "*.cursor.com", "*.cursor.sh", "*.cursorapi.com"]));
    }

    [Theory]
    [InlineData("notcursor.com")]
    [InlineData("cursor.com.example.org")]
    [InlineData("cursor.shop")]
    [InlineData("mycursorapi.com")]
    [InlineData("cursorapi.com.evil.net")]
    [InlineData("grok.yawble.internal")]
    [InlineData("registry.npmjs.org")]
    public void IsNeverConnect_LeavesALookAlikeAlone(string host)
    {
        Assert.False(Vhosts.IsNeverConnect(host));
        Assert.True(Vhosts.HostAllowed(host, [host]));
    }

    [Theory]
    [InlineData("cursor.com")]
    [InlineData("www.cursor.com")]
    [InlineData("cursor.sh")]
    [InlineData("api2.cursor.sh")]
    [InlineData("cursorapi.com")]
    [InlineData("repo42.cursorapi.com")]
    [InlineData("cursor.com.")]
    [InlineData("api2.cursor.sh.")]
    public void NoPolicyCanListACursorHost(string host)
    {
        var problem = FloorRules.HostProblem(host);
        Assert.NotNull(problem);
        Assert.Contains("model vendor", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("*.cursor.com")]
    [InlineData("*.cursor.sh")]
    [InlineData("*.cursorapi.com")]
    [InlineData("*.cursor.com.")]
    public void NoPolicyCanListACursorDomain(string pattern)
    {
        var problem = FloorRules.HostProblem(pattern);
        Assert.NotNull(problem);
        Assert.Contains("model vendor", problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CURSOR.COM")]
    [InlineData("cursor.com:443")]
    [InlineData("*.CURSOR.SH")]
    public void UpperCaseOrAPort_IsRefusedAsAPolicyHostToo(string host) =>
        Assert.NotNull(FloorRules.HostProblem(host));

    [Theory]
    [InlineData("notcursor.com")]
    [InlineData("cursor.com.example.org")]
    [InlineData("cursor.shop")]
    [InlineData("*.notcursor.com")]
    [InlineData("*.mycursorapi.com")]
    public void APolicyMayListALookAlike(string host) =>
        Assert.Null(FloorRules.HostProblem(host));

    [Fact]
    public void TheFloorListsAndTheGatewayListAgree()
    {
        foreach (var host in new[] { "cursor.com", "cursor.sh", "cursorapi.com" })
        {
            Assert.Contains(host, Vhosts.NeverConnect);
            Assert.Contains(host, FloorRules.VendorHosts);
            Assert.Contains(host, FloorRules.VendorDomains);
            Assert.True(FloorRules.IsVendorHost("sub." + host));
        }
    }

    private static async Task<string> ReadLineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (await s.ReadAsync(one) == 1 && one[0] != '\n') if (one[0] != '\r') sb.Append((char)one[0]);
        return sb.ToString();
    }
}
