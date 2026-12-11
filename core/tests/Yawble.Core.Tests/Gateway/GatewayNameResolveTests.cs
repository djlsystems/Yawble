using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Yawble.Core.Gateway;
using Yawble.Core.Integrations;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// An allowed host whose name does not resolve is answered 502 Bad Gateway with the reason in X-Yawble-Gateway, logged as
/// upstream-error and never as a refusal, with no network ask; a host off the allowlist is still the 403 and its ask. All on
/// the in-memory gateway: names resolve from a table (no DNS), no socket.
/// </summary>
public class GatewayNameResolveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    private sealed class RecordingRefusals : IHostRefusals
    {
        public ConcurrentQueue<string> Hosts { get; } = new();

        public HostAskOutcome Refused(string member, string host, string method, string? path)
        {
            Hosts.Enqueue(host);
            return HostAskOutcome.Asked;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required GatewayFixture F { get; init; }
        public required RunGateway Gateway { get; init; }
        public required RecordingRefusals Refusals { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Gateway.DisposeAsync();
            await F.DisposeAsync();
        }
    }

    private static async Task<Rig> StartAsync(long run, params string[] allow)
    {
        var f = await GatewayFixture.StartAsync();
        var refusals = new RecordingRefusals();
        f.Host.Refusals = refusals;
        return new Rig { F = f, Gateway = f.StartRun(run, allowHosts: allow), Refusals = refusals };
    }

    /// <summary>A raw request's status line and the rest of the response (head and body).</summary>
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
                timer.CancelAfter(TimeSpan.FromSeconds(5));
                int n;
                try
                {
                    n = await stream.ReadAsync(buffer, timer.Token);
                }
                catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
                {
                    break;
                }
                if (n == 0) break;
                bytes.AddRange(buffer.AsSpan(0, n).ToArray());
            }
            return (status, Encoding.UTF8.GetString(bytes.ToArray()));
        }
    }

    /// <summary>The JSON error's message in a response read by <see cref="SendAsync"/> (its head, a blank line, then the body).</summary>
    private static string Message(string rest)
    {
        var body = rest[(rest.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
        return System.Text.Json.Nodes.JsonNode.Parse(body)!["error"]!["message"]!.GetValue<string>();
    }

    private static string Connect(string host) => $"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n";

    private static void AssertNameDidNotResolve(Rig rig, long run, string host, string status, string rest, string code)
    {
        Assert.Equal("HTTP/1.1 502 Bad Gateway", status);
        Assert.Contains($"X-Yawble-Gateway: name did not resolve: {host}\r\n", rest);
        Assert.Contains($"CONNECT {host}:443 failed: name did not resolve: {host}. The host is allowed; its name does not exist in DNS (yet) " +
                        "or could not be looked up. This is not a refusal: do not ask for the host again.", rest);
        Assert.DoesNotContain(RunGateway.NotOnAllowlist, rest);
        Assert.Empty(rig.Refusals.Hosts);
        var events = rig.F.Log.Read(run);
        Assert.DoesNotContain(events, e => e.Kind is GatewayEventKinds.ConnectDenied or GatewayEventKinds.HostDenied);
        Assert.DoesNotContain(events, e => e.Guardrail);
        var row = Assert.Single(events, e => e.Kind == GatewayEventKinds.UpstreamError);
        Assert.Equal(502, row.Status);
        Assert.Equal("name did not resolve: " + code, row.Detail);
        Assert.Empty(rig.F.Dialer!.Dialed);
    }

    [Fact]
    public async Task AnAllowedHost_WhoseNameDoesNotExist_Is502_WithTheReason_NoRefusalAndNoAsk()
    {
        await using var rig = await StartAsync(1, "pkgs.example.com");
        var (status, rest) = await SendAsync(rig.Gateway, Connect("pkgs.example.com"));
        AssertNameDidNotResolve(rig, 1, "pkgs.example.com", status, rest, nameof(System.Net.Sockets.SocketError.HostNotFound));
        Assert.Contains("pkgs.example.com", rig.F.Dialer!.Resolved);
    }

    [Fact]
    public async Task AnAllowedHost_ResolvingToNoAddress_IsTheSame502()
    {
        await using var rig = await StartAsync(2, "pkgs.example.com");
        rig.F.Dialer!.AddName("pkgs.example.com");
        var (status, rest) = await SendAsync(rig.Gateway, Connect("pkgs.example.com"));
        AssertNameDidNotResolve(rig, 2, "pkgs.example.com", status, rest, nameof(System.Net.Sockets.SocketError.NoData));
    }

    [Fact]
    public async Task AnAllowedWildcardHost_WhoseNameDoesNotExist_Is502()
    {
        await using var rig = await StartAsync(3, "*.example.com");
        var (status, rest) = await SendAsync(rig.Gateway, Connect("new.example.com"));
        AssertNameDidNotResolve(rig, 3, "new.example.com", status, rest, nameof(System.Net.Sockets.SocketError.HostNotFound));
    }

    [Fact]
    public async Task AHostNotOnTheAllowlist_IsStillThe403_AndItsAsk_AndNeverLookedUp()
    {
        await using var rig = await StartAsync(4, "pkgs.example.com");
        var (status, rest) = await SendAsync(rig.Gateway, Connect("other.example.com"));
        Assert.Equal("HTTP/1.1 403 Forbidden", status);
        Assert.Contains(RunGateway.NotOnAllowlist, Message(rest));
        Assert.DoesNotContain("X-Yawble-Gateway", rest);
        Assert.Equal("other.example.com", Assert.Single(rig.Refusals.Hosts));
        Assert.DoesNotContain("other.example.com", rig.F.Dialer!.Resolved);
        var events = rig.F.Log.Read(4);
        var row = Assert.Single(events, e => e.Kind == GatewayEventKinds.ConnectDenied);
        Assert.Equal(403, row.Status);
        Assert.Equal(RunGateway.NotOnAllowlist, row.Detail);
        Assert.DoesNotContain(events, e => e.Kind == GatewayEventKinds.UpstreamError);
    }

    [Fact]
    public async Task AnAllowedHost_ThatDoesNotAnswer_Is502_CouldNotConnect_WithTheHeader()
    {
        await using var rig = await StartAsync(5, "pkgs.example.com");
        rig.F.Dialer!.AddName("pkgs.example.com", Public); // no server on 443: the connection is refused
        var (status, rest) = await SendAsync(rig.Gateway, Connect("pkgs.example.com"));
        Assert.Equal("HTTP/1.1 502 Bad Gateway", status);
        Assert.Contains("X-Yawble-Gateway: could not connect: pkgs.example.com:443\r\n", rest);
        Assert.Contains("could not connect. The host is allowed but did not answer.", rest);
        Assert.Empty(rig.Refusals.Hosts);
        var events = rig.F.Log.Read(5);
        Assert.DoesNotContain(events, e => e.Kind == GatewayEventKinds.ConnectDenied);
        Assert.Equal(502, Assert.Single(events, e => e.Kind == GatewayEventKinds.UpstreamError).Status);
    }

    [Fact]
    public async Task APrivateAddress_IsStillRefused403()
    {
        await using var rig = await StartAsync(6, "pkgs.example.com");
        rig.F.Dialer!.AddName("pkgs.example.com", IPAddress.Parse("10.0.0.7"));
        var (status, rest) = await SendAsync(rig.Gateway, Connect("pkgs.example.com"));
        Assert.Equal("HTTP/1.1 403 Forbidden", status);
        Assert.DoesNotContain("X-Yawble-Gateway", rest);
        Assert.Contains(rig.F.Log.Read(6), e => e.Kind == GatewayEventKinds.ConnectDenied);
    }

    [Fact]
    public async Task ACertificateCheckHost_WhoseNameDoesNotResolve_Is502_WithTheHeader()
    {
        await using var rig = await StartAsync(7);
        var (status, rest) = await SendAsync(rig.Gateway, "GET http://ocsp.digicert.com/x HTTP/1.1\r\nHost: ocsp.digicert.com\r\n\r\n");
        Assert.Equal("HTTP/1.1 502 Bad Gateway", status);
        Assert.Contains("X-Yawble-Gateway: name did not resolve: ocsp.digicert.com\r\n", rest);
        Assert.Empty(rig.Refusals.Hosts);
        Assert.DoesNotContain(rig.F.Log.Read(7), e => e.Guardrail);
    }

    [Fact]
    public async Task ReadTheWeb_AHostWhoseNameDoesNotResolve_Is502_NoRefusalAndNoAsk()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var gateway = f.Run(8, ReadWebFixture.On);
        var (status, stream, client) = await ReadWebFixture.ConnectAsync(gateway, "nowhere.example.org");
        using (client)
        {
            var rest = await ReadWebFixture.ReadToCloseAsync(stream);
            Assert.Equal("HTTP/1.1 502 Bad Gateway", status);
            Assert.Contains("X-Yawble-Gateway: name did not resolve: nowhere.example.org\r\n", rest);
            Assert.Contains("This is not a refusal", rest);
        }
        Assert.Empty(f.Refusals.Calls);
        var events = f.Base.Log.Read(8);
        Assert.DoesNotContain(events, e => e.Kind is GatewayEventKinds.ConnectDenied or GatewayEventKinds.ReadWebDenied);
        Assert.Equal("name did not resolve: HostNotFound", Assert.Single(events, e => e.Kind == GatewayEventKinds.UpstreamError).Detail);
    }

    [Fact]
    public void RequestHost_ForAnAllowedHost_SaysA502NameDidNotResolveIsNotARefusal()
    {
        var one = NetworkAskService.AllowedNextRunText("api.nuget.org");
        Assert.Contains("api.nuget.org is already allowed for you", one);
        Assert.Contains("403 \"host not on this agent's allowlist\" for api.nuget.org, hand back blocked on api.nuget.org", one);
        Assert.Contains("A 502 \"name did not resolve\" means api.nuget.org IS allowed and its name does not exist in DNS: do not ask for it again; report it to the Manager.", one);

        var line = NetworkAskService.AllowedNextRunLine("api.nuget.org");
        Assert.StartsWith("api.nuget.org: already allowed for you", line);
        Assert.Contains("502 \"name did not resolve\" means it IS allowed", line);
    }
}
