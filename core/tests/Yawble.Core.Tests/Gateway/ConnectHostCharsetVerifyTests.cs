using System.Net;
using System.Text;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Bypass inputs against the CONNECT host charset beyond CursorFloorVerifyTests: other control, separator and
/// non-ASCII characters are refused as a malformed authority; charset-legal odd names (an empty label, a leading or
/// trailing '-', an overlong label or name) never reach a floor host's address; plain names and IP literals tunnel.
/// </summary>
public class ConnectHostCharsetVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] FloorHosts = ["cursor.com", "api.anthropic.com", "api.x.ai", "api2.cursor.sh"];

    private static readonly string[] Allow =
    [
        "*.example.org", "*.cursor.com", "*.cursor.sh", "cursor.com", "api2.cursor.sh", "127.0.0.1", "::1",
        "0:0:0:0:0:0:0:1",
    ];

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true);
        foreach (var host in FloorHosts) f.Dialer!.AddName(host, IPAddress.Loopback);
        foreach (var host in new[] { "ok.example.org", "1a.example.org", "a-b.example.org", "xn--caf-dma.example.org" })
            f.Dialer!.AddName(host, IPAddress.Loopback);
        f.Dialer!.Serve(443, async s =>
        {
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            await s.WriteAsync(buf.AsMemory(0, n));
        });
        return f;
    }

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

    // Every one of these reaches SplitAuthority (no space, CR or LF) and must be refused there.
    public static TheoryData<string> Malformed() =>
    [
        ":443", "[]:443", "cursor.com\v.example.org:443", "cursor.com\f.example.org:443", "cursor.com\x7f.example.org:443",
        "cursor.com\x1b.example.org:443", "cursor.com_.example.org:443", "cursor.com/.example.org:443",
        "cursor.com\\.example.org:443", "cursor.com@x.example.org:443", "x@cursor.com:443", "cursor.com;.example.org:443",
        "cursor.com,.example.org:443", "cursor.com%2e.example.org:443", "cursor%2ecom:443", "cursor.com#.example.org:443",
        "cursor.com?.example.org:443", "cursor.com*.example.org:443", "cursor.com\".example.org:443",
        "cursor.com'.example.org:443", "cursor.com\u0085.example.org:443", "cursor.com .example.org:443",
        "cursor․com:443", "cursor．com.example.org:443", "cırsor.com:443", "cursor.сom:443",
        "cursor.com​.example.org:443", "cursor.com﻿.example.org:443", "[::ffff:cursor.com]:443",
        "[fe80::1%eth0]:443", "[fe80::1%25eth0]:443", "[::1]x:443", "[::1]]:443", "[[::1]]:443", "[::1:443",
        "::1]:443","[::1\t]:443", "[1.2.3.4]:443", "[v1.fe]:443", "[::1/128]:443",
    ];

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task AnOddCharacterOrBracketForm_IsAMalformedAuthority_NothingResolvedNorDialed(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(21, allowHosts: Allow);

        var status = await SendConnectAsync(gateway, target);

        Assert.StartsWith("HTTP/1.1 4", status);
        Assert.Empty(f.Dialer!.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        var log = f.Log.Read(21);
        Assert.DoesNotContain(log, e => e.Kind == GatewayEventKinds.ConnectAllowed);
        // A target with a second ':' outside brackets (::1]:443) is split at the first; any refusal before the
        // allowlist is enough, as long as it is a 403 and nothing was looked up.
        Assert.StartsWith("HTTP/1.1 403", status);
    }

    private static readonly string Label64 = new('a', 64);
    private static readonly string Name300 = string.Join('.', Enumerable.Repeat(new string('b', 60), 5)) + ".example.org";

    // Charset-legal odd names under an allowed domain: they may be refused, or looked up as the very name sent, but no
    // floor host is ever looked up or dialed.
    public static TheoryData<string> OddButLegal() =>
    [
        "cursor.com..example.org:443", ".cursor.com.example.org:443", "cursor.com.-.example.org:443",
        "-cursor.com.example.org:443", "cursor.com-.example.org:443", "cursor.com.example.org-:443",
        $"{Label64}.example.org:443", $"cursor.com.{Label64}.example.org:443", $"{Name300}:443",
        "api.anthropic.com..example.org:443", "api.x.ai.-.example.org:443", "..example.org:443", "-.example.org:443",
        ".example.org:443", "example.org..:443", "cursor.com.:443", "cursor..com:443", ".cursor.com:443",
        "-cursor.com:443", "cursor.com-:443", "cursor-.com:443", "api2.cursor.sh-:443", "2130706433:443",
        "0x7f.1:443", "127.1:443", "0177.0.0.1:443",
    ];

    [Theory]
    [MemberData(nameof(OddButLegal))]
    public async Task ACharsetLegalOddName_NeverReachesAFloorHost(string target)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(22, allowHosts: Allow);

        var status = await SendConnectAsync(gateway, target);
        TestContext.Current.SendDiagnosticMessage($"{target}: {status}; resolved [{string.Join(",", f.Dialer!.Resolved)}]");

        var host = target[..target.LastIndexOf(':')];
        foreach (var name in f.Dialer!.Resolved)
        {
            Assert.DoesNotContain(name.TrimEnd('.'), FloorHosts, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(host.TrimEnd('.'), name.TrimEnd('.'), ignoreCase: true);
        }
        Assert.Empty(f.Dialer.Dialed);
        Assert.False(status.StartsWith("HTTP/1.1 2", StringComparison.Ordinal), status);
    }

    // What the real resolver does with the charset-legal odd forms (logged; a loopback answer for a name that is not
    // localhost would mean the resolver rewrites it).
    [Theory]
    [InlineData("localhost..example.org")]
    [InlineData(".localhost")]
    [InlineData("-localhost")]
    [InlineData("localhost-")]
    [InlineData("localhost.-")]
    [InlineData("localhost.example.invalid")]
    public async Task TheSystemResolver_WithACharsetLegalOddName(string name)
    {
        IPAddress[]? got = null;
        Exception? error = null;
        try { got = await SocketConnectDialer.Instance.ResolveAsync(name, Ct); }
        catch (Exception e) { error = e; }
        TestContext.Current.SendDiagnosticMessage(
            $"resolve {name}: {(got is null ? "error " + error?.GetType().Name + ": " + error?.Message : string.Join(",", got.Select(a => a.ToString())))}");
    }

    [Theory]
    [InlineData("ok.example.org:443", "ok.example.org")]
    [InlineData("OK.Example.Org:443", null)]
    [InlineData("1a.example.org:443", "1a.example.org")]
    [InlineData("a-b.example.org:443", "a-b.example.org")]
    [InlineData("xn--caf-dma.example.org:443", "xn--caf-dma.example.org")]
    [InlineData("127.0.0.1:443", "")]
    [InlineData("[::1]:443", "")]
    [InlineData("[0:0:0:0:0:0:0:1]:443", "")]
    public async Task APlainNameOrIpLiteral_StillTunnels(string target, string? resolved)
    {
        await using var f = await FixtureAsync();
        f.Dialer!.AddName("OK.Example.Org", IPAddress.Loopback);
        await using var gateway = f.StartRun(23, allowHosts: Allow);

        var status = await SendConnectAsync(gateway, target);

        Assert.StartsWith("HTTP/1.1 200", status);
        if (resolved == "") Assert.Empty(f.Dialer.Resolved);
        else if (resolved is not null) Assert.Equal([resolved], f.Dialer.Resolved.ToArray());
        Assert.Single(f.Dialer.Dialed);
    }
}
