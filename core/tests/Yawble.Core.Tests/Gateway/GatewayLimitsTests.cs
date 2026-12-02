using System.Diagnostics;
using System.Text;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// The gateway's cap on open connections (per run and in total) and its timeout for a request's head, in memory
/// (no port bound), with small limits and short timeouts. Bypass inputs: idle connections filling the cap, a client
/// that sends nothing, one sending its head a byte at a time (each byte well inside the timeout), slots after a close
/// and after an exception in the gateway, one run at its cap while another run is still served, and a tunnel or a
/// slow body after the head, which must not be cut off.
/// </summary>
public sealed class GatewayLimitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A gateway host on the fixture's fakes with its own (small) limits.</summary>
    private static GatewayHost Host(GatewayFixture f, int perRun = 100, int total = 1000, TimeSpan? headTimeout = null, int connectPort = 443) =>
        new(new GatewayCredentials(f.Credentials, f.GrokHome, null, f.Clock), f.Log, f.Tokens, new GatewayHostOptions
        {
            Upstreams = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase) { [Vhosts.Model] = f.Upstream.BaseUri },
            ConnectPorts = new HashSet<int> { connectPort },
            AllowPrivateConnectTargets = true,
            Listener = () => new InMemoryGatewayListener(),
            UpstreamHandler = f.Upstream.Handler,
            ConnectDialer = f.Dialer,
            MaxConnectionsPerRun = perRun,
            MaxConnections = total,
            RequestHeadTimeout = headTimeout ?? TimeSpan.FromSeconds(30),
        });

    private static RunGateway Run(GatewayHost host, long runId, IReadOnlyList<string>? allowHosts = null, IBusEndpoint? bus = null) =>
        host.Start(new RunGatewaySpec(runId, $"Alpha/m{runId}", GatewayFixture.AllModelVhosts, allowHosts ?? [], TimeSpan.FromHours(1)) { RunKey = $"run-{runId}" },
            bus ?? new NoBus());

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) Assert.Fail($"timed out waiting for {what}");
            await Task.Delay(10, Ct);
        }
    }

    private static async Task<string> ReadLineAsync(Stream s)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await s.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') line.Append((char)one[0]);
        return line.ToString();
    }

    /// <summary>Reads until the gateway closes the connection; fails if it is still open after <paramref name="within"/>.</summary>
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

    private const string BusNoToken = "GET http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\n\r\n";

    [Fact]
    public async Task IdleConnectionsFillingTheRunsCap_TheNextIsRefused503AndClosed_AndTheRefusalsAreOneCountedRow()
    {
        await using var f = await GatewayFixture.StartAsync();
        using var host = Host(f, perRun: 2);
        await using var gateway = Run(host, 1);
        var idle = new[] { await ProxyClient.ConnectAsync(gateway.Port), await ProxyClient.ConnectAsync(gateway.Port) };
        await WaitForAsync(() => gateway.OpenConnections == 2, "two open connections");

        for (var i = 0; i < 3; i++)
        {
            await using var refused = await ProxyClient.ConnectAsync(gateway.Port);
            var reply = await ReadToCloseAsync(refused, TimeSpan.FromSeconds(5));
            Assert.StartsWith("HTTP/1.1 503", reply);
            Assert.Contains("Retry-After: 1", reply);
            Assert.Contains("too many open connections for this run", reply);
        }
        Assert.Equal(2, gateway.OpenConnections);
        Assert.Equal(2, host.Connections.Open);

        await WaitForAsync(() => f.Log.Read(1).Any(e => e.Kind == GatewayEventKinds.ConnectionLimit && e.Count == 3), "one counted connection-limit row");
        var row = Assert.Single(f.Log.Read(1), e => e.Kind == GatewayEventKinds.ConnectionLimit);
        Assert.Equal(503, row.Status);
        Assert.Contains("at most 2", row.Detail);
        foreach (var s in idle) await s.DisposeAsync();
    }

    [Fact]
    public async Task ASlotIsFreedWhenItsConnectionCloses_AndAfterAnExceptionInTheGateway()
    {
        await using var f = await GatewayFixture.StartAsync();
        using var host = Host(f, perRun: 1);
        await using var gateway = Run(host, 2);

        // Closed by the client.
        var first = await ProxyClient.ConnectAsync(gateway.Port);
        await WaitForAsync(() => gateway.OpenConnections == 1, "the first connection");
        await first.DisposeAsync();
        await WaitForAsync(() => gateway.OpenConnections == 0, "the closed connection's slot back");

        // Ended by the gateway after an answer (Connection: close).
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, BusNoToken.Replace("\r\n\r\n", "\r\nConnection: close\r\n\r\n"));
        using (client) Assert.StartsWith("HTTP/1.1 401", status);
        await WaitForAsync(() => gateway.OpenConnections == 0, "the answered connection's slot back");

        // Ended by an exception the gateway does not catch (a chunk size that is not hex).
        await using (var broken = await ProxyClient.ConnectAsync(gateway.Port))
        {
            await broken.WriteAsync(Encoding.ASCII.GetBytes(
                "POST http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\nTransfer-Encoding: chunked\r\n\r\nzz\r\n"), Ct);
            await ReadToCloseAsync(broken, TimeSpan.FromSeconds(5));
        }
        await WaitForAsync(() => gateway.OpenConnections == 0 && host.Connections.Open == 0, "the failed connection's slot back");

        // Still served: no slot leaked.
        var (again, _, c2) = await ProxyClient.RawAsync(gateway, BusNoToken);
        using (c2) Assert.StartsWith("HTTP/1.1 401", again);
    }

    [Fact]
    public async Task OneRunAtItsCap_AnotherRunIsStillServed_UntilTheTotalIsReached()
    {
        await using var f = await GatewayFixture.StartAsync();
        using var host = Host(f, perRun: 2, total: 3);
        await using var a = Run(host, 3);
        await using var b = Run(host, 4);
        var open = new List<Stream> { await ProxyClient.ConnectAsync(a.Port), await ProxyClient.ConnectAsync(a.Port) };
        await WaitForAsync(() => a.OpenConnections == 2, "run A at its cap");

        // A third connection of run A: its own cap.
        await using (var refused = await ProxyClient.ConnectAsync(a.Port))
            Assert.Contains("for this run", await ReadToCloseAsync(refused, TimeSpan.FromSeconds(5)));

        // Run B is still served while A sits at its cap: the per-run cap is below the total.
        var (status, served, client) = await ProxyClient.RawAsync(b, BusNoToken);
        Assert.StartsWith("HTTP/1.1 401", status);
        open.Add(served);
        await WaitForAsync(() => host.Connections.Open == 3, "the total reached");

        // Now the total is reached: B, under its own cap, is refused for the total.
        await using (var refused = await ProxyClient.ConnectAsync(b.Port))
            Assert.Contains("across all runs", await ReadToCloseAsync(refused, TimeSpan.FromSeconds(5)));
        await WaitForAsync(() => f.Log.Read(4).Any(e => e.Kind == GatewayEventKinds.ConnectionLimit && e.Detail!.Contains("at most 3")), "B's total refusal logged");

        // Freeing one of A's lets B in again.
        await open[0].DisposeAsync();
        await WaitForAsync(() => host.Connections.Open == 2, "a slot back");
        var (again, _, c2) = await ProxyClient.RawAsync(b, BusNoToken);
        using (c2) Assert.StartsWith("HTTP/1.1 401", again);
        foreach (var s in open) await s.DisposeAsync();
        client.Dispose();
    }

    [Fact]
    public async Task AConnectionThatSendsNothing_IsClosedAtTheHeadTimeout_AndGivesItsSlotBack()
    {
        await using var f = await GatewayFixture.StartAsync();
        using var host = Host(f, perRun: 1, headTimeout: TimeSpan.FromMilliseconds(300));
        await using var gateway = Run(host, 5);
        await using var silent = await ProxyClient.ConnectAsync(gateway.Port);
        Assert.Equal("", await ReadToCloseAsync(silent, TimeSpan.FromSeconds(5))); // closed, nothing said
        await WaitForAsync(() => gateway.OpenConnections == 0, "the silent connection's slot back");
        Assert.DoesNotContain(f.Log.Read(5), e => e.Kind == GatewayEventKinds.BadRequest); // an idle close is not an error
    }

    [Fact]
    public async Task AHeadSentAByteAtATime_EachWellInsideTheTimeout_IsStillCutOffAtTheTimeoutForTheWholeHead()
    {
        await using var f = await GatewayFixture.StartAsync();
        using var host = Host(f, headTimeout: TimeSpan.FromMilliseconds(500));
        await using var gateway = Run(host, 6);
        await using var slow = await ProxyClient.ConnectAsync(gateway.Port);
        var clock = Stopwatch.StartNew();
        using var stopSending = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sender = Task.Run(async () =>
        {
            var head = Encoding.ASCII.GetBytes("GET http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\nX-Pad: " + new string('a', 500));
            try
            {
                foreach (var b in head)
                {
                    await slow.WriteAsync(new[] { b }, stopSending.Token);
                    await slow.FlushAsync(stopSending.Token);
                    await Task.Delay(50, stopSending.Token);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }, Ct);
        var reply = await ReadToCloseAsync(slow, TimeSpan.FromSeconds(5));
        var elapsed = clock.Elapsed;
        await stopSending.CancelAsync();
        await sender;
        Assert.StartsWith("HTTP/1.1 408", reply);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"the head took {elapsed} before it was cut off");
        Assert.Contains(f.Log.Read(6), e => e.Kind == GatewayEventKinds.BadRequest && e.Status == 408);
        await WaitForAsync(() => gateway.OpenConnections == 0, "the slow connection's slot back");
    }

    [Fact]
    public async Task TheNextHeadOnAKeptAliveConnection_IsTimedToo()
    {
        await using var f = await GatewayFixture.StartAsync();
        using var host = Host(f, headTimeout: TimeSpan.FromMilliseconds(300));
        await using var gateway = Run(host, 7);
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, BusNoToken);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 401", status);
            var rest = await ReadToCloseAsync(stream, TimeSpan.FromSeconds(5)); // the response's rest, then the close
            Assert.Contains("Connection: keep-alive", rest);
        }
        await WaitForAsync(() => gateway.OpenConnections == 0, "the kept-alive connection's slot back");
    }

    [Fact]
    public async Task ATunnelOpenLongerThanTheHeadTimeout_IsNotCutOff()
    {
        await using var f = await GatewayFixture.StartAsync();
        const int port = 8443;
        f.Dialer!.Serve(port, async s =>
        {
            var buf = new byte[64];
            int n;
            while ((n = await s.ReadAsync(buf)) > 0) await s.WriteAsync(buf.AsMemory(0, n));
        });
        using var host = Host(f, headTimeout: TimeSpan.FromMilliseconds(200), connectPort: port);
        await using var gateway = Run(host, 8, allowHosts: ["localhost"]);
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, $"CONNECT localhost:{port} HTTP/1.1\r\nHost: localhost:{port}\r\n\r\n");
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            while (await ReadLineAsync(stream) != "") { }
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(300, Ct); // longer than the head timeout each time
                await stream.WriteAsync("ping"u8.ToArray(), Ct);
                var buf = new byte[4];
                await stream.ReadExactlyAsync(buf, Ct);
                Assert.Equal("ping", Encoding.ASCII.GetString(buf));
            }
            Assert.Equal(1, gateway.OpenConnections);
        }
    }

    [Fact]
    public async Task ASlowBodyAfterTheHead_IsNotCutOff()
    {
        await using var f = await GatewayFixture.StartAsync();
        using var host = Host(f, headTimeout: TimeSpan.FromMilliseconds(200));
        var bus = new EchoBus();
        await using var gateway = Run(host, 9, bus: bus);
        await using var s = await ProxyClient.ConnectAsync(gateway.Port);
        var body = "{\"jsonrpc\":\"2.0\"}"u8.ToArray();
        await s.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST http://bus.yawble.internal/mcp HTTP/1.1\r\nHost: bus.yawble.internal\r\nAuthorization: Bearer {gateway.Token.Value}\r\n" +
            $"Content-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), Ct);
        foreach (var part in body.Chunk(6))
        {
            await Task.Delay(150, Ct); // 450 ms in all: more than the head timeout
            await s.WriteAsync(part, Ct);
        }
        var reply = await ReadToCloseAsync(s, TimeSpan.FromSeconds(5));
        Assert.StartsWith("HTTP/1.1 200", reply);
        Assert.Equal(Encoding.UTF8.GetString(body), bus.Seen);
    }

    private sealed class EchoBus : IBusEndpoint
    {
        public string? Seen { get; private set; }

        public Task<BusReply> HandleAsync(byte[] body, CancellationToken ct)
        {
            Seen = Encoding.UTF8.GetString(body);
            return Task.FromResult(new BusReply(200, "{\"ok\":true}"));
        }
    }
}
