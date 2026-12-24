using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The "Grok (unified)" agent (grok 2.x) beside the 1.0.x "Grok" agent: telling the two CLIs apart, the run's
/// arguments, variables and seeded config, the refused flags and commands, the isolation from the person's own
/// folders, and the refusal of a run whose agent does not match the CLI installed. Fakes only: no grok, no network.
/// </summary>
public class GrokUnifiedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What the two CLIs print for --version on the person's computer.</summary>
    public const string UnifiedVersion = "grok 2.0.9 (a43f92cc35ed, public 1.0.100) [unified]";

    public const string LegacyVersion = "grok 1.0.100 (a43f92cc35ed) [stable]";

    // ================================================================ telling the CLIs apart

    [Theory]
    [InlineData(UnifiedVersion, GrokDetector.Unified)]
    [InlineData(UnifiedVersion + "\r\n", GrokDetector.Unified)]
    [InlineData(LegacyVersion, GrokDetector.Legacy)]
    [InlineData(LegacyVersion + "\n", GrokDetector.Legacy)]
    // No marker: the first version after "grok " decides (2.x's "public 1.0.100" is not the CLI's version).
    [InlineData("grok 2.0.9 (a43f92cc35ed, public 1.0.100)", GrokDetector.Unified)]
    [InlineData("grok 2.10.0", GrokDetector.Unified)]
    [InlineData("grok 3.0.0 (x)", GrokDetector.Unified)]
    [InlineData("grok 1.0.77 (50ca579fa996)", GrokDetector.Legacy)]
    [InlineData("grok 1.99.99", GrokDetector.Legacy)]
    // The marker wins over the version.
    [InlineData("grok 1.0.100 (x) [unified]", GrokDetector.Unified)]
    [InlineData("grok 2.0.9 (x, public 1.0.100) [stable]", GrokDetector.Legacy)]
    [InlineData("GROK 2.0.9 [UNIFIED]", GrokDetector.Unified)]
    // Not the Grok CLI's output.
    [InlineData("agent-host 2.0.9", null)]
    [InlineData("grok-cli 2.0.0", null)]
    [InlineData("grok", null)]
    [InlineData("grok (no version)", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void KindOf_TellsTheTwoClisApart(string? output, string? expected) =>
        Assert.Equal(expected, GrokDetector.KindOf(output));

    private static FakeHost WindowsGrok(string versionOutput)
    {
        // The 2.x installer copies agent-host into ~\.grok\bin as agent-host.exe and grok.exe; a 1.0.x reinstall
        // leaves agent-host.exe beside its own grok.exe.
        var f = new FakeHost(TargetOs.Windows, @"C:\Users\u")
            .File(@"C:\Users\u\.grok\bin\grok.exe", FakeHost.Pe)
            .File(@"C:\Users\u\.grok\bin\agent-host.exe", FakeHost.Pe)
            .File(@"C:\Users\u\.grok\bin\agent-host.version", "2.0.9")
            .File(@"C:\Users\u\.grok\downloads\agent-host-2.0.9-windows-x86_64.exe", FakeHost.Pe)
            .File(@"C:\Users\u\.grok\unified-install-secret", "never read")
            .File(@"C:\Users\u\.grok\agent-host\grok-mcp\mcp-auth.json", "never read")
            .Dir(@"C:\Users\u\AppData\Local\grok\git\2.47.1")
            .File(@"C:\Users\u\.grok\auth.json", SignInTests.GrokAuthJson)
            .OnPath(@"C:\Users\u\.grok\bin");
        f.Vars["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local";
        f.VersionOutput = versionOutput;
        return f;
    }

    [Fact]
    public async Task WindowsGrokExeThatIsAgentHost_IsTheUnifiedAgentsCli_AndTheLegacyAgentIsToldWhy()
    {
        var f = WindowsGrok(UnifiedVersion);

        var unified = await new GrokUnifiedDetector().DetectAsync(f.Host(), Ct);
        Assert.Equal(AgentClis.GrokUnified, unified.CliId);
        Assert.True(unified.Found);
        Assert.Equal(@"C:\Users\u\.grok\bin\grok.exe", unified.ExecutablePath);
        Assert.Equal("2.0.9", unified.Version);
        Assert.Equal(GrokDetector.Unified, unified.Variant);
        Assert.Equal(GrokUnifiedDetector.NotOnWindows, unified.WrongAgent);
        Assert.Equal([GrokUnifiedDetector.NotOnWindows], unified.Problems);
        // The bin folder is granted whole, read-only: grok.exe and agent-host.exe beside it.
        Assert.Equal([@"C:\Users\u\.grok\bin", @"C:\Users\u\AppData\Local\grok\git"], unified.ReadOnlyFolders);
        var paths = new PolicyPaths(TargetOs.Windows, @"C:\Users\u");
        Assert.Contains(unified.ReadOnlyFolders, r => paths.IsWithin(@"C:\Users\u\.grok\bin\agent-host.exe", r));
        Assert.Equal([@"C:\Users\u\.grok"], unified.ConfigFolders);
        foreach (var probe in f.Probes)
        {
            Assert.Equal(["--no-auto-update", "--version"], probe.Arguments);
            Assert.Equal("1", probe.Environment["GROK_DISABLE_AUTOUPDATER"]);
            Assert.Equal("1", probe.Environment["GROK_DISABLE_EXPERIMENTS"]);
        }
        // The install secret and the daemon's MCP sign-ins are never read; auth.json only for whether it holds a sign-in.
        Assert.DoesNotContain(f.Reads, r => r.Contains("unified-install-secret", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(f.Reads, r => r.Contains("mcp-auth.json", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(SignInStatus.SignedIn, unified.SignIn!.Status);
        Assert.Contains("xAI/Grok session", unified.SignIn.Detail);

        var legacy = await new GrokDetector().DetectAsync(WindowsGrok(UnifiedVersion).Host(), Ct);
        Assert.True(legacy.Found);
        Assert.Equal(GrokDetector.Unified, legacy.Variant);
        Assert.NotNull(legacy.WrongAgent);
        Assert.Contains("2.0.9", legacy.WrongAgent);
        Assert.Contains("needs Grok 1.0.x, but only Grok 2.x is installed on this computer", legacy.WrongAgent);
        Assert.Contains("run in a terminal: irm https://x.ai/cli/install.ps1 | iex", legacy.WrongAgent);
        Assert.Contains(legacy.WrongAgent, legacy.Problems);
        // The legacy detector still finds the program: the keeper runs the person's own grok, whichever build it is.
        Assert.Equal(@"C:\Users\u\.grok\bin\grok.exe", legacy.ExecutablePath);
    }

    [Fact]
    public async Task TheLegacyCli_IsTheGrokAgentsCli_AndTheUnifiedAgentIsToldWhy()
    {
        var legacy = await new GrokDetector().DetectAsync(WindowsGrok(LegacyVersion).Host(), Ct);
        Assert.Equal("1.0.100", legacy.Version);
        Assert.Equal(GrokDetector.Legacy, legacy.Variant);
        Assert.Null(legacy.WrongAgent);
        Assert.Empty(legacy.Problems);
        Assert.DoesNotContain("xAI/Grok session", legacy.SignIn!.Detail); // the legacy tile's words are unchanged

        var unified = await new GrokUnifiedDetector().DetectAsync(WindowsGrok(LegacyVersion).Host(), Ct);
        Assert.Equal("1.0.100", unified.Version);
        Assert.Equal(GrokDetector.Legacy, unified.Variant);
        Assert.NotNull(unified.WrongAgent);
        Assert.Contains(AgentClis.GrokUnifiedNotice, unified.WrongAgent);
        Assert.Contains(unified.WrongAgent, unified.Problems);
    }

    [Theory]
    [InlineData("﻿grok 2.0.9 (a43f92cc35ed, public 1.0.100) [unified]")]
    [InlineData("WARNING: config v9.9.9 is deprecated\r\nWARNING: grok 2.1.0 is available\r\n\r\ngrok 2.0.9 (a43f92cc35ed, public 1.0.100) [unified]\r\n")]
    public async Task A2xVersionOutput_WithABomOrWarningLinesFirst_StillNamesTheBuild_AndTheLegacyAgentIsRefused(string output)
    {
        var unified = await new GrokUnifiedDetector().DetectAsync(WindowsGrok(output).Host(), Ct);
        Assert.Equal(("2.0.9", GrokDetector.Unified), (unified.Version, unified.Variant));
        Assert.Equal([GrokUnifiedDetector.NotOnWindows], unified.Problems);

        var legacy = await new GrokDetector().DetectAsync(WindowsGrok(output).Host(), Ct);
        Assert.Equal(GrokDetector.Unified, legacy.Variant);
        Assert.NotNull(legacy.WrongAgent);
        Assert.Contains("2.0.9", legacy.WrongAgent);
        Assert.Contains(legacy.WrongAgent, legacy.Problems);
    }

    [Fact]
    public async Task AVersionOutput_WithNoGrokVersionLine_NamesNoBuild_AndSaysItDoesNotLookLikeGrok()
    {
        var found = await new GrokDetector().DetectAsync(WindowsGrok("WARNING: something\r\nnothing else 2.0.9\r\n").Host(), Ct);
        Assert.Null(found.Variant);
        Assert.Null(found.WrongAgent);
        Assert.Contains(found.Problems, p => p.Contains("does not look like xAI's Grok Build CLI", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LinuxUnifiedInstall_GrantsOnlyDownloads()
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u")
            .File("/home/u/.grok/downloads/agent-host-2.0.9-linux-x86_64", FakeHost.Elf)
            .Link("/home/u/.grok/bin/grok", "../downloads/agent-host-2.0.9-linux-x86_64")
            .File("/home/u/.grok/auth.json", SignInTests.GrokAuthJson)
            .OnPath("/home/u/.grok/bin", "/usr/bin");
        f.VersionOutput = UnifiedVersion;
        var g = await new GrokUnifiedDetector().DetectAsync(f.Host(), Ct);
        Assert.Equal("/home/u/.grok/downloads/agent-host-2.0.9-linux-x86_64", g.ExecutablePath);
        Assert.Equal(["/home/u/.grok/downloads"], g.ReadOnlyFolders);
        Assert.Null(g.WrongAgent);
    }

    [Fact]
    public async Task AFailedVersionProbe_NamesNoBuild_AndOnWindowsRefusesOnlyTheUnifiedAgent()
    {
        var f = WindowsGrok("not grok at all");
        Assert.Null((await new GrokDetector().DetectAsync(f.Host(), Ct)).WrongAgent);
        var g = await new GrokUnifiedDetector().DetectAsync(f.Host(), Ct);
        Assert.Null(g.Variant);
        Assert.Equal(GrokUnifiedDetector.NotOnWindows, g.WrongAgent);
        Assert.Contains(g.Problems, p => p.Contains("does not look like xAI's Grok Build CLI"));
    }

    [Fact]
    public void BothGrokAgentsAreDetected_AndKnownById()
    {
        Assert.Contains(CliDetectorRegistry.Default, d => d.CliId == "grok" && d is not GrokUnifiedDetector);
        Assert.Contains(CliDetectorRegistry.Default, d => d.CliId == "grok-unified" && d is GrokUnifiedDetector);
        Assert.Equal(AgentCli.GrokUnified, AgentClis.Parse("grok-unified"));
        Assert.Equal("grok-unified", AgentCli.GrokUnified.Id());
        Assert.Equal("Grok (unified)", AgentCli.GrokUnified.DisplayName());
        Assert.Equal("grok-unified", Yawble.Core.Agents.Profiles.AgentProfileStore.BuiltInName(AgentCli.GrokUnified));
        Assert.Equal("grok", Yawble.Core.Agents.Profiles.AgentProfileStore.BuiltInName(AgentCli.Grok));
        Assert.Equal(AgentClis.Ids.ToList().IndexOf("grok") + 1, AgentClis.Ids.ToList().IndexOf("grok-unified"));
        Assert.True(AgentCli.GrokUnified.IsGrok());
        Assert.True(AgentCli.Grok.IsGrok());
        Assert.False(AgentCli.Codex.IsGrok());
        Assert.Equal(["grok-4.7", "grok-4.6", "grok-4.5"], ModelCatalog.Known(AgentCli.GrokUnified));
    }

    // ================================================================ the preset

    private static RunLayout Layout(TargetOs os) => PolicyFixtures.Layout(os, AgentCli.GrokUnified);

    [Fact]
    public void TheModeIsGatewayHeld_AndBelongsToTheUnifiedAgent()
    {
        Assert.Equal(CredentialMode.GrokUnifiedGatewaySignIn, AgentPresets.HostSignInMode(AgentCli.GrokUnified));
        Assert.Equal(CredentialMode.GrokGatewaySignIn, AgentPresets.HostSignInMode(AgentCli.Grok));
        Assert.Equal(AgentCli.GrokUnified, AgentPresets.CliOf(CredentialMode.GrokUnifiedGatewaySignIn));
        Assert.True(AgentPresets.IsGatewayHeld(CredentialMode.GrokUnifiedGatewaySignIn));
        Assert.False(AgentPresets.IsHostSignIn(CredentialMode.GrokUnifiedGatewaySignIn));
        Assert.Equal(AgentPresets.SignInHeld, AgentPresets.SignInMode(CredentialMode.GrokUnifiedGatewaySignIn));
        Assert.Empty(AgentPresets.PassthroughHosts(CredentialMode.GrokUnifiedGatewaySignIn));
        // The gateway serves the same Grok host with the person's session, as for the legacy agent.
        var model = AgentPresets.Vhosts(CredentialMode.GrokUnifiedGatewaySignIn).Single(v => v.Kind == "model");
        Assert.Equivalent(AgentPresets.Vhosts(CredentialMode.GrokGatewaySignIn).Single(v => v.Kind == "model"), model, strict: true);
        Assert.Equal("grok.yawble.internal", model.Host);
        Assert.Equal("host-sign-in-held-by-gateway", model.Credential);
        Assert.Contains(Vhosts.Grok, RunGatewaySpec.VhostsFor("grok-unified", Yawble.Core.Credentials.GrokMode.Session));
        Assert.Equal(RunGatewaySpec.VhostsFor("grok", Yawble.Core.Credentials.GrokMode.Session), RunGatewaySpec.VhostsFor("grok-unified", Yawble.Core.Credentials.GrokMode.Session));
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void TheEnvironment_IsTheExternalAuthRoute_WithThe2xSwitchesOff(TargetOs os)
    {
        var env = AgentPresets.Environment(Layout(os), CredentialMode.GrokUnifiedGatewaySignIn, "run-token-x");
        Assert.Equal("0", env["GROK_CLOUD_AGENTS"]);
        Assert.Equal("0", env["GROK_CURSOR_RELAY_LOGIN"]);
        Assert.Equal("0", env["GROK_SIGN_IN_CHOOSER"]);
        Assert.Equal("1", env["GROK_DISABLE_EXPERIMENTS"]);
        Assert.Equal("1", env["GROK_DISABLE_AUTOUPDATER"]);
        Assert.Equal("grok-4.7", env["GROK_DEFAULT_MODEL"]);
        Assert.Equal("1", env[AgentPresets.GrokAuthJsonVariable]);
        Assert.EndsWith(os == TargetOs.Windows ? "yawble-grok-auth.exe" : "yawble-grok-auth", env["GROK_AUTH_PROVIDER_COMMAND"]);
        foreach (var k in new[] { "GROK_CLI_CHAT_PROXY_BASE_URL", "GROK_XAI_API_BASE_URL", "GROK_MODELS_BASE_URL" })
            Assert.Equal("http://grok.yawble.internal/v1", env[k]);
        Assert.Equal(AgentPresets.GrokHome(Layout(os)), env["GROK_HOME"]);
        // No real or placeholder key besides the provider command; no host sign-in file.
        foreach (var k in new[] { "XAI_API_KEY", "GROK_CODE_XAI_API_KEY", "GROK_AUTH", "GROK_AUTH_PATH" }) Assert.False(env.ContainsKey(k), k);
        Assert.DoesNotContain(env.Values, v => v.Contains("cursor", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("grok-4.5", AgentPresets.Environment(Layout(os), CredentialMode.GrokUnifiedGatewaySignIn, "t", "grok-4.5")["GROK_DEFAULT_MODEL"]);
    }

    [Fact]
    public void TheLegacyAgentsEnvironment_HasNoneOfThe2xVariables()
    {
        var legacy = AgentPresets.Environment(PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Grok), CredentialMode.GrokGatewaySignIn, "t", "grok-4.7");
        foreach (var k in new[] { "GROK_CLOUD_AGENTS", "GROK_CURSOR_RELAY_LOGIN", "GROK_SIGN_IN_CHOOSER", "GROK_DISABLE_EXPERIMENTS", "GROK_DEFAULT_MODEL", AgentPresets.GrokAuthJsonVariable })
            Assert.False(legacy.ContainsKey(k), k);
        var seed = Assert.Single(AgentPresets.Seeds(PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Grok), CredentialMode.GrokGatewaySignIn));
        Assert.DoesNotContain("[model.", seed.Content);
    }

    [Fact]
    public void TheArguments_AreTheLegacyOnes_WithTheModelAlwaysNamed()
    {
        var l = Layout(TargetOs.Windows);
        var argv = AgentPresets.Arguments(l, CredentialMode.GrokUnifiedGatewaySignIn, RunKind.Headless, "do it", "sess-1", null);
        Assert.Equal([AgentPresets.RunnerPath(l), .. l.CliCommand,
            "--no-auto-update", "--session-id", "sess-1", "-p", "do it", "--output-format", "json", "--always-approve", "--model", "grok-4.7"], argv);
        var withModel = AgentPresets.Arguments(l, CredentialMode.GrokUnifiedGatewaySignIn, RunKind.Headless, "do it", "sess-1", "grok-4.6");
        Assert.Equal(["--model", "grok-4.6"], withModel.TakeLast(2));
        var interactive = AgentPresets.Arguments(l, CredentialMode.GrokUnifiedGatewaySignIn, RunKind.Interactive, null, "sess-1", null);
        Assert.Equal(["--no-auto-update", "--session-id", "sess-1", "--model", "grok-4.7"], interactive.Skip(2));
        // Linux: no yawble-run in front.
        var linux = Layout(TargetOs.Linux);
        Assert.Equal(linux.CliCommand[0], AgentPresets.Arguments(linux, CredentialMode.GrokUnifiedGatewaySignIn, RunKind.Headless, "p", "s", null)[0]);
    }

    [Fact]
    public void TheSeededConfig_PointsEveryGrokModelAtTheGateway_WithTheRunTokenAsItsKey()
    {
        var l = Layout(TargetOs.Windows);
        var seed = Assert.Single(AgentPresets.Seeds(l, CredentialMode.GrokUnifiedGatewaySignIn));
        Assert.Equal(AgentPresets.Join(l, AgentPresets.GrokHome(l), "config.toml"), seed.Path);
        Assert.StartsWith($"[mcp_servers.bus]\ncommand = '{AgentPresets.BridgePath(l)}'\nargs = []\n", seed.Content);
        foreach (var model in new[] { "grok-4.7", "grok-4.6", "grok-4.5" })
            Assert.Contains($"[model.\"{model}\"]\nbase_url = \"http://grok.yawble.internal/v1\"\nenv_key = \"YAWBLE_RUN_TOKEN\"\n", seed.Content);
        Assert.Equal(3, seed.Content.Split("[model.").Length - 1);
        // Every URL in it is the gateway's.
        foreach (var url in System.Text.RegularExpressions.Regex.Matches(seed.Content, @"https?://[^""\s']+").Select(m => m.Value))
            Assert.StartsWith("http://grok.yawble.internal/", url);
    }

    // ================================================================ refused flags and commands

    public static TheoryData<string> ReservedFlags => new(
        "--yolo", "--permission-mode", "--allow", "--deny", "--sandbox", "--tools", "--disallowed-tools", "--leader", "--no-leader",
        "--add-dir", "--cwd", "-w", "--worktree", "--fork-session", "--prompt-json", "--prompt-file",
        "--always-approve", "-p", "--single", "--output-format", "--session-id", "-s", "-m", "--model", "--resume", "--mcp-config");

    [Theory]
    [MemberData(nameof(ReservedFlags))]
    public void EveryReservedFlag_IsRefused_InEachSpelling(string flag)
    {
        foreach (var custom in new[]
                 {
                     new ArgvCustomization([flag, "x"], [], []),
                     new ArgvCustomization([], ["--verbose-ish", flag + (flag.StartsWith("--") ? "=x" : "x")], []),
                 })
        {
            var problems = AgentPresets.ValidateCustomization(AgentCli.GrokUnified, custom);
            Assert.Contains(problems, p => p.Contains(flag));
        }
        Assert.True(AgentPresets.LockedFlags(AgentCli.GrokUnified).ContainsKey(flag));
    }

    [Theory]
    [InlineData("cloud", "cloud agent")]
    [InlineData("worker", "worker")]
    [InlineData("agent", "agent server")]
    [InlineData("login", "sign-in is not part of a run")]
    [InlineData("logout", "sign out")]
    [InlineData("update", "updates are yours")]
    [InlineData("team", "team settings")]
    [InlineData("automations", "schedules")]
    [InlineData("persist", "after the run")]
    [InlineData("env", "cloud environments")]
    public void EveryGrokCommand_IsRefusedAsAnArgument_WithItsReason(string command, string reason)
    {
        foreach (var custom in new[]
                 {
                     new ArgvCustomization([command], [], []),
                     new ArgvCustomization([command.ToUpperInvariant(), "--flag"], [], []),
                     new ArgvCustomization([], [command], []),
                 })
        {
            var problems = AgentPresets.CustomizationProblems(AgentCli.GrokUnified, custom);
            var p = Assert.Single(problems, p => p.Reason.Contains("grok's own"));
            Assert.Contains(reason, p.Reason);
        }
        // As a flag's attached value it is no command; the legacy agent is unchanged.
        Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.GrokUnified, new ArgvCustomization([], ["--system-prompt=" + command], [])));
        Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.Grok, new ArgvCustomization([command], [], [])));
    }

    [Fact]
    public void AllowedArguments_StayAllowed()
    {
        Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.GrokUnified,
            new ArgvCustomization(["--rules=strict"], ["--disable-web-search", "--max-turns=40"], ["--no-auto-update"])));
        // The legacy agent's locked list is unchanged: --yolo was never one of its flags.
        Assert.False(AgentPresets.LockedFlags(AgentCli.Grok).ContainsKey("--yolo"));
    }

    // ================================================================ isolation

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void TheRunReadsNoneOfThePersonsClaudeOrGrokConfig(TargetOs os)
    {
        var run = PolicyFixtures.Run(os, CredentialMode.GrokUnifiedGatewaySignIn);
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, run));
        var l = run.Layout;
        var paths = new PolicyPaths(os, l.Home);
        var env = LaunchKit.Env(compiled.Request);
        bool Inside(string path, IEnumerable<string> roots) => roots.Any(r => paths.IsWithin(path, r));
        var runFolders = new List<string> { l.Workspace, l.Tmp, l.ClonePath };
        if (run.RunTemp is { } runTemp) runFolders.Add(runTemp);

        // Every home and config variable a CLI could find the person's folders by is the run's own.
        foreach (var k in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "GROK_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "CLAUDE_CONFIG_DIR" })
            if (env.TryGetValue(k, out var v)) Assert.True(Inside(v, runFolders), $"{k}={v} is outside the run");
        Assert.Equal(AgentPresets.GrokHome(l), env["GROK_HOME"]);
        if (os == TargetOs.Windows) foreach (var k in new[] { "USERPROFILE", "APPDATA", "LOCALAPPDATA" }) Assert.True(env.ContainsKey(k), k);
        else foreach (var k in new[] { "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME" }) Assert.True(env.ContainsKey(k), k);

        // No grant reaches the person's ~/.claude, and of ~/.grok only the install folder is granted (read-only).
        var sep = os == TargetOs.Windows ? '\\' : '/';
        var personsClaude = l.Home + sep + ".claude";
        var personsGrok = l.Home + sep + ".grok";
        var fs = compiled.Request["filesystem"]!;
        List<string> List(string key) => fs[key]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        var readOnly = List("readonlyPaths");
        var readWrite = List("readwritePaths");
        foreach (var g in readOnly.Concat(readWrite))
        {
            Assert.False(paths.Overlaps(g, personsClaude), $"{g} reaches {personsClaude}");
            if (paths.Overlaps(g, personsGrok))
                Assert.Contains(g, l.CliInstall.ReadOnlyFolders);
        }
        Assert.DoesNotContain(readWrite, g => paths.Overlaps(g, personsGrok));
        // ~/.grok's config, sign-in, daemon state and install secret are denied by name.
        var denied = List("deniedPaths");
        foreach (var entry in new[] { "auth.json", "config.toml", "unified-install-secret", "agent-host" })
            Assert.Contains(personsGrok + sep + entry, denied);
    }

    [Fact]
    public void AMissingSwitch_IsCaughtByTheInvariants()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.GrokUnifiedGatewaySignIn);
        var env = new Dictionary<string, string>(AgentPresets.Environment(run.Layout, run.Credential, run.RunToken));
        Assert.Empty(SandboxRequestInvariants.CheckCredentials(env, run));
        env.Remove("GROK_CLOUD_AGENTS");
        env["GROK_SIGN_IN_CHOOSER"] = "1";
        var problems = SandboxRequestInvariants.CheckCredentials(env, run);
        Assert.Contains(problems, p => p.Contains("GROK_CLOUD_AGENTS=0"));
        Assert.Contains(problems, p => p.Contains("GROK_SIGN_IN_CHOOSER=0"));
    }

    // ================================================================ output

    [Fact]
    public void TheFinalAnswer_IsSeenOnOneLine_OrPrettyPrinted()
    {
        const string oneLine = "{\"text\":\"OK.\",\"stopReason\":\"end_turn\",\"sessionId\":\"s\",\"usage\":{\"input_tokens\":1}}\n";
        var unified = new FinalAnswer(AgentCli.GrokUnified);
        unified.Write(Encoding.UTF8.GetBytes("working...\n"));
        Assert.Null(unified.At);
        unified.Write(Encoding.UTF8.GetBytes(oneLine));
        Assert.NotNull(unified.At);
        Assert.True(FinalAnswer.Detects(AgentCli.GrokUnified));

        var pretty = new FinalAnswer(AgentCli.GrokUnified);
        pretty.Write(Encoding.UTF8.GetBytes("{\n  \"text\": \"OK.\",\n  \"stopReason\": \"end_turn\"\n}\n"));
        Assert.NotNull(pretty.At);

        // The legacy agent keeps its own rule: a one-line object is not its summary.
        var legacy = new FinalAnswer(AgentCli.Grok);
        legacy.Write(Encoding.UTF8.GetBytes(oneLine));
        Assert.Null(legacy.At);

        var output = new ConciergeOutput(AgentCli.GrokUnified);
        output.Write(Encoding.UTF8.GetBytes(oneLine));
        Assert.True(output.HasFinal);
        Assert.Equal("OK.", output.Text);
    }

    // ================================================================ the launcher

    [Fact]
    public async Task ATeamOnTheWrongGrokAgent_StopsBeforeTheRun_WithTheReason_AndTheRightOneRuns()
    {
        var root = Directory.CreateTempSubdirectory("yawble-grok2-").FullName;
        var home = Path.Combine(root, "machine", "home");
        Directory.CreateDirectory(home);
        var bin = Path.Combine(root, "host-clis", "grok");
        Directory.CreateDirectory(bin);
        var exe = Path.Combine(bin, OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        File.WriteAllText(exe, "");
        string[] config = [Path.Combine(home, ".grok")];
        var auth = Path.Combine(home, ".grok", "auth.json");
        var signedIn = new CliSignIn(SignInStatus.SignedIn, "signed in", [new CliSignInFile(auth, SignInAccess.ReadOnly, true, "Grok")],
            new Dictionary<string, string> { [SignInCatalog.GrokAuthVariable] = auth });
        // The computer has grok 2.x: the legacy agent cannot run it, the unified one can.
        var clis = new FakeCliDetector(
            TestClis.Found("claude", exe, [bin], []),
            TestClis.Found("grok", exe, [bin], config, version: "2.0.9") with { Variant = GrokDetector.Unified, WrongAgent = "The Grok CLI on this computer is 2.0.9, the unified CLI." },
            TestClis.Found("grok-unified", exe, [bin], config, version: "2.0.9") with { Variant = GrokDetector.Unified, SignIn = signedIn });
        await using var kit = await LaunchKit.StartAsync(clis: clis, credentials: new HostSignInModes());
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.AddMemberAsync("alpha", "dev3", "grok-unified", ct: Ct);

        await kit.Bus.PersonTellAsync("alpha", "dev2", "hello", ct: Ct);
        var failed = await kit.OutcomeAsync("dev2");
        Assert.Equal(MessageTypes.Failed, failed.Type);
        var reason = System.Text.Json.JsonDocument.Parse(failed.Payload).RootElement.GetProperty("reason").GetString()!;
        Assert.Contains("agent is 'Grok Build (xAI)'", reason);
        Assert.Contains("the unified CLI", reason);
        Assert.DoesNotContain(kit.Backend.Requests, r => LaunchKit.IsFor(r.Json, "dev2"));

        await kit.Bus.PersonTellAsync("alpha", "dev3", "hello", ct: Ct);
        await Wait.UntilAsync(() => kit.Backend.Requests.Any(r => LaunchKit.IsFor(r.Json, "dev3")), "dev3's run");
        var request = JsonNode.Parse(kit.Backend.Requests.First(r => LaunchKit.IsFor(r.Json, "dev3")).Json)!.AsObject();
        var env = LaunchKit.Env(request);
        Assert.Equal("0", env["GROK_CLOUD_AGENTS"]);
        Assert.Equal("grok-4.7", env["GROK_DEFAULT_MODEL"]);
        Assert.Contains("--model grok-4.7", request["process"]!["commandLine"]!.GetValue<string>());
    }
}
