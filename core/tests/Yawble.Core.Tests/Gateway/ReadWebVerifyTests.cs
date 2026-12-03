using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// Read the web, checked beyond ReadWebTests, ReadWebTrustTests and TeamReadWebSettingTests:
/// (a) a host task's Connection counts toward the turn-on warning;
/// (b) the CA private key never reaches a run's env, args or run folder (the whole launcher, the real gateway factory);
/// (c) another team's run gets no CA variables or files, and its CONNECT stays as without Read the web, beside a run
///     of a team that has it on, on the same gateway host;
/// (d) with Read the web off nothing of it reaches a run, the CA is never made, and an earlier run's CA files go.
/// Fakes only: in-memory gateway and sites, a memory credential store, a scripted sandbox backend.
/// </summary>
public sealed class ReadWebVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] TrustVariables =
    [
        "SSL_CERT_FILE", "REQUESTS_CA_BUNDLE", "CURL_CA_BUNDLE", "NODE_EXTRA_CA_CERTS",
        "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0", "GIT_CONFIG_KEY_1", "GIT_CONFIG_VALUE_1",
    ];

    // ---------- (a) a host task's Connection and the turn-on warning ----------

    private sealed class BusRig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public HostTaskStore Tasks { get; private set; } = null!;
        public long Alpha { get; private set; }
        public long Beta { get; private set; }

        public static async Task<BusRig> StartAsync()
        {
            var rig = new BusRig();
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString), new ScriptedRunner(),
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            await rig.Engine.AddMemberAsync("Beta", "Bo", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            var teams = await rig.Engine.TeamsAsync(Ct);
            rig.Alpha = teams.Single(t => t.Name == "Alpha").Id;
            rig.Beta = teams.Single(t => t.Name == "Beta").Id;
            rig.Tasks = new HostTaskStore(rig.Db.ConnectionString, TimeProvider.System);
            return rig;
        }

        public long Connection(string name)
        {
            using var c = new SqliteConnection(Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ($n, $k, 'secret', '[]', '2026-01-01', '2026-01-01');
                SELECT id FROM connections WHERE name = $n;
                """;
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$k", Guid.NewGuid().ToString());
            return (long)cmd.ExecuteScalar()!;
        }

        /// <summary>A host task of the team as the store saves one (the person's definition), its variables from these Connections.</summary>
        public HostTask Task(long teamId, string name, params (string Env, long ConnectionId, string ConnectionName)[] bindings) =>
            Tasks.Save(teamId, HostTaskDef.Make(name, "pwsh", ["-File", "deploy.ps1"],
                envFromConnections: bindings.Select(b => new EnvBinding(b.Env, b.ConnectionId.ToString(CultureInfo.InvariantCulture), "token", b.ConnectionName))), "pat");

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task A_HostTasksConnection_CountsTowardTheTurnOnWarning_AndNeedsTheConfirmation()
    {
        await using var rig = await BusRig.StartAsync();
        var deploy = rig.Connection("Deploy key");
        rig.Task(rig.Alpha, "deploy", ("DEPLOY_TOKEN", deploy, "Deploy key"));

        var risks = (await rig.Engine.TeamReadWebAsync("Alpha", null, false, Ct)).Risks;
        Assert.True(risks.Any);
        Assert.Equal(["Deploy key"], risks.Connections);
        Assert.False(risks.Repository);
        Assert.Empty(risks.Variables);

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.TeamReadWebAsync("Alpha", true, false, Ct));
        Assert.Equal("confirm_needed", refused.Code);
        Assert.Equal(BusEngine.ReadWebConfirmNeeded, refused.Message);
        Assert.False((await rig.Engine.TeamReadWebAsync("Alpha", null, false, Ct)).On);
        Assert.False(new ReadWebSetting(rig.Db.ConnectionString).For("Alpha").On);

        Assert.True((await rig.Engine.TeamReadWebAsync("Alpha", true, true, Ct)).On);
        Assert.True(new ReadWebSetting(rig.Db.ConnectionString).For("Alpha").On);
    }

    [Fact]
    public async Task A_AnotherTeamsHostTaskConnection_DoesNotCount_AndBothOfTwoTasksAreNamedOnce()
    {
        await using var rig = await BusRig.StartAsync();
        var deploy = rig.Connection("Deploy key");
        var release = rig.Connection("Release token");
        rig.Task(rig.Beta, "deploy", ("DEPLOY_TOKEN", deploy, "Deploy key"));
        // Alpha has none: it turns on with no confirmation, Beta's task notwithstanding.
        Assert.False((await rig.Engine.TeamReadWebAsync("Alpha", null, false, Ct)).Risks.Any);
        Assert.True((await rig.Engine.TeamReadWebAsync("Alpha", true, false, Ct)).On);

        // Beta: two tasks and two variables from one Connection, a second Connection: each name once, sorted.
        rig.Task(rig.Beta, "deploy", ("DEPLOY_TOKEN", deploy, "Deploy key"), ("RELEASE", release, "Release token"));
        rig.Task(rig.Beta, "publish", ("TOKEN_A", deploy, "Deploy key"), ("TOKEN_B", deploy, "Deploy key"));
        var risks = (await rig.Engine.TeamReadWebAsync("Beta", null, false, Ct)).Risks;
        Assert.Equal(["Deploy key", "Release token"], risks.Connections);
        Assert.Equal("confirm_needed", (await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.TeamReadWebAsync("Beta", true, false, Ct))).Code);
    }

    [Fact]
    public async Task A_AHostTaskWithNoConnection_OrOneWhoseConnectionIsGone_DoesNotCount()
    {
        await using var rig = await BusRig.StartAsync();
        rig.Task(rig.Alpha, "build");
        rig.Task(rig.Alpha, "orphan", ("GONE", 987_654, "Removed one"));
        var state = await rig.Engine.TeamReadWebAsync("Alpha", null, false, Ct);
        Assert.False(state.Risks.Any);
        Assert.True((await rig.Engine.TeamReadWebAsync("Alpha", true, false, Ct)).On);
    }

    [Fact]
    public async Task A_TurningOffNeverNeedsTheConfirmation_EvenWithAHostTasksConnection()
    {
        await using var rig = await BusRig.StartAsync();
        Assert.True((await rig.Engine.TeamReadWebAsync("Alpha", true, false, Ct)).On); // nothing yet
        var deploy = rig.Connection("Deploy key");
        rig.Task(rig.Alpha, "deploy", ("DEPLOY_TOKEN", deploy, "Deploy key"));
        Assert.True((await rig.Engine.TeamReadWebAsync("Alpha", null, false, Ct)).Risks.Any);
        Assert.False((await rig.Engine.TeamReadWebAsync("Alpha", false, false, Ct)).On);
    }

    // ---------- (b), (c), (d): the whole launcher on the real gateway factory ----------

    /// <summary>The settings as the app reads them (ReadWebSetting on the database), counting reads.</summary>
    private sealed class CountingSettings(IReadWebSettings inner) : IReadWebSettings
    {
        public int Reads;

        public ReadWebTeamSetting For(string team)
        {
            Interlocked.Increment(ref Reads);
            return inner.For(team);
        }
    }

    private sealed class LaunchRig : IAsyncDisposable
    {
        public required GatewayFixture Gateway { get; init; }
        public required LaunchKit Kit { get; init; }
        public required MemoryCredentialStore Store { get; init; }
        public required CountingSettings Settings { get; init; }
        public X509Certificate2 Root { get; } = TestCerts.Root("CN=Stand-in System Root");

        /// <summary>What a run of a member saw while it ran: env, the whole request, and the CA files the env names.</summary>
        public Dictionary<string, (Dictionary<string, string> Env, string Request, Dictionary<string, string> Files)> Seen { get; } = new();

        public static async Task<LaunchRig> StartAsync()
        {
            var f = await GatewayFixture.StartAsync();
            var store = new MemoryCredentialStore();
            f.Host.ReadWebCa = new ReadWebCa(store);
            var settings = new CountingSettings(new ReadWebSetting(f.Db.ConnectionString));
            X509Certificate2? root = null;
            var factory = new GatewayRunFactory(f.Host, settings, () => [root!]);
            var kit = await LaunchKit.StartAsync(db: f.Db, gateways: factory);
            await kit.Bus.CreateTeamAsync("beta");
            await kit.Bus.AddMemberAsync("beta", "dev3", "claude");
            var rig = new LaunchRig { Gateway = f, Kit = kit, Store = store, Settings = settings };
            root = rig.Root;
            kit.Backend.Script = (req, p) =>
            {
                var json = req.ToJsonString();
                foreach (var member in new[] { "dev1", "dev3" })
                {
                    if (!LaunchKit.IsFor(json, member)) continue;
                    var env = LaunchKit.Env(req);
                    var files = new Dictionary<string, string>();
                    foreach (var name in new[] { "SSL_CERT_FILE", "NODE_EXTRA_CA_CERTS" })
                        if (env.TryGetValue(name, out var path) && File.Exists(path)) files[path] = File.ReadAllText(path);
                    // Everything in the run's home (the workspace), as the run would find it.
                    var home = env["HOME"];
                    foreach (var file in Directory.EnumerateFiles(home, "*", SearchOption.AllDirectories))
                        files.TryAdd(file, SafeRead(file));
                    lock (rig.Seen) rig.Seen[member] = (env, json, files);
                }
                p.Exit(0);
                return Task.CompletedTask;
            };
            return rig;
        }

        public async Task RunAsync(string team, string member)
        {
            lock (Seen) Seen.Remove(member);
            var before = Messages(team, member);
            await Kit.Bus.PersonTellAsync(team, member, "read the docs", ct: Ct);
            await Wait.UntilAsync(() => Messages(team, member) > before, $"{team}/{member}'s run to end");
            Assert.True(Seen.ContainsKey(member), $"{member}'s sandbox was started");
        }

        private int Messages(string team, string member) =>
            Kit.Messages().Count(m => m.Source == team + "/" + member && m.Type is MessageTypes.Completed or MessageTypes.Failed);

        public async ValueTask DisposeAsync()
        {
            await Kit.DisposeAsync();
            await Gateway.DisposeAsync();
            Root.Dispose();
        }
    }

    private static string SafeRead(string file)
    {
        try
        {
            return Encoding.Latin1.GetString(File.ReadAllBytes(file));
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>Every file under <paramref name="root"/>, read as bytes (Latin-1 keeps every byte), path and content.</summary>
    private static string AllFiles(string root) =>
        string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(f => f + "\n" + SafeRead(f)));

    /// <summary>The CA key as the store holds it, as DER, as PEM and as each PEM body line.</summary>
    private static (string Base64, byte[] Der, string[] PemLines) Key(MemoryCredentialStore store)
    {
        var b64 = store.Get(ReadWebCa.KeyName);
        Assert.False(string.IsNullOrEmpty(b64), "the CA was made, so its key is in the store");
        var der = Convert.FromBase64String(b64!);
        var pem = new string(PemEncoding.Write("PRIVATE KEY", der));
        return (b64!, der, pem.Split('\n').Where(l => l.Length > 0 && !l.StartsWith("-----", StringComparison.Ordinal)).ToArray());
    }

    private static void AssertNoKey(string text, (string Base64, byte[] Der, string[] PemLines) key, string where)
    {
        Assert.False(text.Contains(key.Base64, StringComparison.Ordinal), $"the CA key (base64) is in {where}");
        foreach (var line in key.PemLines)
            Assert.False(text.Contains(line, StringComparison.Ordinal), $"a line of the CA key's PEM is in {where}");
        Assert.False(text.Contains(Encoding.Latin1.GetString(key.Der), StringComparison.Ordinal), $"the CA key's DER bytes are in {where}");
        Assert.False(text.Contains(Convert.ToHexString(key.Der), StringComparison.OrdinalIgnoreCase), $"the CA key in hex is in {where}");
        Assert.False(text.Contains("PRIVATE KEY", StringComparison.Ordinal), $"a PEM private key is in {where}");
    }

    [Fact]
    public async Task B_TheCaKey_IsInNoRunsEnvArgsRequestOrRunFolder_ThroughTheWholeLauncher()
    {
        await using var rig = await LaunchRig.StartAsync();
        await rig.Kit.Bus.TeamReadWebAsync("alpha", true, true, Ct);
        await rig.RunAsync("alpha", "dev1");
        var (env, request, files) = rig.Seen["dev1"];

        // Not vacuous: the run was given the trust, its files are there and hold the public CA certificate.
        var caFile = env["NODE_EXTRA_CA_CERTS"];
        Assert.True(files.ContainsKey(caFile), "the CA file was in the run's home while it ran");
        Assert.Contains("BEGIN CERTIFICATE", files[caFile]);
        Assert.Contains(ReadWebCa.Pem(rig.Root), files[env["SSL_CERT_FILE"]]);

        var key = Key(rig.Store);
        AssertNoKey(request, key, "the compiled request (env, args, mounts)");
        AssertNoKey(string.Join("\n", env.Select(kv => kv.Key + "=" + kv.Value)), key, "the run's env");
        AssertNoKey(string.Join("\n", (JsonNode.Parse(request)!["process"]!["args"]?.AsArray() ?? []).Select(a => a!.ToString())), key, "the run's args");
        AssertNoKey(string.Join("\n", files.Select(kv => kv.Key + "\n" + kv.Value)), key, "the run's home while it ran");
        // After the run: everything the launcher left on this "computer" (home, app data, run folders, requests).
        AssertNoKey(AllFiles(rig.Kit.Root), key, "the machine folder after the run");
        AssertNoKey(string.Join("\n", rig.Kit.Backend.Requests.Select(r => r.Json)), key, "any request the backend was given");
    }

    [Fact]
    public async Task C_AnotherTeamsRun_GetsNoCaVariablesOrFiles_WhileTheTeamWithItOnDoes()
    {
        await using var rig = await LaunchRig.StartAsync();
        await rig.Kit.Bus.TeamReadWebAsync("alpha", true, true, Ct);
        await rig.RunAsync("alpha", "dev1");
        await rig.RunAsync("beta", "dev3");
        var (alphaEnv, _, _) = rig.Seen["dev1"];
        var (betaEnv, betaRequest, betaFiles) = rig.Seen["dev3"];
        foreach (var name in TrustVariables)
        {
            Assert.True(alphaEnv.ContainsKey(name), $"alpha's run has {name}");
            Assert.False(betaEnv.ContainsKey(name), $"beta's run has {name}");
        }
        Assert.DoesNotContain("read-web", betaRequest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(betaFiles.Keys, p => p.Contains("read-web", StringComparison.OrdinalIgnoreCase));
        var caPem = new ReadWebCa(rig.Store).CertificatePem();
        var caBody = caPem.Split('\n')[1];
        Assert.DoesNotContain(betaFiles.Values, v => v.Contains(caBody, StringComparison.Ordinal));
        Assert.DoesNotContain(caBody, betaRequest);
        // Beta's own files on disk after the run: none of the CA.
        var betaHome = betaEnv["HOME"];
        Assert.DoesNotContain(Directory.EnumerateFiles(betaHome, "*", SearchOption.AllDirectories), p => p.Contains("read-web", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>CONNECT host:443 on a run's gateway as a CLI sends it (the run's token in Proxy-Authorization).</summary>
    private static async Task<(string Status, Stream Stream)> ConnectAsync(IRunGateway gateway, string host)
    {
        var proxy = new Uri(RunGateway.ProxyUrlFor(gateway.Port, gateway.RunToken));
        var stream = await ProxyClient.ConnectAsync(gateway.Port);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {host}:443 HTTP/1.1\r\n{ProxyClient.ProxyAuthorizationLine(proxy)}Host: {host}:443\r\n\r\n"), Ct);
        var status = await LineAsync(stream);
        // The rest of the head, to its empty line.
        if (status.Contains(" 200 ", StringComparison.Ordinal))
            while ((await LineAsync(stream)).Length > 0) { }
        return (status, stream);
    }

    private static async Task<string> ReadUntilAsync(Stream s, string end)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timer.CancelAfter(TimeSpan.FromSeconds(10));
        var all = new StringBuilder();
        var buf = new byte[4096];
        while (!all.ToString().Contains(end, StringComparison.Ordinal))
        {
            var n = await s.ReadAsync(buf, timer.Token);
            if (n == 0) break;
            all.Append(Encoding.Latin1.GetString(buf, 0, n));
        }
        return all.ToString();
    }

    private static async Task<string> LineAsync(Stream stream)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') line.Append((char)one[0]);
        return line.ToString();
    }

    private static RunIdentity Identity(string team, long run, params string[] allow) =>
        new($"rk-{run}", run, null, team, "m1", AgentCli.Claude, CredentialMode.ClaudeSubscription, allow, TimeSpan.FromHours(1), null, new NoBus());

    private sealed class FixedSettings(params string[] on) : IReadWebSettings
    {
        public List<string> Asked { get; } = [];

        public ReadWebTeamSetting For(string team)
        {
            lock (Asked) Asked.Add(team);
            return on.Contains(team, StringComparer.OrdinalIgnoreCase) ? ReadWebFixture.On : ReadWebTeamSetting.Off;
        }
    }

    [Fact]
    public async Task C_AnotherTeamsConnect_StaysAsToday_BesideARunOfATeamWithItOn_OnTheSameGatewayHost()
    {
        await using var f = await ReadWebFixture.StartAsync();
        f.Dialer.Name("allowed.example.com", [ReadWebDialer.Public]);
        var factory = new GatewayRunFactory(f.Host, new FixedSettings("Alpha"), () => [f.Sites.Root]);
        await using var alpha = await factory.StartAsync(Identity("Alpha", 701), new RunActivity(TimeProvider.System), Ct);
        await using var beta = await factory.StartAsync(Identity("Beta", 702, "allowed.example.com"), new RunActivity(TimeProvider.System), Ct);
        Assert.NotNull(alpha.ReadWeb);
        Assert.Null(beta.ReadWeb);

        // Beta, off the allowlist: refused 403 with a network ask, never resolved or dialed, nothing read.
        var (status, s1) = await ConnectAsync(beta, "docs.example.com");
        await s1.DisposeAsync();
        Assert.Contains(" 403 ", status);
        Assert.Contains(f.Refusals.Calls, c => c.Member == "Beta/m1" && c.Host == "docs.example.com");
        Assert.Empty(f.Dialer.Dialed);

        // Beta, an allowed host: a blind tunnel. The client sees the site's own certificate (the fake public root), not the CA's.
        var (ok, s2) = await ConnectAsync(beta, "allowed.example.com");
        await using (s2)
        {
            Assert.Contains(" 200 ", ok);
            X509Certificate? seen = null;
            var tls = new System.Net.Security.SslStream(s2, leaveInnerStreamOpen: true);
            await tls.AuthenticateAsClientAsync(new System.Net.Security.SslClientAuthenticationOptions
            {
                TargetHost = "allowed.example.com",
                RemoteCertificateValidationCallback = (_, cert, _, errors) => { seen = cert; return TestCerts.Trusts(f.Sites.Root, cert, errors); },
            }, Ct);
            Assert.NotNull(seen);
            Assert.DoesNotContain("Read the web", seen!.Issuer);
            // A blind tunnel passes bytes both ways and leaves closing to the ends (the fake site keeps the connection
            // open): read up to the body, not to a close.
            await tls.WriteAsync(Encoding.ASCII.GetBytes(ReadWebFixture.Get("allowed.example.com", "/")), Ct);
            var response = await ReadUntilAsync(tls, "\r\n\r\nhello");
            Assert.StartsWith("HTTP/1.1 200", response);
            await ReadWebFixture.CloseAsync(tls);
        }
        Assert.DoesNotContain(f.Base.Log.Read(702), e => e.Kind.StartsWith("read-web", StringComparison.Ordinal));

        // Alpha on the same host meanwhile: read through the CA.
        var (aStatus, s3) = await ConnectAsync(alpha, "docs.example.com");
        await using (s3)
        {
            Assert.Contains(" 200 ", aStatus);
            var tls = await ReadWebFixture.TlsAsync(s3, "docs.example.com", f.Ca.PublicCertificate());
            var response = await ReadWebFixture.ExchangeAsync(tls, ReadWebFixture.Get("docs.example.com", "/a"));
            Assert.StartsWith("HTTP/1.1 200", response);
            await ReadWebFixture.CloseAsync(tls);
        }
        Assert.Contains(f.Base.Log.Read(701), e => e.Kind == GatewayEventKinds.ReadWeb);
        Assert.DoesNotContain(f.Base.Log.Read(702), e => e.Kind.StartsWith("read-web", StringComparison.Ordinal));
    }

    [Fact]
    public async Task D_Off_NothingReachesTheRun_TheCaIsNeverMade_AndTheFactoryReadsTheSettingPerRun()
    {
        await using var rig = await LaunchRig.StartAsync();
        await rig.RunAsync("alpha", "dev1");
        var (env, request, files) = rig.Seen["dev1"];
        foreach (var name in TrustVariables) Assert.False(env.ContainsKey(name), name);
        Assert.DoesNotContain("read-web", request, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(files.Keys, p => p.Contains("read-web", StringComparison.OrdinalIgnoreCase));
        Assert.Null(rig.Store.Get(ReadWebCa.KeyName));
        Assert.Null(rig.Store.Get(ReadWebCa.CertName));
        Assert.True(rig.Settings.Reads >= 1, "the factory read the team's setting");
    }

    [Fact]
    public async Task D_TurnedOffAfterARunWithItOn_TheNextRunHasNoneOfIt_AndTheEarlierCaFilesAreGone()
    {
        await using var rig = await LaunchRig.StartAsync();
        await rig.Kit.Bus.TeamReadWebAsync("alpha", true, true, Ct);
        await rig.RunAsync("alpha", "dev1");
        var caFile = rig.Seen["dev1"].Env["NODE_EXTRA_CA_CERTS"];
        var bundle = rig.Seen["dev1"].Env["SSL_CERT_FILE"];
        Assert.True(rig.Seen["dev1"].Files.ContainsKey(caFile));

        await rig.Kit.Bus.TeamReadWebAsync("alpha", false, false, Ct);
        await rig.RunAsync("alpha", "dev1");
        var (env, request, files) = rig.Seen["dev1"];
        foreach (var name in TrustVariables) Assert.False(env.ContainsKey(name), name);
        Assert.DoesNotContain("read-web", request, StringComparison.OrdinalIgnoreCase);
        Assert.False(files.ContainsKey(caFile), "the earlier CA file was left in the run's home");
        Assert.False(files.ContainsKey(bundle), "the earlier bundle was left in the run's home");
        Assert.False(File.Exists(caFile));
        Assert.False(File.Exists(bundle));
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void D_Off_TheCompiledRequestHasNoneOfIt_AndATeamsOwnTrustVariableStaysRefused_OnEveryOs(TargetOs os)
    {
        // A team's own SSL_CERT_FILE etc. stay refused, as before the feature, and nothing new appears with it off.
        var run = PolicyFixtures.Run(os, CredentialMode.ClaudeSubscription) with
        {
            TeamEnv = new Dictionary<string, string> { ["SSL_CERT_FILE"] = "/tmp/x.pem", ["MY_VAR"] = "1" },
        };
        var off = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run with { ReadWeb = null });
        var env = LaunchKit.Env(off.Request);
        foreach (var name in TrustVariables) Assert.False(env.ContainsKey(name), name);
        Assert.Equal("1", env["MY_VAR"]);
        Assert.DoesNotContain(off.Seeds, s => s.Path.Contains("read-web", StringComparison.Ordinal));
        Assert.DoesNotContain("read-web", off.RequestJson, StringComparison.Ordinal);
    }
}
