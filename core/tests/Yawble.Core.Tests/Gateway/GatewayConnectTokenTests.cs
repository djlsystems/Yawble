using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// CONNECT asks for the run token: Proxy-Authorization Basic (any user, the token as password, what a client makes of
/// the proxy URL's user and password) or Bearer. Without it the gateway answers 407 with a Basic challenge, logs the
/// refusal once per run and target (repeats counted on that row), and neither dials, resolves nor asks the person.
/// In memory: the fake dialer's "localhost" is 127.0.0.1 and its server on the port is an echo. Local fakes only.
/// </summary>
public class GatewayConnectTokenTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Port = 8443;

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true, connectPorts: new HashSet<int> { Port });
        f.Dialer!.Serve(Port, async s =>
        {
            var buf = new byte[64];
            var n = await s.ReadAsync(buf);
            await s.WriteAsync(buf.AsMemory(0, n));
        });
        return f;
    }

    private static string Basic(string userAndPassword) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(userAndPassword));

    private static string Connect(string? proxyAuthorization, string headerName = "Proxy-Authorization") =>
        $"CONNECT localhost:{Port} HTTP/1.1\r\nHost: localhost:{Port}\r\n"
        + (proxyAuthorization is null ? "" : $"{headerName}: {proxyAuthorization}\r\n") + "\r\n";

    /// <summary>The status line and the response headers (lower-cased names) of a CONNECT sent as is.</summary>
    private static async Task<(string Status, Dictionary<string, string> Headers, Stream Stream, IDisposable Client)> SendAsync(RunGateway gateway, string request)
    {
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, request, runToken: false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string line;
        while ((line = await ReadLineAsync(stream)) != "")
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return (status, headers, stream, client);
    }

    private static async Task<string> ReadLineAsync(Stream s)
    {
        var sb = new StringBuilder();
        var one = new byte[1];
        while (await s.ReadAsync(one) == 1 && one[0] != '\n') if (one[0] != '\r') sb.Append((char)one[0]);
        return sb.ToString();
    }

    private static async Task AssertTunnelAsync(RunGateway gateway, string request)
    {
        var (status, _, stream, client) = await SendAsync(gateway, request);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            await stream.WriteAsync("ping"u8.ToArray(), Ct);
            var buf = new byte[4];
            await stream.ReadExactlyAsync(buf, Ct);
            Assert.Equal("ping", Encoding.ASCII.GetString(buf));
        }
    }

    private static async Task AssertRefusedAsync(RunGateway gateway, string request)
    {
        var (status, headers, _, client) = await SendAsync(gateway, request);
        client.Dispose();
        Assert.StartsWith("HTTP/1.1 407", status);
        Assert.Equal("Basic realm=\"yawble\"", headers["Proxy-Authenticate"]);
        Assert.Equal("close", headers["Connection"]);
    }

    [Fact]
    public async Task AConnectWithoutTheToken_Is407WithABasicChallenge_LoggedAsAGuardrail_NothingDialedOrAsked()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(1, allowHosts: ["localhost", "example.com"]);

        await AssertRefusedAsync(gateway, Connect(null));
        // A host off the allowlist without the token: still 407, so the allowlist is not probed and no ask is made.
        var (status, _, _, client) = await SendAsync(gateway, $"CONNECT nowhere.example:443 HTTP/1.1\r\nHost: nowhere.example:443\r\n\r\n");
        client.Dispose();
        Assert.StartsWith("HTTP/1.1 407", status);

        Assert.Empty(f.Dialer!.Dialed);
        Assert.Empty(f.Dialer.Resolved);
        var log = f.Log.Read(1);
        Assert.DoesNotContain(log, e => e.Kind is GatewayEventKinds.ConnectAllowed or GatewayEventKinds.ConnectDenied);
        var refused = log.Where(e => e.Kind == GatewayEventKinds.Unauthorized).ToList();
        Assert.Equal(2, refused.Count);
        Assert.All(refused, e =>
        {
            Assert.True(e.Guardrail);
            Assert.Equal("CONNECT", e.Method);
            Assert.Equal(407, e.Status);
            Assert.Equal("Missing run token (Proxy-Authorization <redacted>)", e.Detail);
        });
        Assert.Contains(refused, e => e.Target == $"localhost:{Port}");
        // A refusal without the token is not an allowlist miss: the run's verdict counts no denied host for it.
        Assert.Equal(0, Core.Launch.GatewayVerdicts.From(log).DeniedConnects);
    }

    [Fact]
    public async Task TheRightToken_OpensTheTunnel_AsBasicAnyUserOrBearer_InAnyCase()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(2, allowHosts: ["localhost"]);
        var token = gateway.Token.Value;

        await AssertTunnelAsync(gateway, Connect(Basic("yawble:" + token)));
        await AssertTunnelAsync(gateway, Connect(Basic("anyone-at-all:" + token)));
        await AssertTunnelAsync(gateway, Connect("Bearer " + token));
        // Header names and the scheme are case-insensitive (RFC 9110); the token is not.
        await AssertTunnelAsync(gateway, Connect("basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("yawble:" + token)), "proxy-authorization"));
        await AssertTunnelAsync(gateway, Connect("BEARER " + token, "PROXY-AUTHORIZATION"));
        // The token straight from the proxy URL a sandbox is given, decoded as a client decodes it.
        await AssertTunnelAsync(gateway, $"CONNECT localhost:{Port} HTTP/1.1\r\nHost: localhost:{Port}\r\n{ProxyClient.ProxyAuthorizationLine(gateway.ProxyUrl)}\r\n");

        var log = f.Log.Read(2);
        Assert.Equal(6, log.Count(e => e.Kind == GatewayEventKinds.ConnectAllowed && e.Target == $"localhost:{Port}"));
        Assert.DoesNotContain(log, e => e.Kind == GatewayEventKinds.Unauthorized);
    }

    public static TheoryData<string, string> BypassInputs() => new()
    {
        { "wrong token", Basic("yawble:" + RunTokenRegistry.Prefix + new string('A', 43)) },
        { "empty password", Basic("yawble:") },
        { "the token as the user, no password", "TOKEN-AS-USER" },
        { "no colon at all", "TOKEN-NO-COLON" },
        { "Basic with bad base64", "Basic !!!not-base64!!!" },
        { "Basic with nothing after it", "Basic" },
        { "Bearer with nothing after it", "Bearer " },
        { "the token with no scheme", "RAW-TOKEN" },
        { "another scheme", "DIGEST-TOKEN" },
        { "the token URL-encoded (a client decodes the URL before Basic)", "ENCODED-TOKEN" },
        { "the token with a character more", "TOKEN-PLUS" },
        { "the token's prefix only", Basic("yawble:" + RunTokenRegistry.Prefix) },
    };

    [Theory]
    [MemberData(nameof(BypassInputs))]
    public async Task EveryBypassInput_IsRefused407(string why, string proxyAuthorization)
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(3, allowHosts: ["localhost"]);
        var token = gateway.Token.Value;
        var value = proxyAuthorization switch
        {
            "TOKEN-AS-USER" => Basic(token + ":"),
            "TOKEN-NO-COLON" => Basic(token),
            "RAW-TOKEN" => token,
            "DIGEST-TOKEN" => "Digest " + token,
            // Every character escaped, as %XX: what the gateway receives only if a client failed to decode the URL.
            "ENCODED-TOKEN" => Basic("yawble:" + string.Concat(token.Select(c => $"%{(int)c:X2}"))),
            "TOKEN-PLUS" => Basic("yawble:" + token + "x"),
            _ => proxyAuthorization,
        };

        await AssertRefusedAsync(gateway, Connect(value));

        Assert.Empty(f.Dialer!.Dialed);
        var refused = Assert.Single(f.Log.Read(3), e => e.Kind == GatewayEventKinds.Unauthorized);
        Assert.Equal(407, refused.Status);
        Assert.DoesNotContain(token, refused.Detail!);
        Assert.False(f.Log.Read(3).Any(e => e.Kind == GatewayEventKinds.ConnectAllowed), why);
    }

    [Fact]
    public async Task AnotherRunsToken_AStoppedRunsToken_AndAnExpiredToken_AreRefused()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(4, allowHosts: ["localhost"], lifetime: TimeSpan.FromMinutes(10));
        await using var other = f.StartRun(5, allowHosts: ["localhost"]);
        var stopped = f.StartRun(6, allowHosts: ["localhost"]);
        var stoppedToken = stopped.Token.Value;
        await stopped.DisposeAsync(); // the run ended: its token is revoked

        await AssertRefusedAsync(gateway, Connect(Basic("yawble:" + other.Token.Value)));
        await AssertRefusedAsync(gateway, Connect("Bearer " + other.Token.Value));
        await AssertRefusedAsync(gateway, Connect(Basic("yawble:" + stoppedToken)));
        // The other run's own CONNECT with its own token still works: the token binds to its run, not to the gateway host.
        await AssertTunnelAsync(other, Connect(Basic("yawble:" + other.Token.Value)));

        // A run's own token once revoked (the run stopped while a connection was still open), and once expired.
        f.Tokens.Revoke(4);
        await AssertRefusedAsync(gateway, Connect(Basic("yawble:" + gateway.Token.Value)));
        await using var revoked = f.StartRun(12, allowHosts: ["localhost"]);
        f.Tokens.Revoke(12);
        await AssertRefusedAsync(revoked, Connect(Basic("yawble:" + revoked.Token.Value)));
        await using var expiring = f.StartRun(7, allowHosts: ["localhost"], lifetime: TimeSpan.FromMinutes(1));
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await AssertRefusedAsync(expiring, Connect(Basic("yawble:" + expiring.Token.Value)));

        // Run 4's four refusals of the same CONNECT are one row (its first reason), counted.
        var row = Assert.Single(f.Log.Read(4), e => e.Kind == GatewayEventKinds.Unauthorized);
        Assert.Equal("Wrong run token (Proxy-Authorization <redacted>)", row.Detail);
        Assert.Equal(4, row.Count);
        Assert.Contains(f.Log.Read(12), e => e.Kind == GatewayEventKinds.Unauthorized && e.Detail == "Revoked run token (Proxy-Authorization <redacted>)");
        Assert.Contains(f.Log.Read(7), e => e.Kind == GatewayEventKinds.Unauthorized && e.Detail == "Expired run token (Proxy-Authorization <redacted>)");
        Assert.Empty(f.Dialer!.Dialed.Where(d => d.Port == Port).Skip(1)); // only the other run's own tunnel was dialed
    }

    [Fact]
    public async Task ARepeatedRefusal_IsOneRowCounted_ApartFromTheAllowlistRefusalOfTheSameTarget()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(8, allowHosts: []);
        for (var i = 0; i < 4; i++) await AssertRefusedAsync(gateway, Connect(null));
        await AssertRefusedAsync(gateway, Connect(Basic("yawble:wrong")));
        // The same target with the token: an allowlist refusal (403), its own row.
        for (var i = 0; i < 2; i++)
        {
            var (status, _, client) = await ProxyClient.RawAsync(gateway, Connect(null));
            client.Dispose();
            Assert.StartsWith("HTTP/1.1 403", status);
        }

        var log = f.Log.Read(8);
        var unauthorized = Assert.Single(log, e => e.Kind == GatewayEventKinds.Unauthorized);
        Assert.Equal(5, unauthorized.Count);
        Assert.Equal($"localhost:{Port}", unauthorized.Target);
        var denied = Assert.Single(log, e => e.Kind == GatewayEventKinds.ConnectDenied);
        Assert.Equal(2, denied.Count);
        Assert.Equal(2, Core.Launch.GatewayVerdicts.From(log).DeniedConnects);
    }

    [Fact]
    public async Task NoTokenIsLoggedOrShown()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(9, allowHosts: ["localhost"]);
        var token = gateway.Token.Value;
        await AssertRefusedAsync(gateway, Connect(Basic("yawble:" + token + "x")));
        await AssertRefusedAsync(gateway, Connect("Bearer " + token[..^1]));
        await AssertTunnelAsync(gateway, Connect(Basic("yawble:" + token)));
        var (_, _, stream, client) = await SendAsync(gateway, Connect(Basic("yawble:" + token[..^2])));
        using (client)
        {
            var body = await new StreamReader(stream).ReadToEndAsync(Ct);
            Assert.Contains("needs the run token", body);
            Assert.DoesNotContain(token[..^2], body);
        }

        Assert.All(f.Log.Read(9), e =>
        {
            Assert.DoesNotContain(token[..20], e.Detail ?? "");
            Assert.DoesNotContain(token[..20], e.Target ?? "");
        });
        Assert.Equal($"http://<redacted>@127.0.0.1:{gateway.Port}", RunGateway.WithoutCredentials(gateway.ProxyUrl.ToString()));
        Assert.Equal("http://127.0.0.1:1", RunGateway.WithoutCredentials("http://127.0.0.1:1"));
        Assert.Equal("<redacted>", RunGateway.WithoutCredentials("not a url:" + token + "@x"));
    }

    [Fact]
    public void TheProxyUrl_CarriesTheTokenAsItsPassword_WhichAClientReadsBackUnchanged()
    {
        var token = new RunTokenRegistry().Issue(1, TimeSpan.FromMinutes(1)).Value;
        var url = new Uri(RunGateway.ProxyUrlFor(41001, token));
        Assert.Equal(("http", "127.0.0.1", 41001), (url.Scheme, url.Host, url.Port));
        Assert.Equal($"{RunGateway.ProxyUser}:{token}", Uri.UnescapeDataString(url.UserInfo));
        // A token is URL-safe as issued: nothing is escaped, so a client that does not decode still sends it right.
        Assert.Equal($"http://yawble:{token}@127.0.0.1:41001", RunGateway.ProxyUrlFor(41001, token));
        // Anything else would be escaped, never passed raw into the authority.
        Assert.Equal("http://yawble:a%40b%3Ac@127.0.0.1:1", RunGateway.ProxyUrlFor(1, "a@b:c"));
    }

    [Fact]
    public async Task DotNetsHttpClient_AnswersTheChallengeFromTheProxyUrl_AndWithoutItGets407()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.StartRun(10, allowHosts: ["localhost"]);

        // .NET sends the proxy's credentials after the 407 Basic challenge (as NuGet and dotnet do from HTTPS_PROXY).
        // The echo server speaks no TLS, so the request itself fails; the tunnel opening is what is checked.
        using (var withToken = ProxyClient.ForUrl(gateway.ProxyUrl))
            await Assert.ThrowsAnyAsync<Exception>(() => withToken.GetAsync($"https://localhost:{Port}/", Ct));
        Assert.Contains(f.Log.Read(10), e => e.Kind == GatewayEventKinds.ConnectAllowed && e.Target == $"localhost:{Port}");

        using (var without = ProxyClient.ForUrl(new Uri($"http://127.0.0.1:{gateway.Port}")))
        {
            var e = await Assert.ThrowsAsync<HttpRequestException>(() => without.GetAsync($"https://localhost:{Port}/", Ct));
            Assert.Equal(System.Net.HttpStatusCode.ProxyAuthenticationRequired, e.StatusCode);
        }
        Assert.Single(f.Log.Read(10), e => e.Kind == GatewayEventKinds.ConnectAllowed);
    }

    [Fact]
    public async Task AGatewayWhoseSandboxCannotCarryTheToken_TakesAConnectOnItsPortAlone()
    {
        await using var f = await FixtureAsync();
        await using var gateway = f.Host.Start(new RunGatewaySpec(11, "Alpha/m11", new HashSet<string>(), ["localhost"], TimeSpan.FromHours(1))
            { ConnectNeedsToken = false }, new NoBus());
        await AssertTunnelAsync(gateway, Connect(null));
        // The allowlist still holds.
        var (status, _, client) = await ProxyClient.RawAsync(gateway, "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n", runToken: false);
        client.Dispose();
        Assert.StartsWith("HTTP/1.1 403", status);
    }

    // ------------------------------------------------------------------ what the sandbox is given

    [Theory]
    [InlineData(TargetOs.Windows, true)]
    [InlineData(TargetOs.MacOS, true)]
    [InlineData(TargetOs.Linux, false)]
    public void TheCompiledRequestsProxy_CarriesTheTokenWhereTheSandboxTakesIt(TargetOs os, bool carries)
    {
        Assert.Equal(carries, SandboxRequestCompiler.ProxyCarriesToken(os));
        var run = PolicyFixtures.Run(os, CredentialMode.ClaudeSubscription);
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run);
        var proxy = compiled.Request["runtimeConfig"]!["networkProxy"]!.GetValue<string>();
        Assert.Equal(carries ? $"http://yawble:{PolicyFixtures.Token}@127.0.0.1:{PolicyFixtures.Port}" : $"http://127.0.0.1:{PolicyFixtures.Port}", proxy);
        // The sandbox itself sets the proxy variables from networkProxy: the request never sets them in process.env.
        var env = compiled.Request["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        string[] proxyVariables = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "FTP_PROXY"];
        Assert.DoesNotContain(env, v => proxyVariables.Contains(v.Split('=')[0], StringComparer.OrdinalIgnoreCase));

        // The invariant check holds the compiler to exactly that form.
        var wrong = (JsonObject)compiled.Request.DeepClone();
        wrong["runtimeConfig"]!["networkProxy"] = carries ? $"http://127.0.0.1:{PolicyFixtures.Port}" : $"http://yawble:{PolicyFixtures.Token}@127.0.0.1:{PolicyFixtures.Port}";
        Assert.DoesNotContain(SandboxRequestInvariants.CheckRequest((JsonObject)compiled.Request.DeepClone(), run), p => p.Contains("networkProxy"));
        var problems = SandboxRequestInvariants.CheckRequest(wrong, run);
        Assert.Contains(problems, p => p.Contains("networkProxy"));
    }
}
