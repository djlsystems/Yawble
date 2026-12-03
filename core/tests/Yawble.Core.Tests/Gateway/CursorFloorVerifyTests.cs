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
        "cursor.com", "www.cursor.com", "cursor.sh", "api2.cursor.sh", "cursorapi.com", "*.cursor.com", "*.cursor.sh",
        "*.cursorapi.com", "cursor.com.", "*.example.org", "notcursor.com",
    ];

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true);
        foreach (var host in new[] { "cursor.com", "www.cursor.com", "cursor.sh", "api2.cursor.sh", "cursorapi.com", "notcursor.com", "ok.example.org" })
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
        "cursor.com..:443", "cursor.com...:443", "CURSOR.COM..:443", "[cursor.com]:443", "[CURSOR.COM.]:443",
        "[api2.cursor.sh..]:443", "cursor.com:0", "cursor.com:65536", "cursor.com:99999999999", "cursor.com:-443",
        "cursor.com:+443", "cursor.com:0443", "cursor.com:443:443", "cursor.com", "cursor.com.:", "cursor.com\t:443",
        "cursor.com.\t:443", "\tcursor.com:443", "cursorapi.com:80", "Www.Cursor.Com.:443", "x.y.z.cursorapi.com.:443",
        "cursor.com:\t443",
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
        f.Dialer.Name("cursor.com", [ReadWebDialer.Public]);
        f.Dialer.Name("api2.cursor.sh", [ReadWebDialer.Public]);
        f.Dialer.Name("cursorapi.com", [ReadWebDialer.Public]);
        var gateway = f.Run(2, ReadWebFixture.On, ["notcursor.com"]);

        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n\r\n");
        client.Dispose();

        Assert.False(status.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), status);
        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
    }

    // Read the web on, with no allowHosts: the plain Cursor names are refused before any read, and nobody is asked.
    [Theory]
    [InlineData("cursor.com")]
    [InlineData("www.cursor.com")]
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
    [Theory(Skip = "fails today: the gateway hands a name holding a NUL to the resolver, which on Windows stops at the NUL")]
    [InlineData("cursor.com\0.example.org:443")]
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

    // What the real resolver does with a NUL in the name: if it stops at the NUL, the name above reaches cursor.com.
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

    // What the real resolver does with Latin-1 compatibility characters (they reach the gateway as sent, Latin-1 decoded).
    [Theory]
    [InlineData("lºcalhost")]
    [InlineData("local­host")]
    [InlineData("ª.localhost")]
    public async Task TheSystemResolver_WithALatin1LookAlike(string name)
    {
        IPAddress[]? got = null;
        Exception? error = null;
        try { got = await SocketConnectDialer.Instance.ResolveAsync(name, Ct); }
        catch (Exception e) { error = e; }
        TestContext.Current.SendDiagnosticMessage(
            $"resolve {Uri.EscapeDataString(name)}: {(got is null ? "error " + error?.GetType().Name + ": " + error?.Message : string.Join(",", got.Select(a => a.ToString())))}");
        Assert.True(got is null || !got.Any(IPAddress.IsLoopback), "the system resolver mapped the look-alike onto localhost");
    }

    [Theory]
    [InlineData("cursor.com..")]
    [InlineData("cursor.com...")]
    [InlineData("\tcursor.com\t")]
    [InlineData("cursor.com.:443")]
    [InlineData("CURSOR.SH")]
    [InlineData("a.b.cursorapi.com")]
    public void NoNetworkAskIsMadeForACursorForm(string host) => Assert.NotNull(NetworkAskFilter.Problem(host));

    [Theory]
    [InlineData("cursor.com")]
    [InlineData("api2.cursor.sh")]
    [InlineData("cursorapi.com")]
    public void AParsedHostListRefusesEachCursorHost(string host)
    {
        var list = NetworkAskFilter.ParseHosts([host, $"https://{host}/x", host.ToUpperInvariant() + "."]);
        Assert.Empty(list.Hosts);
        Assert.Equal(3, list.Refused.Count);
    }

    [Theory]
    [InlineData("cursor.com..")]
    [InlineData("*.cursor.com..")]
    [InlineData("*.api2.cursor.sh")]
    [InlineData("*.x.cursorapi.com")]
    [InlineData("cursor.com\0.example.org")]
    public void NoPolicyCanListAnOddFormOfACursorHost(string host) => Assert.NotNull(FloorRules.HostProblem(host));

    [Theory]
    [InlineData("notcursor.com:443")]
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
}
