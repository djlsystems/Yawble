using System.Diagnostics;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// A tester's check of CONNECT asking for the run token, and of the connection caps and the head timeout.
/// The bypass inputs not already in GatewayConnectTokenTests / GatewayLimitsTests: the token in the wrong header, in the
/// Basic user instead of the password, a second Proxy-Authorization after a wrong first one, Proxy-Authorization standing
/// in for a model vhost's Bearer, Proxy-Authorization forwarded upstream; a slot given back after a 407, a 400, a 408, a
/// failed dial, a tunnel cut by either end, a silent client at the cap, and after each malformed chunk size. In memory
/// only: no port bound, no real CLI, fake secrets.
/// </summary>
public sealed class GatewayConnectVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Port = 8443;

    private static GatewayHost Host(GatewayFixture f, int perRun = 100, int total = 1000, TimeSpan? headTimeout = null) =>
        new(new GatewayCredentials(f.Credentials, f.GrokHome, null, f.Clock), f.Log, f.Tokens, new GatewayHostOptions
        {
            Upstreams = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase) { [Vhosts.Model] = f.Upstream.BaseUri },
            ConnectPorts = new HashSet<int> { Port, 9443 },
            AllowPrivateConnectTargets = true,
            Listener = () => new InMemoryGatewayListener(),
            UpstreamHandler = f.Upstream.Handler,
            ConnectDialer = f.Dialer,
            MaxConnectionsPerRun = perRun,
            MaxConnections = total,
            RequestHeadTimeout = headTimeout ?? TimeSpan.FromSeconds(30),
        });

    private static RunGateway Run(GatewayHost host, long runId) =>
        host.Start(new RunGatewaySpec(runId, $"Alpha/m{runId}", GatewayFixture.AllModelVhosts, ["localhost"], TimeSpan.FromHours(1)) { RunKey = $"run-{runId}" },
            new NoBus());

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true, connectPorts: new HashSet<int> { Port });
        f.Dialer!.Serve(Port, async s =>
        {
            var buf = new byte[64];
            int n;
            while ((n = await s.ReadAsync(buf)) > 0) await s.WriteAsync(buf.AsMemory(0, n));
        });
        return f;
    }

    private static string Basic(string userAndPassword) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(userAndPassword));

    private static string Connect(params string[] headerLines) =>
        $"CONNECT localhost:{Port} HTTP/1.1\r\nHost: localhost:{Port}\r\n" + string.Concat(headerLines.Select(h => h + "\r\n")) + "\r\n";

    private static async Task<string> StatusAsync(RunGateway gateway, string request)
    {
        var (status, _, client) = await ProxyClient.RawAsync(gateway, request, runToken: false);
        client.Dispose();
        return status;
    }

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(10, Ct);
        }
    }

    private static async Task<string> ReadToCloseAsync(Stream s, TimeSpan within)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timer.CancelAfter(within);
        var all = new MemoryStream();
        var buf = new byte[1024];
        try
        {
            int n;
            while ((n = await s.ReadAsync(buf, timer.Token)) > 0) all.Write(buf, 0, n);
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            Assert.Fail($"the gateway kept the connection open longer than {within}");
        }
        catch (IOException)
        {
        }
        return Encoding.ASCII.GetString(all.ToArray());
    }

    private static async Task AssertTunnelAsync(RunGateway gateway)
    {
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, Connect("Proxy-Authorization: " + Basic("yawble:" + gateway.Token.Value)), runToken: false);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            while (await ReadLineAsync(stream) != "") { }
            await stream.WriteAsync("ping"u8.ToArray(), Ct);
            var buf = new byte[4];
            await stream.ReadExactlyAsync(buf, Ct);
            Assert.Equal("ping", Encoding.ASCII.GetString(buf));
        }
    }

    private static async Task<string> ReadLineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (await s.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') sb.Append((char)one[0]);
        return sb.ToString();
    }

    // ---- The run token on CONNECT ----

    [Fact]
    public async Task TheTokenAnywhereButProxyAuthorization_IsRefused407_NothingDialed()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(1, allowHosts: ["localhost"]);
        var token = gateway.Token.Value;
        foreach (var line in new[]
                 {
                     $"Authorization: Bearer {token}",
                     $"Authorization: {Basic("yawble:" + token)}",
                     $"X-Proxy-Authorization: {Basic("yawble:" + token)}",
                     $"Proxy-Authorization-X: Bearer {token}",
                     $"x-api-key: {token}",
                     $"Cookie: token={token}",
                 })
            Assert.StartsWith("HTTP/1.1 407", await StatusAsync(gateway, Connect(line)));
        // The token in the CONNECT target's userinfo or in a query is not a credential either.
        Assert.StartsWith("HTTP/1.1 407", await StatusAsync(gateway, $"CONNECT yawble:{token}@localhost:{Port} HTTP/1.1\r\nHost: localhost:{Port}\r\n\r\n"));
        Assert.Empty(f.Dialer!.Dialed);
        Assert.DoesNotContain(f.Log.Read(1), e => e.Kind == GatewayEventKinds.ConnectAllowed);
    }

    [Fact]
    public async Task TheTokenAsTheBasicUser_WithAnotherPassword_OrWithWhitespaceAround_IsRefused()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(2, allowHosts: ["localhost"]);
        var token = gateway.Token.Value;
        foreach (var value in new[]
                 {
                     Basic(token + ":yawble"),
                     Basic(token + ":" + token[..^1]),
                     Basic("yawble: " + token),
                     Basic("yawble:" + token + " "),
                     Basic("yawble:" + token.ToUpperInvariant()),
                     Basic("yawble:" + token.ToLowerInvariant()),
                     "Bearer " + token.ToUpperInvariant(),
                     "Bearer " + token + " " + token,
                     "Bearertoken" + token,
                     "Basic\t" + Convert.ToBase64String(Encoding.UTF8.GetBytes("yawble:wrong")),
                 })
            Assert.StartsWith("HTTP/1.1 407", await StatusAsync(gateway, Connect("Proxy-Authorization: " + value)));
        Assert.Empty(f.Dialer!.Dialed);
        Assert.All(f.Log.Read(2).Where(e => e.Kind == GatewayEventKinds.Unauthorized), e => Assert.DoesNotContain(token, e.Detail!));
    }

    [Fact]
    public async Task AWrongFirstProxyAuthorization_FollowedByTheRightOne_IsRefused()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(3, allowHosts: ["localhost"]);
        var token = gateway.Token.Value;
        Assert.StartsWith("HTTP/1.1 407", await StatusAsync(gateway,
            Connect("Proxy-Authorization: " + Basic("yawble:wrong"), "Proxy-Authorization: " + Basic("yawble:" + token))));
        Assert.StartsWith("HTTP/1.1 407", await StatusAsync(gateway,
            Connect("Proxy-Authorization: ", "Proxy-Authorization: Bearer " + token)));
        Assert.Empty(f.Dialer!.Dialed);
    }

    [Fact]
    public async Task ProxyAuthorization_IsNotAModelVhostsCredential_AndIsNeverForwardedUpstream()
    {
        await using var f = await FixtureAsync();
        f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
        await using var gateway = f.StartRun(4, allowHosts: ["localhost"]);
        var token = gateway.Token.Value;
        var proxyAuth = "Proxy-Authorization: " + Basic("yawble:" + token);

        // Only Proxy-Authorization: the model vhost still wants its Bearer run token.
        var onlyProxy = $"POST http://{Vhosts.Model}/v1/messages HTTP/1.1\r\nHost: {Vhosts.Model}\r\n{proxyAuth}\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}";
        Assert.StartsWith("HTTP/1.1 401", await StatusAsync(gateway, onlyProxy));
        Assert.Empty(f.Upstream.Requests);

        // Both: forwarded with the real credential, and no Proxy-Authorization reaches the upstream.
        var both = $"POST http://{Vhosts.Model}/v1/messages HTTP/1.1\r\nHost: {Vhosts.Model}\r\nAuthorization: Bearer {token}\r\n{proxyAuth}\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}";
        Assert.StartsWith("HTTP/1.1 200", await StatusAsync(gateway, both));
        var seen = Assert.Single(f.Upstream.Requests);
        Assert.DoesNotContain(seen.Headers, h => h.Key.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(seen.Headers, h => h.Value.Contains(token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheRefusalText_AndTheLog_NeverCarryWhatWasPresented()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(5, allowHosts: ["localhost"]);
        await using var other = f.StartRun(6, allowHosts: ["localhost"]);
        var otherToken = other.Token.Value;
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, Connect("Proxy-Authorization: " + Basic("yawble:" + otherToken)), runToken: false);
        string reply;
        using (client) reply = status + "\n" + await ReadToCloseAsync(stream, TimeSpan.FromSeconds(5));
        Assert.StartsWith("HTTP/1.1 407", status);
        Assert.DoesNotContain(otherToken, reply);
        Assert.DoesNotContain(gateway.Token.Value, reply);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("yawble:" + otherToken)), reply);
        foreach (var e in f.Log.Read(5).Concat(f.Log.Read(6)))
        {
            var row = $"{e.Kind} {e.Vhost} {e.Method} {e.Target} {e.Detail}";
            Assert.DoesNotContain(otherToken, row);
            Assert.DoesNotContain(gateway.Token.Value, row);
        }
        Assert.Equal($"http://<redacted>@127.0.0.1:{gateway.Port}", RunGateway.WithoutCredentials(gateway.ProxyUrl.ToString()).TrimEnd('/'));
    }

    // ---- Slots and the head timeout ----

    [Fact]
    public async Task EveryRefusalOrError_GivesItsSlotBack_AtACapOfOne()
    {
        await using var f = await FixtureAsync();
        using var host = Host(f, perRun: 1, headTimeout: TimeSpan.FromMilliseconds(300));
        await using var gateway = Run(host, 7);
        var token = gateway.Token.Value;

        // 407: no token, a wrong token.
        for (var i = 0; i < 3; i++) Assert.StartsWith("HTTP/1.1 407", await StatusAsync(gateway, Connect()));
        await WaitForAsync(() => gateway.OpenConnections == 0, "the 407s' slots back");
        // 403: a host off the allowlist, with the token.
        Assert.StartsWith("HTTP/1.1 403", await StatusAsync(gateway,
            $"CONNECT example.org:{Port} HTTP/1.1\r\nHost: example.org:{Port}\r\nProxy-Authorization: Bearer {token}\r\n\r\n"));
        await WaitForAsync(() => gateway.OpenConnections == 0, "the 403's slot back");
        // A dial that fails: the port is allowed but nothing serves it.
        var failed = await StatusAsync(gateway, $"CONNECT localhost:9443 HTTP/1.1\r\nHost: localhost:9443\r\nProxy-Authorization: Bearer {token}\r\n\r\n");
        Assert.False(failed.StartsWith("HTTP/1.1 200"), failed);
        await WaitForAsync(() => gateway.OpenConnections == 0, "the failed dial's slot back");
        // 400: a malformed head.
        Assert.StartsWith("HTTP/1.1 400", await StatusAsync(gateway, "NOT A REQUEST\r\n\r\n"));
        await WaitForAsync(() => gateway.OpenConnections == 0, "the 400's slot back");
        // 408: half a head, then silence past the timeout.
        await using (var half = await ProxyClient.ConnectAsync(gateway.Port))
        {
            await half.WriteAsync("GET http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus"u8.ToArray(), Ct);
            Assert.StartsWith("HTTP/1.1 408", await ReadToCloseAsync(half, TimeSpan.FromSeconds(5)));
        }
        await WaitForAsync(() => gateway.OpenConnections == 0 && host.Connections.Open == 0, "the 408's slot back");

        await AssertTunnelAsync(gateway);
        await WaitForAsync(() => gateway.OpenConnections == 0 && host.Connections.Open == 0, "the tunnel's slot back");
    }

    [Fact]
    public async Task ATunnelCutByTheClient_OrByTheFarEnd_GivesItsSlotBack()
    {
        await using var f = await FixtureAsync();
        f.Dialer!.Serve(9443, async s => await s.WriteAsync("bye"u8.ToArray())); // the far end says bye and closes
        using var host = Host(f, perRun: 1);
        await using var gateway = Run(host, 8);
        var token = gateway.Token.Value;

        var (status, stream, client) = await ProxyClient.RawAsync(gateway, Connect("Proxy-Authorization: Bearer " + token), runToken: false);
        Assert.StartsWith("HTTP/1.1 200", status);
        await WaitForAsync(() => gateway.OpenConnections == 1, "the tunnel open");
        client.Dispose(); // the client goes away mid-tunnel
        await WaitForAsync(() => gateway.OpenConnections == 0, "the client-cut tunnel's slot back");

        var (status2, stream2, client2) = await ProxyClient.RawAsync(gateway,
            $"CONNECT localhost:9443 HTTP/1.1\r\nHost: localhost:9443\r\nProxy-Authorization: Bearer {token}\r\n\r\n", runToken: false);
        using (client2)
        {
            Assert.StartsWith("HTTP/1.1 200", status2);
            Assert.Contains("bye", await ReadToCloseAsync(stream2, TimeSpan.FromSeconds(5)));
        }
        await WaitForAsync(() => gateway.OpenConnections == 0 && host.Connections.Open == 0, "the far-end-cut tunnel's slot back");
        _ = stream;
    }

    [Fact]
    public async Task SilentClientsHoldingTheCap_AreClosedAtTheHeadTimeout_ThenTheRunIsServedAgain()
    {
        await using var f = await FixtureAsync();
        using var host = Host(f, perRun: 2, headTimeout: TimeSpan.FromMilliseconds(400));
        await using var gateway = Run(host, 9);
        var silent = new[] { await ProxyClient.ConnectAsync(gateway.Port), await ProxyClient.ConnectAsync(gateway.Port) };
        await WaitForAsync(() => gateway.OpenConnections == 2, "the cap held by silent clients");
        await using (var over = await ProxyClient.ConnectAsync(gateway.Port))
            Assert.StartsWith("HTTP/1.1 503", await ReadToCloseAsync(over, TimeSpan.FromSeconds(5)));

        // A silent client gets no 408 (nothing was sent): it is just closed.
        foreach (var s in silent) Assert.Equal("", await ReadToCloseAsync(s, TimeSpan.FromSeconds(5)));
        await WaitForAsync(() => gateway.OpenConnections == 0 && host.Connections.Open == 0, "the silent clients' slots back");
        await AssertTunnelAsync(gateway);
        foreach (var s in silent) await s.DisposeAsync();
    }

    [Fact]
    public async Task ATunnelStreamingLongerThanTheHeadTimeout_IsNotCutOff_AndHoldsItsSlotMeanwhile()
    {
        await using var f = await FixtureAsync();
        using var host = Host(f, perRun: 1, headTimeout: TimeSpan.FromMilliseconds(200));
        await using var gateway = Run(host, 10);
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, Connect("Proxy-Authorization: Bearer " + gateway.Token.Value), runToken: false);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            while (await ReadLineAsync(stream) != "") { }
            for (var i = 0; i < 5; i++)
            {
                await Task.Delay(150, Ct); // 750 ms in all, well past the head timeout
                await stream.WriteAsync("ping"u8.ToArray(), Ct);
                var buf = new byte[4];
                await stream.ReadExactlyAsync(buf, Ct);
                Assert.Equal("ping", Encoding.ASCII.GetString(buf));
            }
            Assert.Equal(1, gateway.OpenConnections);
            await using (var over = await ProxyClient.ConnectAsync(gateway.Port))
                Assert.StartsWith("HTTP/1.1 503", await ReadToCloseAsync(over, TimeSpan.FromSeconds(5)));
        }
        await WaitForAsync(() => gateway.OpenConnections == 0, "the tunnel's slot back");
    }

    // ---- A chunk size that is not a number ----

    public static TheoryData<string, string> BadChunkSizes() => new()
    {
        { "not hex", "zz" },
        { "empty", "" },
        { "negative once read as a 64-bit number", "ffffffffffffffff" },
        { "too big for 64 bits", "1ffffffffffffffff" },
    };

    [Theory]
    [MemberData(nameof(BadChunkSizes))]
    public async Task ABadChunkSize_ClosesTheConnection_AndGivesItsSlotBack(string why, string size)
    {
        await using var f = await FixtureAsync();
        using var host = Host(f, perRun: 1);
        await using var gateway = Run(host, 11);
        await using (var s = await ProxyClient.ConnectAsync(gateway.Port))
        {
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                $"POST http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\nTransfer-Encoding: chunked\r\n\r\n{size}\r\n"), Ct);
            await ReadToCloseAsync(s, TimeSpan.FromSeconds(5));
        }
        await WaitForAsync(() => gateway.OpenConnections == 0 && host.Connections.Open == 0, $"the slot back after a chunk size {why}");
        var (again, _, c) = await ProxyClient.RawAsync(gateway, "GET http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\n\r\n");
        using (c) Assert.StartsWith("HTTP/1.1 401", again);
    }

    /// <summary>
    /// A chunk size that is not hex, empty, or out of range (negative as a long, or past it) is answered 400 Bad Request
    /// and logged as a bad request, as a bad Content-Length is.
    /// </summary>
    [Theory]
    [MemberData(nameof(BadChunkSizes))]
    public async Task ABadChunkSize_IsAnswered400_AndLoggedAsABadRequest(string why, string size)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(12);
        string reply;
        await using (var s = await ProxyClient.ConnectAsync(gateway.Port))
        {
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                $"POST http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\nTransfer-Encoding: chunked\r\n\r\n{size}\r\n"), Ct);
            reply = await ReadToCloseAsync(s, TimeSpan.FromSeconds(5));
        }
        Assert.True(reply.StartsWith("HTTP/1.1 400"), $"chunk size {why}: got '{reply}'");
        Assert.Contains(f.Log.Read(12), e => e.Kind == GatewayEventKinds.BadRequest && e.Status == 400);
    }

    // ---- The chunk size parse: bypass inputs ----

    /// <summary>
    /// (why, chunked body as sent after the head, expected status, expected log kind). A body that parses reaches the bus
    /// with no run token, so it is answered 401 and logged Unauthorized; a size the parser refuses is 400; a size past
    /// MaxRequestBody (64 MiB by default) is 413 before any buffer is made for it, including when the first chunk already
    /// counts against the cap (where the old body.Length + size overflowed).
    /// </summary>
    public static TheoryData<string, string, int, string> ChunkSizeBypasses() => new()
    {
        { "a plus sign", "+10\r\n", 400, GatewayEventKinds.BadRequest },
        { "a minus sign", "-1\r\n", 400, GatewayEventKinds.BadRequest },
        { "a 0x prefix", "0x10\r\n", 400, GatewayEventKinds.BadRequest },
        { "a space inside", "1 0\r\n", 400, GatewayEventKinds.BadRequest },
        { "the smallest negative long", "8000000000000000\r\n", 400, GatewayEventKinds.BadRequest },
        { "spaces round a valid size", " a \r\n0123456789\r\n0\r\n\r\n", 401, GatewayEventKinds.Unauthorized },
        { "a chunk extension", "a;x=y\r\n0123456789\r\n0;x=y\r\n\r\n", 401, GatewayEventKinds.Unauthorized },
        { "upper-case hex", "A\r\n0123456789\r\n0\r\n\r\n", 401, GatewayEventKinds.Unauthorized },
        { "the largest long", "7fffffffffffffff\r\n", 413, GatewayEventKinds.BadRequest },
        { "the cap plus one", "4000001\r\n", 413, GatewayEventKinds.BadRequest },
        { "a huge second chunk after a first one", "a\r\n0123456789\r\n7ffffffffffffffa\r\n", 413, GatewayEventKinds.BadRequest },
        { "a second chunk one past the cap", "a\r\n0123456789\r\n3fffff7\r\n", 413, GatewayEventKinds.BadRequest },
    };

    [Theory]
    [MemberData(nameof(ChunkSizeBypasses))]
    public async Task AChunkSizeBypass_IsAnswered_Logged_AndGivesItsSlotBack(string why, string chunked, int status, string kind)
    {
        await using var f = await FixtureAsync();
        using var host = Host(f, perRun: 1);
        await using var gateway = Run(host, 13);
        string reply;
        await using (var s = await ProxyClient.ConnectAsync(gateway.Port))
        {
            await s.WriteAsync(Encoding.ASCII.GetBytes(
                "POST http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\nConnection: close\r\nTransfer-Encoding: chunked\r\n\r\n" + chunked), Ct);
            reply = await ReadToCloseAsync(s, TimeSpan.FromSeconds(10));
        }
        Assert.True(reply.StartsWith($"HTTP/1.1 {status}"), $"chunked body with {why}: got '{reply}'");
        Assert.Contains(f.Log.Read(13), e => e.Kind == kind && e.Status == status);
        await WaitForAsync(() => gateway.OpenConnections == 0 && host.Connections.Open == 0, $"the slot back after {why}");
        var (again, _, c) = await ProxyClient.RawAsync(gateway, "GET http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\n\r\n");
        using (c) Assert.StartsWith("HTTP/1.1 401", again);
    }
}
