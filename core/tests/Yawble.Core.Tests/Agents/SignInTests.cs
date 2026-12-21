using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Host sign-in: each sandbox reads the CLI's own existing sign-in on the host. Exactly the sign-in
/// file is granted, read-only (one setting per file, SignInCatalog); the rest of the CLI's config folder stays blocked;
/// the CLI is pointed at the host file by its own variable; whether the person is signed in comes from presence only.
/// Every file here is fake; no real sign-in is read.
/// </summary>
public class SignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ catalog (detection)

    [Fact]
    public void ClaudeOnLinuxAndWindowsIsTheCredentialsFileThroughItsStoreVariable()
    {
        var linux = new FakeHost(TargetOs.Linux, "/home/alice").File("/home/alice/.claude/.credentials.json", "{}");
        var s = SignInCatalog.Claude(linux.Host());
        Assert.Equal(SignInStatus.SignedIn, s.Status);
        var f = Assert.Single(s.Files);
        Assert.Equal(("/home/alice/.claude/.credentials.json", SignInAccess.ReadOnly, true), (f.Path, f.Access, f.Present));
        Assert.Equal("/home/alice/.claude", s.Environment["CLAUDE_SECURESTORAGE_CONFIG_DIR"]);
        Assert.Empty(linux.Reads); // presence only: never opened

        var windows = new FakeHost(TargetOs.Windows, @"C:\Users\alice");
        var w = SignInCatalog.Claude(windows.Host());
        Assert.Equal(SignInStatus.NotSignedIn, w.Status);
        Assert.Equal(@"C:\Users\alice\.claude\.credentials.json", Assert.Single(w.Files).Path);
        Assert.Contains("claude", w.Detail);
    }

    [Fact]
    public void ClaudeFollowsClaudeConfigDir()
    {
        var host = new FakeHost(TargetOs.Linux, "/home/alice").File("/srv/claude-cfg/.credentials.json", "{}");
        host.Vars["CLAUDE_CONFIG_DIR"] = "/srv/claude-cfg";
        var s = SignInCatalog.Claude(host.Host());
        Assert.Equal(SignInStatus.SignedIn, s.Status);
        Assert.Equal("/srv/claude-cfg", s.Environment["CLAUDE_SECURESTORAGE_CONFIG_DIR"]);
    }

    /// <summary>
    /// Claude Code on Linux keeps its sign-in in the plaintext file $CLAUDE_CONFIG_DIR/.credentials.json (default
    /// ~/.claude/.credentials.json; no keyring). The file detection reports is the one the gateway reads, and every run
    /// uses the gateway-held mode, which grants the sandbox none of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheDetectedClaudeSignInIsTheFileTheGatewayReads(bool withConfigDir)
    {
        // The gateway's path is built for this OS (Path.Combine, the real home), so the detection runs as this OS too;
        // macOS is the Keychain (below). Linux is what the Fedora host ran.
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "Claude Code on macOS keeps its sign-in in the Keychain");
        var os = OperatingSystem.IsWindows() ? TargetOs.Windows : TargetOs.Linux;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configDir = withConfigDir ? Path.Combine(Path.GetTempPath(), "claude-cfg") : null;
        var expected = Path.Combine(configDir ?? Path.Combine(home, ".claude"), ".credentials.json");
        var host = new FakeHost(os, home).File(expected, "{}");
        if (configDir is not null) host.Vars["CLAUDE_CONFIG_DIR"] = configDir;
        var detected = Assert.Single(SignInCatalog.Claude(host.Host()).Files).Path;
        Assert.Equal(expected, detected);
        Assert.Equal(detected, Yawble.Core.Credentials.ClaudeHostSession.DefaultCredentialsFile(v => v == "CLAUDE_CONFIG_DIR" ? configDir : null));
        Assert.Equal(CredentialMode.ClaudeGatewaySignIn, new Yawble.Core.Launch.HostSignInModes().ModeFor(AgentCli.Claude));
        Assert.False(AgentPresets.IsHostSignIn(CredentialMode.ClaudeGatewaySignIn)); // no sign-in grant in this mode
    }

    /// <summary>
    /// macOS Claude keeps its sign-in in the login Keychain item "Claude Code-credentials". Signed in = the item
    /// exists; detection checks only that (no read of the secret, so no Keychain prompt), and nothing of it is a file to grant.
    /// </summary>
    [Fact]
    public void ClaudeOnMacOsIsSignedInWhenTheKeychainItemExists_CheckedWithoutReadingIt()
    {
        var host = new FakeHost(TargetOs.MacOS, "/Users/alice");
        host.Keychain.Set(ClaudeHostSession.KeychainService, "{\"claudeAiOauth\":{\"accessToken\":\"sk-ant-oat01-FAKE\"}}");
        var s = SignInCatalog.Claude(host.Host());
        Assert.Equal(SignInStatus.SignedIn, s.Status);
        var entry = Assert.Single(s.Files);
        Assert.Equal(("Claude Code-credentials", SignInAccess.HostStore, true), (entry.Path, entry.Access, entry.Present));
        Assert.Empty(s.Environment); // no CLAUDE_SECURESTORAGE_CONFIG_DIR: nothing points a sandbox at it
        Assert.Contains("login Keychain item \"Claude Code-credentials\"", s.Detail);
        Assert.Contains("gateway", s.Detail);
        Assert.DoesNotContain("sk-ant", s.Detail);
        Assert.Equal(["Claude Code-credentials"], host.Keychain.Checks);
        Assert.Empty(host.Keychain.Reads); // existence only
        Assert.Empty(host.Reads);
    }

    /// <summary>
    /// On a Mac the existence check is macOS's own tool, `/usr/bin/security find-generic-password -s
    /// "Claude Code-credentials"` without -w: the password is never requested. Exit 44 is not signed in; another failure
    /// (or a timeout) reads as not signed in too, without a throw. A fake tool here.
    /// </summary>
    [Fact]
    public void ClaudeOnMacOsIsCheckedWithTheSecurityToolWithoutW()
    {
        var fake = new FakeHost(TargetOs.MacOS, "/Users/alice");
        var env = new HostEnvironment(TargetOs.MacOS, "/Users/alice", [], [], new Dictionary<string, string>());
        var tool = new Credentials.FakeSecurityTool().Set(ClaudeHostSession.KeychainService, "{\"claudeAiOauth\":{\"accessToken\":\"sk-ant-oat01-FAKE\"}}");
        string Status() => SignInCatalog.Claude(new DetectionHost(env, fake, fake) { CredentialStore = new MacHostCredentialReader(tool) }).Status;

        Assert.Equal(SignInStatus.SignedIn, Status());
        Assert.Equal(["find-generic-password", "-s", "Claude Code-credentials"], Assert.Single(tool.Calls));
        Assert.Equal(0, tool.Reads);

        Assert.Equal(SignInStatus.NotSignedIn, SignInCatalog.Claude(new DetectionHost(env, fake, fake)
            { CredentialStore = new MacHostCredentialReader(new Credentials.FakeSecurityTool()) }).Status); // exit 44
        tool.Fails = (51, "");
        Assert.Equal(SignInStatus.NotSignedIn, Status());
        tool.Fails = null;
        tool.TimesOut = true;
        Assert.Equal(SignInStatus.NotSignedIn, Status());
        Assert.Equal(0, tool.Reads);
    }

    [Fact]
    public void ClaudeOnMacOsWithoutTheKeychainItemIsNotSignedIn_AndSaysHowToSignIn()
    {
        // A file on disk does not count: Claude Code on macOS keeps its sign-in in the Keychain.
        var host = new FakeHost(TargetOs.MacOS, "/Users/alice").File("/Users/alice/.claude/.credentials.json", "{}");
        var s = SignInCatalog.Claude(host.Host());
        Assert.Equal(SignInStatus.NotSignedIn, s.Status);
        Assert.False(Assert.Single(s.Files).Present);
        Assert.Contains("run 'claude' in your own terminal and sign in (/login)", s.Detail);
        Assert.DoesNotContain("cannot run", s.Detail);
        Assert.Empty(host.Keychain.Reads);
    }

    [Fact]
    public void ClaudeOnMacOsDetectedOffAMac_NeverTouchesThisComputersStore()
    {
        // No fake given: off a Mac nothing real is looked up, so it reads as not signed in (on a Mac it would be the real Keychain).
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "on a Mac the default is the real login Keychain");
        var fake = new FakeHost(TargetOs.MacOS, "/Users/alice");
        var env = new HostEnvironment(TargetOs.MacOS, "/Users/alice", [], [], new Dictionary<string, string>());
        var s = SignInCatalog.Claude(new DetectionHost(env, fake, fake));
        Assert.Equal(SignInStatus.NotSignedIn, s.Status);
        Assert.IsType<NoHostCredentialReader>(new DetectionHost(env, fake, fake).Keychain);
    }

    /// <summary>A fake auth.json as grok writes it: one entry keyed by issuer, an access token and a refresh token.</summary>
    internal const string GrokAuthJson =
        """{"https://auth.x.ai::00000000-0000-0000-0000-000000000000":{"access_token":"FAKE-grok-access","refresh_token":"FAKE-grok-refresh","auth_mode":"oauth"}}""";

    private static readonly DateTimeOffset GrokNow = new(2026, 11, 22, 15, 0, 0, TimeSpan.Zero);

    private static string GrokEntry(string fields) => """{"https://auth.x.ai::00000000-0000-0000-0000-000000000000":""" + fields + "}";

    [Fact]
    public void Grok_AuthJsonWithNoUsableToken_ReadsNotSignedIn_WithTheFix()
    {
        const string file = "/home/alice/.grok/auth.json";
        var past = GrokNow.AddHours(-1).ToUnixTimeSeconds();
        foreach (var (text, why) in new[]
                 {
                     ("{}", "holds no sign-in"),                                   // what grok has been seen to leave behind
                     ("", "is empty or not a sign-in"),
                     ("   ", "is empty or not a sign-in"),
                     ("{not json", "is empty or not a sign-in"),
                     ("[]", "is empty or not a sign-in"),
                     (GrokEntry("""{"auth_mode":"oauth"}"""), "holds no sign-in"),  // an entry with no token
                     (GrokEntry("""{"access_token":"","auth_mode":"oauth"}"""), "holds no sign-in"),
                     (GrokEntry($$"""{"access_token":"FAKE-grok-old","expires_at":{{past}}}"""), "has expired and cannot be renewed"),
                 })
        {
            var s = SignInCatalog.Grok(new FakeHost(TargetOs.Linux, "/home/alice").File(file, text).Host(), GrokNow);
            Assert.Equal(SignInStatus.NotSignedIn, s.Status);
            Assert.StartsWith(SignInCatalog.GrokNotSignedIn + ".", s.Detail);
            Assert.Equal("Not signed in: run `grok` in your own terminal and sign in", SignInCatalog.GrokNotSignedIn);
            Assert.Contains(why, s.Detail);
            Assert.DoesNotContain("FAKE-grok", s.Detail);
            Assert.True(Assert.Single(s.Files).Present); // the file is there; it just holds no sign-in
            Assert.Equal(file, s.Environment["GROK_AUTH_PATH"]);
        }
        var missing = SignInCatalog.Grok(new FakeHost(TargetOs.Linux, "/home/alice").Host(), GrokNow);
        Assert.Equal(SignInStatus.NotSignedIn, missing.Status);
        Assert.StartsWith(SignInCatalog.GrokNotSignedIn + ". " + file + " is missing", missing.Detail);
    }

    [Fact]
    public void Grok_AuthJsonWithAUsableToken_ReadsSignedIn()
    {
        const string file = "/home/alice/.grok/auth.json";
        var past = GrokNow.AddHours(-1).ToUnixTimeSeconds();
        var future = GrokNow.AddHours(1).ToUnixTimeSeconds();
        foreach (var text in new[]
                 {
                     GrokAuthJson,
                     GrokEntry($$"""{"access_token":"FAKE-grok-access","expires_at":{{future}}}"""),         // unexpired, no refresh token
                     GrokEntry($$"""{"key":"FAKE-grok-key","expires_at":{{future}}}"""),                     // grok's "key" spelling
                     GrokEntry($$"""{"access_token":"FAKE-grok-old","refresh_token":"FAKE-r","expires_at":{{past}}}"""), // renewable
                     GrokEntry("""{"refresh_token":"FAKE-grok-refresh"}"""),                                 // a refresh token alone
                     """{"access_token":"FAKE-grok-flat"}""",                                              // a flat file
                 })
        {
            var s = SignInCatalog.Grok(new FakeHost(TargetOs.Linux, "/home/alice").File(file, text).Host(), GrokNow);
            Assert.Equal(SignInStatus.SignedIn, s.Status);
            Assert.StartsWith("Signed in on this computer (" + file + ")", s.Detail);
            Assert.DoesNotContain("FAKE-", s.Detail);
        }
    }

    /// <summary>The agent's card says where each CLI's sign-in is during a run, as it is: with the gateway, or inside the agent's own folder.</summary>
    [Fact]
    public void TheCardSaysWhichRunsHaveTheSignInItselfInTheAgentsFolder()
    {
        const string file = "/home/alice/.codex/auth.json";
        var codex = SignInCatalog.Codex(new FakeHost(TargetOs.Linux, "/home/alice").File(file, "{}").Host());
        Assert.Equal(SignInStatus.SignedIn, codex.Status);
        // Every Codex run (the terminal session too) is held by the gateway: nothing says a copy goes inside.
        Assert.EndsWith("agents never see it, and your own codex renews it.", codex.Detail);
        Assert.DoesNotContain("copy", codex.Detail);

        var none = new Dictionary<string, string>();
        // Held by the gateway (GitHub Copilot): never inside, and nothing is said about a renewal.
        var held = SignInCatalog.Make([new CliSignInFile("https://github.com:alice.copilot-cli", SignInAccess.HostStore, true, "GitHub Copilot")], none, "copilot", "", gatewayHeld: true, renews: false);
        Assert.EndsWith("through the app's gateway, which adds it to each model request: agents never see it.", held.Detail);
        // Read from the credential store and written into the member's home (Antigravity): the agent can read it.
        var written = SignInCatalog.Make([new CliSignInFile(SignInCatalog.AntigravityTarget, SignInAccess.HostStore, true, "Antigravity")], none, "antigravity", "");
        Assert.EndsWith("which the app reads at each launch and writes into the agent's own folder, where the agent can read it.", written.Detail);
        Assert.DoesNotContain("never see it", written.Detail);
    }

    [Fact]
    public async Task Grok_TheGatewaysLastRefusal_ShowsOnTheTile_UntilASuccessOrANewSignIn()
    {
        const string file = "/home/alice/.grok/auth.json";
        var auth = GrokAuthJson;
        var inner = new FixedDetector(() => TestClis.Found("grok", Exe, ["/home/alice/.grok/downloads"], ["/home/alice/.grok"]) with
        {
            SignIn = SignInCatalog.Grok(new FakeHost(TargetOs.Linux, "/home/alice").File(file, auth).Host(), GrokNow),
        });
        var watch = new GrokSignInWatch();
        var overlay = new GatewaySignInOverlay(inner, watch, path => path == file ? auth : null);
        async Task<CliSignIn> Tile() => (await overlay.DetectAllAsync(Ct)).Single().SignIn!;

        Assert.Equal(SignInStatus.SignedIn, (await Tile()).Status); // nothing refused yet
        Assert.Null((await Tile()).RefusedAt);

        const string reason = "the Grok sign-in on this computer was refused by xAI: the app asked grok to renew it; if this repeats, run 'grok' in your own terminal and sign in";
        watch.Refused(GrokNow, reason, GrokHome.Parse(auth));
        var refused = await Tile();
        Assert.Equal(SignInStatus.NotSignedIn, refused.Status);
        Assert.StartsWith(SignInCatalog.GrokNotSignedIn + ". The app's last Grok request was refused: ", refused.Detail);
        Assert.Contains("was refused: " + reason, refused.Detail);
        Assert.Equal(GrokNow.ToUniversalTime(), refused.RefusedAt); // the instant is its own field, UTC
        Assert.Equal(TimeSpan.Zero, refused.RefusedAt!.Value.Offset);
        Assert.DoesNotMatch(@"\d{2}:\d{2}", refused.Detail); // no clock time in the sentence
        Assert.DoesNotContain("FAKE-", refused.Detail);
        Assert.Equal(file, Assert.Single(refused.Files).Path); // the rest of the sign-in is as detected
        Assert.Equal(SignInStatus.NotSignedIn, (await overlay.DetectOneAsync("grok", Ct))!.SignIn!.Status); // one CLI's detection too

        // A later success clears it.
        watch.Succeeded();
        Assert.Equal(SignInStatus.SignedIn, (await Tile()).Status);

        // A refusal about a session auth.json no longer holds (the person signed in again) is not shown.
        watch.Refused(GrokNow, reason, GrokHome.Parse(auth));
        auth = GrokEntry("""{"access_token":"FAKE-grok-new","refresh_token":"FAKE-r2"}""");
        Assert.Equal(SignInStatus.SignedIn, (await Tile()).Status);

        // No gateway (the launcher is off): the detection as it is.
        Assert.Equal(SignInStatus.SignedIn, (await new GatewaySignInOverlay(inner, null).DetectAllAsync(Ct)).Single().SignIn!.Status);
    }

    private sealed class FixedDetector(Func<DetectedCli> cli) : ICliDetector
    {
        public Task<IReadOnlyList<DetectedCli>> DetectAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DetectedCli>>([cli()]);
    }

    [Fact]
    public void GrokIsAuthJsonThroughGrokAuthPathOnEveryOs()
    {
        foreach (var (os, home, file) in new[]
                 {
                     (TargetOs.Linux, "/home/alice", "/home/alice/.grok/auth.json"),
                     (TargetOs.MacOS, "/Users/alice", "/Users/alice/.grok/auth.json"),
                     (TargetOs.Windows, @"C:\Users\alice", @"C:\Users\alice\.grok\auth.json"),
                 })
        {
            var s = SignInCatalog.Grok(new FakeHost(os, home).File(file, GrokAuthJson).Host());
            Assert.Equal(SignInStatus.SignedIn, s.Status);
            Assert.Equal(file, s.Environment["GROK_AUTH_PATH"]);
            Assert.Equal(SignInAccess.ReadOnly, Assert.Single(s.Files).Access);
        }
    }

    [Fact]
    public async Task DetectionReportsTheSignInForTheAgentsDialog()
    {
        var host = new FakeHost(TargetOs.Linux, "/home/alice")
            .File("/home/alice/.grok/downloads/grok-1.0.77-linux-x86_64", FakeHost.Elf)
            .Link("/home/alice/.grok/bin/grok", "../downloads/grok-1.0.77-linux-x86_64")
            .File("/home/alice/.grok/auth.json", GrokAuthJson)
            .OnPath("/home/alice/.grok/bin");
        host.VersionOutput = "grok 1.0.77 (abc)";
        var grok = await new GrokDetector().DetectAsync(host.Host(), Ct);
        Assert.True(grok.Found);
        Assert.Equal(SignInStatus.SignedIn, grok.SignIn!.Status);
        var claude = await new ClaudeDetector().DetectAsync(host.Host(), Ct);
        Assert.False(claude.Found);
        Assert.Equal(SignInStatus.NotSignedIn, claude.SignIn!.Status); // shown even when not installed
        // Grok's auth.json is read for whether it holds a token; Claude's sign-in never is.
        Assert.DoesNotContain(host.Reads, r => r.EndsWith(".credentials.json"));
        Assert.DoesNotContain("FAKE-grok", grok.SignIn.Detail);
    }

    // ------------------------------------------------------------------ grants

    private static readonly string Exe = "/home/alice/.grok/downloads/grok-1.0.77-linux-x86_64";

    private static DetectedCli GrokSignedIn(string authPath = "/home/alice/.grok/auth.json", string? envPath = null) =>
        TestClis.Found("grok", Exe, ["/home/alice/.grok/downloads"], ["/home/alice/.grok"]) with
        {
            SignIn = new CliSignIn(SignInStatus.SignedIn, "signed in", [new CliSignInFile(authPath, SignInAccess.ReadOnly, true, "Grok")],
                new Dictionary<string, string> { ["GROK_AUTH_PATH"] = envPath ?? authPath }),
        };

    [Fact]
    public void OnlyTheSignInFileIsGrantedAndEveryOtherEntryOfTheConfigFolderIsDenied()
    {
        var install = CliInstall.FromDetected(TargetOs.Linux, "/home/alice", GrokSignedIn(),
            new FakeFolders(TargetOs.Linux, Exe, "/home/alice/.grok/auth.json", "/home/alice/.grok/auth.json.lock", "/home/alice/.grok/config.toml",
                "/home/alice/.grok/sessions/s.jsonl"));
        Assert.Equal(["/home/alice/.grok/auth.json"], install.SignInReadOnly);
        Assert.Empty(install.SignInReadWrite);
        Assert.Equal(["/home/alice/.grok/auth.json.lock", "/home/alice/.grok/config.toml", "/home/alice/.grok/sessions"], install.ConfigDenied);
    }

    [Fact]
    public void ClaudesSignInFileLeavesTheRestOfDotClaudeDenied()
    {
        var exe = "/home/alice/.local/share/claude/versions/2.1.318";
        var cli = TestClis.Found("claude", exe, ["/home/alice/.local/share/claude/versions"], ["/home/alice/.claude", "/home/alice/.claude.json"]) with
        {
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile("/home/alice/.claude/.credentials.json", SignInAccess.ReadOnly, true, "")],
                new Dictionary<string, string> { ["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = "/home/alice/.claude" }),
        };
        var install = CliInstall.FromDetected(TargetOs.Linux, "/home/alice", cli, new FakeFolders(TargetOs.Linux, exe,
            "/home/alice/.claude/.credentials.json", "/home/alice/.claude/history.jsonl", "/home/alice/.claude/projects/p/s.jsonl",
            "/home/alice/.claude/settings.json", "/home/alice/.claude.json"));
        Assert.Equal(["/home/alice/.claude/history.jsonl", "/home/alice/.claude/projects", "/home/alice/.claude/settings.json", "/home/alice/.claude.json"],
            install.ConfigDenied);
    }

    [Fact]
    public void ASignInThatIsNotPresentIsNotGrantedAndTheConfigFolderIsDeniedWhole()
    {
        var cli = GrokSignedIn() with
        {
            SignIn = new CliSignIn(SignInStatus.NotSignedIn, "", [new CliSignInFile("/home/alice/.grok/auth.json", SignInAccess.ReadOnly, false, "")],
                new Dictionary<string, string> { ["GROK_AUTH_PATH"] = "/home/alice/.grok/auth.json" }),
        };
        var install = CliInstall.FromDetected(TargetOs.Linux, "/home/alice", cli, new FakeFolders(TargetOs.Linux, Exe, "/home/alice/.grok/config.toml"));
        Assert.Empty(install.SignInReadOnly);
        Assert.DoesNotContain("/home/alice/.grok/auth.json", install.ConfigDenied); // absent: nothing to deny or grant
        Assert.Contains("/home/alice/.grok/config.toml", install.ConfigDenied);
    }

    [Theory]
    [InlineData("/home/alice/.ssh/id_rsa", null, "not inside the CLI's own config folder")]
    [InlineData("/home/alice/.grok", null, "not inside the CLI's own config folder")]
    [InlineData("/home/alice/.grok/auth.json", "/home/alice/.ssh", "not a sign-in file or its folder")]
    [InlineData("/home/alice/.grok/downloads/auth.json", null, "overlaps an install folder")]
    public void ASignInGrantThatIsNotTheClisOwnFileIsRefused(string file, string? env, string why)
    {
        var e = Assert.Throws<ArgumentException>(() => CliInstall.FromDetected(TargetOs.Linux, "/home/alice", GrokSignedIn(file, env),
            new FakeFolders(TargetOs.Linux, Exe, file)));
        Assert.Contains(why, e.Message);
    }

    [Fact]
    public void NoPolicyCanMakeAReadOnlySignInWritable()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeHostSignIn);
        var patch = PolicyPatch.Parse("""{ "filesystem": { "readwrite": ["~/.claude/.credentials.json"] } }""", PatchKind.Loosen);
        var e = Assert.ThrowsAny<Exception>(() => SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, patch, run));
        Assert.Contains("sign-in file", e.Message);
    }

    [Fact]
    public void TheInvariantsRefuseACredentialVariableOrAMissingPointerInHostSignInMode()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.GrokHostSignIn);
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run);
        var env = compiled.Request["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>()).ToDictionary(e => e[..e.IndexOf('=')], e => e[(e.IndexOf('=') + 1)..]);
        Assert.Empty(SandboxRequestInvariants.CheckCredentials(env, run));

        var withKey = new Dictionary<string, string>(env) { ["XAI_API_KEY"] = run.RunToken };
        Assert.Contains(SandboxRequestInvariants.CheckCredentials(withKey, run), p => p.Contains("never sets XAI_API_KEY"));
        var noPointer = new Dictionary<string, string>(env);
        noPointer.Remove("GROK_AUTH_PATH");
        Assert.Contains(SandboxRequestInvariants.CheckCredentials(noPointer, run), p => p.Contains("GROK_AUTH_PATH"));
        // And the pointer never appears in another mode.
        var old = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.GrokLogin);
        var oldEnv = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, old).Request["process"]!["env"]!.AsArray()
            .Select(n => n!.GetValue<string>()).ToDictionary(e => e[..e.IndexOf('=')], e => e[(e.IndexOf('=') + 1)..]);
        oldEnv["GROK_AUTH_PATH"] = "/home/alice/.grok/auth.json";
        Assert.Contains(SandboxRequestInvariants.CheckCredentials(oldEnv, old), p => p.Contains("only in host sign-in mode"));
    }

    // ------------------------------------------------------------------ the launcher

    private static FakeCliDetector Clis(string root, string home, Func<DetectedCli, DetectedCli>? claude = null, Func<DetectedCli, DetectedCli>? grok = null)
    {
        var c = TestClis.StandIn(root, home, "claude");
        var g = TestClis.StandIn(root, home, "grok");
        return new FakeCliDetector(claude?.Invoke(c) ?? c, grok?.Invoke(g) ?? g);
    }

    private static CliSignIn FileSignIn(string file, string variable, string value) =>
        new(File.Exists(file) ? SignInStatus.SignedIn : SignInStatus.NotSignedIn, File.Exists(file) ? "signed in" : "Not signed in: run 'claude'",
            [new CliSignInFile(file, SignInAccess.ReadOnly, File.Exists(file), "test")], new Dictionary<string, string> { [variable] = value });

    /// <summary>
    /// Claude's sign-in is held by the gateway: the member must be signed in on this
    /// computer, but its run is granted no sign-in file and no variable pointing at one; it presents only the run token.
    /// </summary>
    [Fact]
    public async Task ASignedInClaudeMemberRuns_WithTheRunTokenOnly_AndItsSignInIsNeverGranted()
    {
        var db = new TempDb();
        var root = HostPathCanonicalizer.Canonicalize(Path.Combine(db.Dir, "machine"));
        var home = Path.Combine(root, "home");
        var claudeDir = Path.Combine(home, ".claude");
        Directory.CreateDirectory(claudeDir);
        var creds = Path.Combine(claudeDir, ".credentials.json");
        File.WriteAllText(creds, "{\"claudeAiOauth\":{\"accessToken\":\"FAKE\"}}");
        File.WriteAllText(Path.Combine(claudeDir, "history.jsonl"), "FAKE history");
        var clis = Clis(root, home, claude: c => c with { SignIn = FileSignIn(creds, "CLAUDE_SECURESTORAGE_CONFIG_DIR", claudeDir) });
        await using var kit = await LaunchKit.StartAsync(db: db, clis: clis, credentials: new HostSignInModes());
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", "dev1", "hello", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Completed, outcome.Type);
        var request = JsonNode.Parse(kit.Backend.Requests.First(r => LaunchKit.IsFor(r.Json, "dev1")).Json)!;
        List<string> L(string k) => request["filesystem"]![k]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain(L("readonlyPaths"), g => g.StartsWith(claudeDir, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(L("readwritePaths"), g => g.StartsWith(claudeDir, StringComparison.OrdinalIgnoreCase));
        var env = request["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain(env, e => e.StartsWith("CLAUDE_SECURESTORAGE_CONFIG_DIR="));
        Assert.Contains(env, e => e.StartsWith("CLAUDE_CODE_OAUTH_TOKEN=yawrt_"));
        Assert.DoesNotContain(env, e => e.Contains("FAKE"));

        // Not signed in on this computer: the run fails at once with the reason.
        File.Delete(creds);
    }

    /// <summary>
    /// Grok's sign-in is held by the gateway too: the member's grok is signed in on this computer, but its
    /// run is granted no sign-in file and no GROK_AUTH_PATH; it gets yawble-grok-auth (the placeholder) only.
    /// </summary>
    [Fact]
    public async Task ASignedInGrokMemberRuns_WithThePlaceholderOnly_AndItsSignInIsNeverGranted()
    {
        var db = new TempDb();
        var root = HostPathCanonicalizer.Canonicalize(Path.Combine(db.Dir, "machine"));
        var home = Path.Combine(root, "home");
        var grokDir = Path.Combine(home, ".grok");
        Directory.CreateDirectory(grokDir);
        var auth = Path.Combine(grokDir, "auth.json");
        File.WriteAllText(auth, "{\"https://auth.x.ai\":{\"key\":\"FAKE\"}}");
        var clis = Clis(root, home, grok: g => g with { SignIn = FileSignIn(auth, "GROK_AUTH_PATH", auth) });
        await using var kit = await LaunchKit.StartAsync(db: db, clis: clis, credentials: new HostSignInModes());
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", "dev2", "hello", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev2");
        Assert.Equal(MessageTypes.Completed, outcome.Type);
        var request = JsonNode.Parse(kit.Backend.Requests.First(r => LaunchKit.IsFor(r.Json, "dev2")).Json)!;
        List<string> L(string k) => request["filesystem"]![k]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain(L("readonlyPaths"), g => g.StartsWith(grokDir, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(L("readwritePaths"), g => g.StartsWith(grokDir, StringComparison.OrdinalIgnoreCase));
        var env = request["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain(env, e => e.StartsWith("GROK_AUTH_PATH="));
        Assert.Contains(env, e => e.StartsWith("GROK_AUTH_PROVIDER_COMMAND=") && e.Contains("yawble-grok-auth"));
        Assert.DoesNotContain(env, e => e.Contains("FAKE"));
    }

    [Fact]
    public async Task AMemberWhoseCliIsNotSignedInOrPendingFailsAtOnceWithTheReason()
    {
        var db = new TempDb();
        var root = HostPathCanonicalizer.Canonicalize(Path.Combine(db.Dir, "machine"));
        var home = Path.Combine(root, "home");
        var auth = Path.Combine(home, ".grok", "auth.json"); // never created: grok is not signed in
        var clis = Clis(root, home,
            claude: c => c with { SignIn = new CliSignIn(SignInStatus.Pending, "The sandbox cannot use this CLI's sign-in on this OS (it is in the system keychain).", [], new Dictionary<string, string>()) },
            grok: g => g with { SignIn = FileSignIn(auth, "GROK_AUTH_PATH", auth) });
        await using var kit = await LaunchKit.StartAsync(db: db, clis: clis, credentials: new HostSignInModes());
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };

        await kit.Bus.PersonTellAsync("alpha", "dev1", "hello", ct: Ct); // claude
        var claude = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Failed, claude.Type);
        Assert.Contains("cannot run here yet", claude.Payload);
        Assert.Contains("system keychain", claude.Payload);
        await kit.Bus.PersonTellAsync("alpha", "dev2", "hello", ct: Ct); // grok
        var grok = await kit.OutcomeAsync("dev2");
        Assert.Equal(MessageTypes.Failed, grok.Type);
        Assert.Contains("not signed in on this computer", grok.Payload);
        Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, "dev1") || LaunchKit.IsFor(r.Json, "dev2"));
    }

    // ------------------------------------------------------------------ the gateway

    [Fact]
    public async Task TheGatewayForwardsTheClisOwnSignInUnchangedAndSwapsNothingIn()
    {
        await using var f = await GatewayFixture.StartAsync();
        // The app's own store holds a (fake) credential: in host sign-in mode it must NOT be used.
        f.Credentials.Set(CredentialSlot.AnthropicApiKey, FakeSecrets.AnthropicKey);
        f.Credentials.ClaudeMode = ClaudeMode.ApiKey;
        await using var gateway = f.Host.Start(new RunGatewaySpec(41, "Alpha/m41", new HashSet<string> { Vhosts.Model, Vhosts.Grok }, [], TimeSpan.FromHours(1))
        {
            HostSignIn = true,
        }, new NoBus());
        using var http = ProxyClient.For(gateway);

        foreach (var (vhost, path, secret, accepted) in new[]
                 {
                     (Vhosts.Model, "/v1/messages?beta=true", FakeSecrets.SetupToken, "claude-subscription"),
                     (Vhosts.Grok, "/v1/responses", FakeSecrets.GrokSession1, "grok-session-1"),
                 })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{vhost}{path}")
            {
                Content = new StringContent("{\"stream\":false}", Encoding.UTF8, "application/json"),
            };
            // What the CLI sends with the host's sign-in: its own Bearer (here a fake), no run token.
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            f.Upstream.ReleaseStream();
            using var response = await http.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(accepted, response.Headers.GetValues("x-fake-accepted").Single());
            f.Upstream.ResetStream();
        }
        Assert.All(f.Upstream.Requests, r => Assert.Null(r.ApiKey)); // the app's key was never added
        var forwards = f.Log.Read(41).Where(e => e.Kind == GatewayEventKinds.Forward).ToList();
        Assert.Equal(2, forwards.Count);
        Assert.All(forwards, e => Assert.Contains("host sign-in, passed through", e.Detail));
        Assert.DoesNotContain(f.Log.Read(41), e => FakeSecrets.All.Any(s => (e.Detail ?? "").Contains(s) || (e.Target ?? "").Contains(s)));

        // An expired or revoked host sign-in: the run gets a credential problem naming the person's own CLI, no refresh.
        f.Upstream.RefuseAll = true;
        using var refused = new HttpRequestMessage(HttpMethod.Get, $"http://{Vhosts.Model}/v1/models");
        refused.Headers.Authorization = new AuthenticationHeaderValue("Bearer", FakeSecrets.SetupToken);
        using var r401 = await http.SendAsync(refused, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r401.StatusCode);
        Assert.Contains(f.Log.Read(41), e => e.Kind == GatewayEventKinds.CredentialProblem && e.Detail!.Contains("run 'claude' in your own terminal"));
    }

    [Fact]
    public async Task OutsideHostSignInModeTheRunTokenIsStillRequired()
    {
        await using var f = await GatewayFixture.StartAsync();
        await using var gateway = f.StartRun(42);
        using var http = ProxyClient.For(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{Vhosts.Model}/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", FakeSecrets.SetupToken);
        using var response = await http.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(f.Upstream.Requests);
    }

    // ------------------------------------------------------------------ the Grok tile behind a real gateway
    // SignInCatalog.Grok under the GatewaySignInOverlay with a real RunGateway, a fake upstream, a temp Grok home and a
    // fake grok runner (GrokKeeperOptions.RunGrok). No real grok runs and no real ~/.grok is read: the tile's FakeHost
    // path maps to the temp home's auth.json.

    private const string TilePath = "/home/alice/.grok/auth.json";

    /// <summary>The tile as the window sees it: detection from auth.json's bytes at that moment, then the gateway overlay.</summary>
    private static Func<Task<CliSignIn>> GatewayTile(GrokHome home, GrokSignInWatch watch)
    {
        string? Read() => File.Exists(home.AuthFile) ? File.ReadAllText(home.AuthFile) : null;
        var inner = new FixedDetector(() =>
        {
            var host = new FakeHost(TargetOs.Linux, "/home/alice");
            if (Read() is { } text) host.File(TilePath, text);
            return TestClis.Found("grok", Exe, ["/home/alice/.grok/downloads"], ["/home/alice/.grok"]) with
            {
                SignIn = SignInCatalog.Grok(host.Host()),
            };
        });
        var overlay = new GatewaySignInOverlay(inner, watch, p => p == TilePath ? Read() : null);
        return async () => (await overlay.DetectAllAsync(Ct)).Single().SignIn!;
    }

    private static async Task<HttpStatusCode> AskGrok(HttpClient http, RunGateway gateway)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://{Vhosts.Grok}/v1/models");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        using var resp = await http.SendAsync(req, Ct);
        return resp.StatusCode;
    }

    [Fact]
    public async Task AuthJsonShapes_OnTheTile_ThroughTheOverlay()
    {
        await using var f = await GatewayFixture.StartAsync();
        var tile = GatewayTile(f.GrokHome, f.Host.GrokSignIn);
        foreach (var text in new[] { "{}", "", "{not json", """{"https://auth.x.ai::0":{"auth_mode":"oauth"}}""" })
        {
            File.WriteAllText(f.GrokHome.AuthFile, text);
            var s = await tile();
            Assert.Equal(SignInStatus.NotSignedIn, s.Status);
            Assert.StartsWith("Not signed in: run `grok` in your own terminal and sign in. ", s.Detail);
        }
        File.Delete(f.GrokHome.AuthFile);
        Assert.Equal(SignInStatus.NotSignedIn, (await tile()).Status);

        FakeSecrets.WriteGrokAuth(f.GrokHome, FakeSecrets.GrokSession1, DateTimeOffset.UtcNow.AddHours(1));
        var ok = await tile();
        Assert.Equal(SignInStatus.SignedIn, ok.Status);
        Assert.DoesNotContain("FAKE-", ok.Detail);
    }

    [Fact]
    public async Task AGateway401_TurnsTheTileNotSignedIn_AndALaterSuccessClearsIt()
    {
        await using var f = await GatewayFixture.StartAsync(keeper: new GrokKeeperOptions { GrokBinary = "fake-grok", RunGrok = _ => Task.FromResult("exited 0") });
        f.Clock.Now = DateTimeOffset.UtcNow;
        FakeSecrets.WriteGrokAuth(f.GrokHome, FakeSecrets.GrokSession1, f.Clock.Now.AddHours(1));
        await using var gateway = f.StartRun(578);
        using var http = ProxyClient.For(gateway);
        var tile = GatewayTile(f.GrokHome, f.Host.GrokSignIn);

        Assert.Equal(HttpStatusCode.OK, await AskGrok(http, gateway));
        Assert.Equal(SignInStatus.SignedIn, (await tile()).Status);

        f.Upstream.RefuseAll = true;
        Assert.Equal(HttpStatusCode.Unauthorized, await AskGrok(http, gateway));
        var refused = await tile();
        Assert.Equal(SignInStatus.NotSignedIn, refused.Status);
        Assert.StartsWith(SignInCatalog.GrokNotSignedIn + ". The app's last Grok request was refused: ", refused.Detail);
        Assert.NotNull(refused.RefusedAt);
        Assert.DoesNotContain("FAKE-", refused.Detail);

        f.Upstream.RefuseAll = false;
        Assert.Equal(HttpStatusCode.OK, await AskGrok(http, gateway));
        Assert.Equal(SignInStatus.SignedIn, (await tile()).Status);
    }

    [Fact]
    public async Task AFakeGrokThatWritesEmptyJsonDuringTheGatewaysRefresh_DoesNotLeaveAuthJsonSignedOut()
    {
        var calls = new List<string>();
        GrokHome? home = null;
        await using var f = await GatewayFixture.StartAsync(keeper: new GrokKeeperOptions
        {
            GrokBinary = "fake-grok",
            RunGrok = args =>
            {
                lock (calls) calls.Add(string.Join(' ', args));
                File.WriteAllText(home!.AuthFile, "{}"); // what grok does when xAI refuses its refresh
                return Task.FromResult("exited 1");
            },
        });
        home = f.GrokHome;
        f.Clock.Now = DateTimeOffset.UtcNow;
        FakeSecrets.WriteGrokAuth(f.GrokHome, FakeSecrets.GrokSession1, f.Clock.Now.AddHours(1));
        var before = File.ReadAllBytes(f.GrokHome.AuthFile);
        await using var gateway = f.StartRun(579);
        using var http = ProxyClient.For(gateway);

        f.Upstream.RefuseAll = true;
        Assert.Equal(HttpStatusCode.Unauthorized, await AskGrok(http, gateway)); // starts RefreshGrokAsync(force: true)
        var result = await f.Keeper!.RefreshAsync(force: true); // waits behind (or repeats) the gateway's refresh

        Assert.True(f.Keeper.Restores >= 1);
        Assert.Equal(before, File.ReadAllBytes(f.GrokHome.AuthFile));
        Assert.Equal(FakeSecrets.GrokSession1, f.GrokHome.ReadSession()!.AccessToken);
        Assert.DoesNotContain(FakeSecrets.GrokSession1, result.ToString());
        lock (calls) Assert.All(calls, c => Assert.Equal("models", c)); // the same refusal would clear it again: no -p

        // Not signed out, but the tile still says to sign in (xAI refused this session) and does not read Signed in.
        var s = await GatewayTile(f.GrokHome, f.Host.GrokSignIn)();
        Assert.Equal(SignInStatus.NotSignedIn, s.Status);
        Assert.StartsWith(SignInCatalog.GrokNotSignedIn, s.Detail);
    }
}
