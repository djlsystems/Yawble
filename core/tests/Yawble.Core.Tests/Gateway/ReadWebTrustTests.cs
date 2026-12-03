using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Read the web outside the request path: the CA (made once, kept in the credential store, the key never in a
/// run), the team setting (0081), the per-run trust the compiler gives only a team with it on, and the gateway factory
/// that decides it per team.
/// </summary>
public sealed class ReadWebTrustTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Ca_IsMadeOnce_KeptInTheStore_AndReadBackTheSame()
    {
        var store = new MemoryCredentialStore();
        var first = new ReadWebCa(store).CertificatePem();
        Assert.NotNull(store.Get(ReadWebCa.KeyName));
        Assert.NotNull(store.Get(ReadWebCa.CertName));
        Assert.Equal(first, new ReadWebCa(store).CertificatePem());
        Assert.Contains("BEGIN CERTIFICATE", first);
        Assert.DoesNotContain("PRIVATE", first);
        using var ca = new ReadWebCa(store).PublicCertificate();
        Assert.False(ca.HasPrivateKey);
        var basic = ca.Extensions.OfType<X509BasicConstraintsExtension>().Single();
        Assert.True(basic.CertificateAuthority);
        Assert.True(basic.HasPathLengthConstraint);
        Assert.Equal(0, basic.PathLengthConstraint);
    }

    [Fact]
    public void Ca_DamagedInTheStore_IsReplaced()
    {
        var store = new MemoryCredentialStore();
        store.Set(ReadWebCa.KeyName, "not base64!");
        store.Set(ReadWebCa.CertName, "AAAA");
        var pem = new ReadWebCa(store).CertificatePem();
        Assert.Contains("BEGIN CERTIFICATE", pem);
        Assert.NotEqual("not base64!", store.Get(ReadWebCa.KeyName));
    }

    [Fact]
    public void Leaf_ChainsToTheCa_NamesTheHost_AndIsCached()
    {
        var ca = new ReadWebCa(new MemoryCredentialStore());
        var leaf = ca.LeafFor("docs.example.com");
        Assert.True(leaf.HasPrivateKey);
        Assert.Same(leaf, ca.LeafFor("docs.example.com"));
        Assert.True(leaf.MatchesHostname("docs.example.com"));
        Assert.False(leaf.MatchesHostname("other.example.com"));
        Assert.True(TestCerts.Trusts(ca.PublicCertificate(), leaf, System.Net.Security.SslPolicyErrors.None));
        Assert.True(leaf.NotAfter - leaf.NotBefore <= ReadWebCa.LeafLifetime + TimeSpan.FromHours(2));
    }

    [Fact]
    public void Bundle_HasTheSystemRootsAndTheCa()
    {
        var ca = new ReadWebCa(new MemoryCredentialStore());
        using var root = TestCerts.Root("CN=Stand-in System Root");
        var bundle = ca.BundlePem([root, root]);
        Assert.Equal(2, bundle.Split("BEGIN CERTIFICATE").Length - 1);
        Assert.Contains(ReadWebCa.Pem(root), bundle);
        Assert.EndsWith(ca.CertificatePem(), bundle);
    }

    [Fact]
    public void Setting_IsOffByDefault_AndReadWritten()
    {
        using var db = new TempDb();
        long teamId;
        using (var c = Yawble.Core.Storage.Db.Open(db.ConnectionString))
            teamId = (long)c.Scalar("INSERT INTO teams (name, created_at) VALUES ('Alpha', 'now') RETURNING id;")!;
        var setting = new ReadWebSetting(db.ConnectionString);
        Assert.Equal(ReadWebTeamSetting.Off.On, setting.For("Alpha").On);
        Assert.Empty(setting.For("Alpha").Passthrough);
        Assert.False(setting.For("Nobody").On);
        Assert.True(setting.SetOn(teamId, true));
        Assert.True(setting.For("alpha").On);
        Assert.True(setting.SetPassthrough(teamId, ["Pinned.Example.com", "pinned.example.com", "api.example.org"]));
        Assert.Equal(["pinned.example.com", "api.example.org"], setting.ForTeam(teamId).Passthrough);
        foreach (var bad in new[] { "10.0.0.1", "localhost", "x.yawble.ai", "a.example.com.", "api.anthropic.com", "printer.local" })
            Assert.Throws<ArgumentException>(() => setting.SetPassthrough(teamId, [bad]));
        Assert.Equal(["pinned.example.com", "api.example.org"], setting.ForTeam(teamId).Passthrough);
        Assert.True(setting.SetOn(teamId, false));
        Assert.False(setting.For("Alpha").On);
    }

    [Fact]
    public void StoredPassthrough_WithABadName_IsDroppedOnRead() =>
        Assert.Equal(["ok.example.com"], ReadWebSetting.ParseHosts("""["ok.example.com","127.0.0.1","x.internal"]"""));

    private static (ReadWebTrust Trust, MemoryCredentialStore Store) Trust()
    {
        var store = new MemoryCredentialStore();
        var ca = new ReadWebCa(store);
        using var root = TestCerts.Root("CN=Stand-in System Root");
        return (new ReadWebTrust(ca.CertificatePem(), ca.BundlePem([root])), store);
    }

    private static Dictionary<string, string> Env(CompiledRun compiled) =>
        ((JsonArray)compiled.Request["process"]!["env"]!).Select(n => (string)n!).ToDictionary(s => s[..s.IndexOf('=')], s => s[(s.IndexOf('=') + 1)..]);

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void Compile_WithReadWeb_PointsEveryClientAtTheRunsOwnFiles(TargetOs os)
    {
        var (trust, _) = Trust();
        var run = PolicyFixtures.Run(os, CredentialMode.ClaudeSubscription);
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run with { ReadWeb = trust });
        var env = Env(compiled);
        var ca = SandboxRequestCompiler.ReadWebCaFile(run.Layout);
        var bundle = SandboxRequestCompiler.ReadWebBundleFile(run.Layout);
        Assert.Equal(bundle, env["SSL_CERT_FILE"]);
        Assert.Equal(bundle, env["REQUESTS_CA_BUNDLE"]);
        Assert.Equal(bundle, env["CURL_CA_BUNDLE"]);
        Assert.Equal(ca, env["NODE_EXTRA_CA_CERTS"]);
        Assert.Equal("2", env["GIT_CONFIG_COUNT"]);
        Assert.Equal("http.sslCAInfo", env["GIT_CONFIG_KEY_0"]);
        Assert.Equal(bundle, env["GIT_CONFIG_VALUE_0"]);
        Assert.Equal("http.schannelUseSSLCAInfo", env["GIT_CONFIG_KEY_1"]);
        Assert.Equal("true", env["GIT_CONFIG_VALUE_1"]);
        Assert.StartsWith(run.Layout.Workspace, ca);
        Assert.Contains(compiled.Seeds, s => s.Path == ca && s.Content == trust.CaPem);
        Assert.Contains(compiled.Seeds, s => s.Path == bundle && s.Content == trust.BundlePem);
    }

    [Fact]
    public void Compile_TheCaKeyIsInNoEnvArgOrSeed()
    {
        var (trust, store) = Trust();
        var keyBase64 = store.Get(ReadWebCa.KeyName)!;
        var keyPem = new string(PemEncoding.Write("PRIVATE KEY", Convert.FromBase64String(keyBase64)));
        var keyBody = keyPem.Split('\n')[1]; // a line of the PEM form
        var run = PolicyFixtures.Run(TargetOs.Windows, CredentialMode.ClaudeSubscription) with { ReadWeb = trust };
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run);
        var everything = compiled.RequestJson + string.Join("\n", compiled.Argv) + string.Join("\n", compiled.Seeds.Select(s => s.Path + "\n" + s.Content))
                         + compiled.LaunchJson().ToJsonString();
        Assert.DoesNotContain(keyBase64, everything);
        Assert.DoesNotContain(keyBody, everything);
        Assert.DoesNotContain("PRIVATE KEY", everything);
    }

    [Fact]
    public void Compile_WithoutReadWeb_IsUnchanged()
    {
        var run = PolicyFixtures.Run(TargetOs.Windows, CredentialMode.ClaudeSubscription);
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run);
        var env = Env(compiled);
        foreach (var name in new[] { "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE", "NODE_EXTRA_CA_CERTS", "GIT_CONFIG_COUNT" })
            Assert.False(env.ContainsKey(name), name);
        Assert.DoesNotContain(compiled.Seeds, s => s.Path.Contains("read-web", StringComparison.Ordinal));
    }

    [Fact]
    public void TeamEnv_CannotSetTheTrustVariables()
    {
        foreach (var name in new[] { "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE", "NODE_EXTRA_CA_CERTS", "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0" })
            Assert.True(Yawble.Core.Teams.TeamEnv.Reserved(name), name);
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription) with
        {
            TeamEnv = new Dictionary<string, string> { ["REQUESTS_CA_BUNDLE"] = "/tmp/evil.pem", ["CURL_CA_BUNDLE"] = "/tmp/evil.pem" },
        };
        var env = Env(SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run));
        Assert.False(env.ContainsKey("REQUESTS_CA_BUNDLE"));
        Assert.False(env.ContainsKey("CURL_CA_BUNDLE"));
    }

    private sealed class FakeSettings(params string[] on) : IReadWebSettings
    {
        public int Reads;

        public ReadWebTeamSetting For(string team)
        {
            Interlocked.Increment(ref Reads);
            return on.Contains(team, StringComparer.OrdinalIgnoreCase) ? new ReadWebTeamSetting(true, []) : ReadWebTeamSetting.Off;
        }
    }

    private static RunIdentity Identity(string team, long run) =>
        new($"rk-{run}", run, null, team, "m1", AgentCli.Claude, CredentialMode.ClaudeSubscription, [], TimeSpan.FromHours(1), null, new NoBus());

    [Fact]
    public async Task Factory_GivesTrustOnlyToATeamWithReadWebOn()
    {
        await using var f = await GatewayFixture.StartAsync();
        var store = new MemoryCredentialStore();
        f.Host.ReadWebCa = new ReadWebCa(store);
        using var root = TestCerts.Root("CN=Stand-in System Root");
        var settings = new FakeSettings("Alpha");
        var factory = new GatewayRunFactory(f.Host, settings, () => [root]);
        await using var alpha = await factory.StartAsync(Identity("Alpha", 601), new RunActivity(TimeProvider.System), Ct);
        await using var beta = await factory.StartAsync(Identity("Beta", 602), new RunActivity(TimeProvider.System), Ct);
        Assert.NotNull(alpha.ReadWeb);
        Assert.Contains("BEGIN CERTIFICATE", alpha.ReadWeb!.CaPem);
        Assert.Contains(ReadWebCa.Pem(root), alpha.ReadWeb.BundlePem);
        Assert.DoesNotContain("PRIVATE", alpha.ReadWeb.CaPem + alpha.ReadWeb.BundlePem);
        Assert.Null(beta.ReadWeb);
        Assert.Equal(2, settings.Reads);
    }

    [Fact]
    public async Task Factory_WithoutACa_OrWhenTheStoreFails_GivesNoTrust()
    {
        await using var f = await GatewayFixture.StartAsync();
        var settings = new FakeSettings("Alpha");
        var factory = new GatewayRunFactory(f.Host, settings, () => []);
        await using (var noCa = await factory.StartAsync(Identity("Alpha", 603), new RunActivity(TimeProvider.System), Ct))
            Assert.Null(noCa.ReadWeb);
        var failing = new MemoryCredentialStore { FailWrites = true };
        f.Host.ReadWebCa = new ReadWebCa(failing);
        var logged = new List<string>();
        var withLog = new GatewayRunFactory(f.Host, settings, () => [], logged.Add);
        await using (var failed = await withLog.StartAsync(Identity("Alpha", 604), new RunActivity(TimeProvider.System), Ct))
            Assert.Null(failed.ReadWeb);
        Assert.Contains(logged, l => l.Contains("off for this run"));
    }
}
