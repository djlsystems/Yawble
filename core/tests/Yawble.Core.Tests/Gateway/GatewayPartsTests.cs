using System.Diagnostics;
using System.Net;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Transcripts;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>The smaller parts: allowlist matching, yawble-grok-auth, the Grok home reader and the transcript store.</summary>
public class GatewayPartsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void AllowHosts_MatchExactOrWildcardSubdomains_AndTheVendorFloorAlwaysWins()
    {
        string[] allow = ["registry.npmjs.org", "*.pypi.org", "api.anthropic.com", "*.grok.com"];
        Assert.True(Vhosts.HostAllowed("registry.npmjs.org", allow));
        Assert.True(Vhosts.HostAllowed("REGISTRY.npmjs.org", allow));
        Assert.True(Vhosts.HostAllowed("files.pypi.org", allow));
        Assert.False(Vhosts.HostAllowed("pypi.org", allow)); // the wildcard is subdomains only
        Assert.False(Vhosts.HostAllowed("evilpypi.org", allow));
        Assert.False(Vhosts.HostAllowed("registry.npmjs.org.evil.com", allow));
        Assert.False(Vhosts.HostAllowed("api.anthropic.com", allow)); // floor
        Assert.False(Vhosts.HostAllowed("cli-chat-proxy.grok.com", allow)); // floor beats *.grok.com
        Assert.False(Vhosts.HostAllowed("eu.api.x.ai", allow));
    }

    // A domain allow ("*.digicert.com") matches every subdomain, never the apex, never a lookalike.
    [Theory]
    [InlineData("crl3.digicert.com", true)]
    [InlineData("ocsp.digicert.com", true)]
    [InlineData("a.b.c.digicert.com", true)] // any depth
    [InlineData("CRL4.DigiCert.COM", true)] // host names compare case-insensitively
    [InlineData("digicert.com", false)] // the apex is not included; list it separately
    [InlineData("evil-digicert.com", false)] // a lookalike: no dot before the domain
    [InlineData("evildigicert.com", false)]
    [InlineData("crl3.evil-digicert.com", false)]
    [InlineData("digicert.com.evil.com", false)]
    [InlineData("crl3.digicert.com.evil.com", false)]
    [InlineData("digicert.co", false)]
    [InlineData(".digicert.com", false)] // an empty label is no subdomain
    [InlineData("crl3.digicert.com.", false)] // compared as sent: a trailing dot is another name
    [InlineData("crl3.digicert.org", false)]
    [InlineData("", false)]
    public void ADomainAllow_MatchesSubdomainsOnly_NotTheApex_NorALookalike(string host, bool allowed) =>
        Assert.Equal(allowed, Vhosts.HostAllowed(host, ["*.digicert.com"]));

    [Fact]
    public void ADomainAllow_WithTheApexListedToo_MatchesBoth_AndTheVendorFloorStillWins()
    {
        Assert.True(Vhosts.HostAllowed("digicert.com", ["*.digicert.com", "digicert.com"]));
        Assert.True(Vhosts.HostAllowed("www.bbc.co.uk", ["*.bbc.co.uk"]));
        Assert.False(Vhosts.HostAllowed("bbc.co.uk", ["*.bbc.co.uk"]));
        Assert.False(Vhosts.HostAllowed("www.notbbc.co.uk", ["*.bbc.co.uk"]));
        // Whatever a list holds, a vendor's API or sign-in host is never reached by CONNECT.
        Assert.False(Vhosts.HostAllowed("console.anthropic.com", ["*.anthropic.com"]));
        Assert.False(Vhosts.HostAllowed("auth.x.ai", ["*.x.ai"]));
        // An exact entry never matches a subdomain.
        Assert.False(Vhosts.HostAllowed("crl3.digicert.com", ["digicert.com"]));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("104.16.1.1", false)]
    [InlineData("2606:4700::1", false)]
    public void PrivateAddresses_AreRecognised(string address, bool isPrivate) =>
        Assert.Equal(isPrivate, RunGateway.IsPrivate(IPAddress.Parse(address)));

    [Trait("Speed", "Slow")]
    [Fact]
    public async Task SandboxGrokAuth_PrintsTheRunTokenOnly_AndFailsWithoutOne()
    {
        var psi = Binaries.GrokAuth();
        psi.Environment["YAWBLE_RUN_TOKEN"] = "yawrt_placeholder-for-test";
        psi.Environment["GROK_AUTH_EXPIRED"] = "1"; // a refresh run behaves the same: no network, same placeholder
        using (var p = Process.Start(psi)!)
        {
            p.StandardInput.Close();
            var stdout = await p.StandardOutput.ReadToEndAsync(Ct);
            await p.WaitForExitAsync(Ct);
            Assert.Equal(0, p.ExitCode);
            Assert.Equal("yawrt_placeholder-for-test\n", stdout);
        }
        var bare = Binaries.GrokAuth();
        using (var p = Process.Start(bare)!)
        {
            p.StandardInput.Close();
            var stdout = await p.StandardOutput.ReadToEndAsync(Ct);
            await p.WaitForExitAsync(Ct);
            Assert.Equal(1, p.ExitCode);
            Assert.Equal("", stdout);
        }
    }

    [Trait("Speed", "Slow")]
    [Fact]
    public async Task SandboxGrokAuth_JsonForm_IsTheSameOnEveryCall_AndAnExpiredAskWithNothingHeldFailsAtOnce()
    {
        const string expected = "{\"access_token\":\"yawrt_placeholder-for-test\",\"expires_in\":3600,\"issuer\":\"https://auth.x.ai\"}\n";
        foreach (var expired in new string?[] { null, "1" })
        {
            var psi = Binaries.GrokAuth();
            psi.Environment["YAWBLE_RUN_TOKEN"] = "yawrt_placeholder-for-test";
            psi.Environment[Yawble.Core.Sandboxing.AgentPresets.GrokAuthJsonVariable] = "1";
            if (expired is not null) psi.Environment["GROK_AUTH_EXPIRED"] = expired;
            using var p = Process.Start(psi)!;
            p.StandardInput.Close();
            var stdout = await p.StandardOutput.ReadToEndAsync(Ct);
            await p.WaitForExitAsync(Ct);
            Assert.Equal(0, p.ExitCode);
            Assert.Equal(expected, stdout);
            using var doc = System.Text.Json.JsonDocument.Parse(stdout);
            Assert.Equal("https://auth.x.ai", doc.RootElement.GetProperty("issuer").GetString());
        }

        var none = Binaries.GrokAuth();
        none.Environment.Remove("YAWBLE_RUN_TOKEN");
        none.Environment[Yawble.Core.Sandboxing.AgentPresets.GrokAuthJsonVariable] = "1";
        none.Environment["GROK_AUTH_EXPIRED"] = "1";
        var started = Stopwatch.StartNew();
        using (var p = Process.Start(none)!)
        {
            // stdin stays open: it must not wait for input.
            var stdout = await p.StandardOutput.ReadToEndAsync(Ct);
            await p.WaitForExitAsync(Ct);
            Assert.Equal(1, p.ExitCode);
            Assert.Equal("", stdout);
            p.StandardInput.Close();
        }
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(20), $"took {started.Elapsed}");
    }

    [Fact]
    public void GrokHome_ReadsTheObservedShapes_AndNothingElse()
    {
        using var db = new TempDb();
        var home = GrokHome.InDataDir(db.Dir).EnsureCreated();
        Assert.Null(home.ReadSession());
        Assert.False(home.SignedIn);

        // Observed shape (G5/G6, external provider): {"<issuer>::<uuid>": {"key": …, "auth_mode": "external", "expires_at": …}}.
        File.WriteAllText(home.AuthFile, """{"https://auth.x.ai::abc":{"key":"FAKE-k","auth_mode":"external","create_time":1,"expires_at":4102444800}}""");
        var s = home.ReadSession()!;
        Assert.Equal("FAKE-k", s.AccessToken);
        Assert.Equal("external", s.AuthMode);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(4102444800), s.ExpiresAt);
        Assert.DoesNotContain("FAKE-k", s.ToString());

        // Two entries: the one that expires last wins. Milliseconds and ISO strings are read too.
        File.WriteAllText(home.AuthFile, """{"a":{"access_token":"FAKE-old","expires_at":1700000000000},"b":{"access_token":"FAKE-new","expires_at":"2099-01-01T00:00:00Z"}}""");
        Assert.Equal("FAKE-new", home.ReadSession()!.AccessToken);

        // Grok CLI 2.x (unified account) keeps Cursor's session beside the xAI one, expiring much later: never sent.
        File.WriteAllText(home.AuthFile, """{"cursor::session":{"key":"FAKE-cursor","auth_mode":"oidc","refresh_token":"FAKE-cr","expires_at":"2099-01-01T00:00:00Z"},"https://auth.x.ai::abc":{"key":"FAKE-xai","auth_mode":"oidc","refresh_token":"FAKE-xr","expires_at":"2098-01-01T00:00:00Z"}}""");
        Assert.Equal("FAKE-xai", home.ReadSession()!.AccessToken);
        // Cursor's session alone is no Grok sign-in.
        var cursorOnly = """{"cursor::session":{"key":"FAKE-cursor","refresh_token":"FAKE-cr","expires_at":"2099-01-01T00:00:00Z"}}""";
        File.WriteAllText(home.AuthFile, cursorOnly);
        Assert.Null(home.ReadSession());
        Assert.Equal(GrokAuthState.NoToken, GrokHome.Inspect(cursorOnly, DateTimeOffset.UnixEpoch));

        File.WriteAllText(home.AuthFile, "{ not json");
        Assert.Null(home.ReadSession());
    }

    [Fact]
    public async Task Transcripts_AreAppendedToAnOwnerOnlyFile_AndIndexed()
    {
        using var db = new TempDb();
        var clock = new FakeClock(new DateTimeOffset(2026, 11, 6, 9, 0, 0, TimeSpan.Zero));
        var store = new TranscriptStore(Path.Combine(db.Dir, "data"), db.ConnectionString, clock);
        await using (var w = store.Open(42, "Alpha", "Ada"))
        {
            await w.WriteAsync("{\"type\":\"system\"}\n", Ct);
            await w.WriteAsync("\u001b[32mgreen\u001b[0m\n"u8.ToArray(), Ct); // PTY bytes pass through unchanged
            Assert.Null(store.Find(42)!.EndedAt);
            clock.Advance(TimeSpan.FromMinutes(3));
        }
        var info = store.Find(42)!;
        Assert.Equal("Alpha/Ada", info.Member);
        Assert.Equal(clock.Now, info.EndedAt);
        var bytes = store.Read(42)!;
        Assert.Equal(info.Bytes, bytes.Length);
        Assert.Equal("{\"type\":\"system\"}\n\u001b[32mgreen\u001b[0m\n", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.EndsWith(Path.Combine("transcripts", "Alpha", "Ada", "run-42.log"), info.Path);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal("600", Credentials.CredentialServiceTests.Stat(info.Path));
            Assert.Equal("700", Credentials.CredentialServiceTests.Stat(Path.GetDirectoryName(info.Path)!));
        }
        Assert.Null(store.Read(43));
    }

    [Fact]
    public async Task Transcripts_OfAKeyedTeamAreNamedByTheRunIdentifier_AndOldNamesStillResolve()
    {
        using var db = new TempDb();
        var store = new TranscriptStore(Path.Combine(db.Dir, "data"), db.ConnectionString);
        // Written before the team had a key: the number name, indexed by its stored path.
        await using (var w = store.Open(7, "Alpha", "Ada")) await w.WriteAsync("old\n", Ct);
        using (var c = Yawble.Core.Storage.Db.OpenLog(db.ConnectionString))
            c.Exec("INSERT INTO teams (name, created_at, key) VALUES ('Alpha', 'then', 'ENG') ON CONFLICT(name) DO UPDATE SET key = 'ENG';");
        await using (var w = store.Open(8, "Alpha", "Ada")) await w.WriteAsync("new\n", Ct);

        Assert.EndsWith(Path.Combine("Alpha", "Ada", "run-7.log"), store.Find(7)!.Path);
        Assert.EndsWith(Path.Combine("Alpha", "Ada", "ENG-R8.log"), store.Find(8)!.Path);
        Assert.Equal("old\n", System.Text.Encoding.UTF8.GetString(store.Read(7)!));
        Assert.Equal("new\n", System.Text.Encoding.UTF8.GetString(store.Read(8)!));
    }
}
