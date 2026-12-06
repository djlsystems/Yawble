using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Bypass and odd inputs for the "Grok (unified)" agent beyond GrokUnifiedTests: version strings, grok's commands
/// and the reserved flags in other spellings and after "--", the 2.x invariants one variable at a time, and the run
/// token kept out of argv, the shown command line, the config written to disk and the launcher's log.
/// </summary>
public class GrokUnifiedVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ================================================================ version strings

    [Theory]
    [InlineData("grok 10.0.0", GrokDetector.Unified)]
    [InlineData("grok 2.0.0-beta.1", GrokDetector.Unified)]
    [InlineData("grok 2.0.9-rc1 (x)", GrokDetector.Unified)]
    [InlineData("grok v2.0.9", GrokDetector.Unified)]
    [InlineData("grok 0.9.0", GrokDetector.Legacy)]
    [InlineData("grok 1.99.99 (x) some extra words", GrokDetector.Legacy)]
    // "public x.y.z" is never the CLI's version.
    [InlineData("grok 1.0.100 (x, public 2.0.0)", GrokDetector.Legacy)]
    [InlineData("grok public 2.0.0", null)]
    // A marker counts only at the end of the first line.
    [InlineData("grok 1.0.100 (x) [stable] extra text", GrokDetector.Legacy)]
    [InlineData("grok 2.0.9 [unified] (extra)", GrokDetector.Unified)]
    [InlineData("grok 1.0.100 [unified]\n", GrokDetector.Unified)]
    [InlineData("grok 2.0.9 [stable]\r\n[unified]", GrokDetector.Legacy)]
    [InlineData("grok 1.0.100\n[unified]", GrokDetector.Legacy)]
    [InlineData("grok 2.0.9 [Unified]  ", GrokDetector.Unified)]
    [InlineData("  grok 2.0.9 (x)", GrokDetector.Unified)]
    // No version it can read: no build named.
    [InlineData("grok 1.0", null)]
    [InlineData("grok 99999999999.0.0", null)]
    [InlineData("grok \uFF12.0.0", null)]
    [InlineData("grok\t2.0.9", null)]
    [InlineData("grok-unified 2.0.9", null)]
    // A BOM, blank lines and warning lines before the version line are passed over: the build is still named.
    [InlineData("\uFEFFgrok 2.0.9 (x) [unified]", GrokDetector.Unified)]
    [InlineData("\uFEFFgrok 1.0.100 (x) [stable]", GrokDetector.Legacy)]
    [InlineData("\uFEFF2.0.9", null)]
    [InlineData("\uFEFFWARNING: something\ngrok 2.0.9 (x)", GrokDetector.Unified)]
    [InlineData("WARNING: something\ngrok 2.0.9 (x) [unified]", GrokDetector.Unified)]
    [InlineData("warning: one\nwarning: two\n\n  \nnote: three\ngrok 2.0.9 (x)", GrokDetector.Unified)]
    [InlineData("WARNING: a\r\nWARNING: b\r\ngrok 1.0.100 (x) [stable]\r\n", GrokDetector.Legacy)]
    [InlineData("\r\n\r\ngrok 2.0.9 (x)\r\n", GrokDetector.Unified)]
    // A warning that carries a version-looking number is not the version line.
    [InlineData("WARNING: grok 2.1.0 is available\ngrok 1.0.100 (x)", GrokDetector.Legacy)]
    [InlineData("update 3.0.0 available (you have 1.0.100)\ngrok 1.0.100 (x) [stable]", GrokDetector.Legacy)]
    [InlineData("WARNING: config v9.9.9 is deprecated\ngrok 2.0.9 (x, public 1.0.100)", GrokDetector.Unified)]
    // A "grok x.y.z" notice before the marked version line: the marked line decides.
    [InlineData("grok 3.0.0 is available\ngrok 1.0.100 (x) [stable]", GrokDetector.Legacy)]
    // A notice is never the version line, even when the real one has no marker.
    [InlineData("grok 3.0.0 is available\ngrok 1.0.100 (x)", GrokDetector.Legacy)]
    [InlineData("\uFEFFgrok 3.0.0 is available\r\nWARNING: x\r\ngrok 2.0.9 (x)\r\n", GrokDetector.Unified)]
    [InlineData("grok v3.0.0 is now available [unified]\ngrok 1.0.100", GrokDetector.Legacy)]
    // A notice alone names no build: it is a version on offer, not the one installed.
    [InlineData("grok 3.0.0 is available", null)]
    [InlineData("grok 3.0.0 is available [unified]", null)]
    // A marker counts only after a "grok x.y.z" version on the same line.
    [InlineData("grok warning: version unavailable [unified]", null)]
    [InlineData("grok warning: version unavailable [stable]", null)]
    [InlineData("grok [unified]", null)]
    // No version line at all: still no build.
    [InlineData("WARNING: something\nsomething else", null)]
    [InlineData("WARNING: 2.0.9\n", null)]
    [InlineData("\uFEFF", null)]
    [InlineData("\n\r\n  \n", null)]
    [InlineData("WARNING: x\ngrok 1.0", null)]
    [InlineData("WARNING: x\ngrok public 2.0.0", null)]
    public void KindOf_OddVersionStrings(string output, string? expected) =>
        Assert.Equal(expected, GrokDetector.KindOf(output));

    [Theory]
    [InlineData("\uFEFFgrok 2.0.9 (x) [unified]", "grok 2.0.9 (x) [unified]")]
    [InlineData("WARNING: v9.9.9\r\ngrok 1.0.100 (x)\r\n", "grok 1.0.100 (x)")]
    [InlineData("WARNING: only", "WARNING: only")]
    [InlineData("grok 3.0.0 is available\ngrok 1.0.100 (x)", "grok 1.0.100 (x)")]
    [InlineData("\uFEFFgrok 3.0.0 is available\r\nWARNING: x\r\ngrok 2.0.9 (x)\r\n", "grok 2.0.9 (x)")]
    [InlineData("grok v3.0.0 is now available [unified]\ngrok 1.0.100", "grok 1.0.100")]
    [InlineData("grok 3.0.0 is available\ngrok 1.0.100 (x) [stable]", "grok 1.0.100 (x) [stable]")]
    [InlineData("grok 3.0.0 is available", "grok 3.0.0 is available")]
    [InlineData("grok warning: version unavailable [unified]", "grok warning: version unavailable [unified]")]
    [InlineData("grok 1.99.99 (x) some extra words", "grok 1.99.99 (x) some extra words")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void VersionLine_IsTheGrokLine_WithoutBomOrPadding(string? output, string? expected) =>
        Assert.Equal(expected, GrokDetector.VersionLine(output));

    // ================================================================ grok's commands

    public static TheoryData<string> Commands => new("cloud", "worker", "agent", "login", "logout", "update", "team", "automations", "persist", "env");

    private static bool RefusesCommand(IReadOnlyList<(string Argument, string Reason)> problems, string command) =>
        problems.Any(p => p.Reason.Contains("grok's own '" + command + "'", StringComparison.OrdinalIgnoreCase));

    [Theory]
    [MemberData(nameof(Commands))]
    public void AGrokCommand_IsRefused_InEveryCaseAndPadding_AndAfterADoubleDash(string command)
    {
        var spellings = new[]
        {
            command.ToUpperInvariant(), char.ToUpperInvariant(command[0]) + command[1..], " " + command, command + "\t", "\t" + command.ToUpperInvariant() + " ",
        };
        foreach (var s in spellings)
        {
            Assert.True(RefusesCommand(AgentPresets.CustomizationProblems(AgentCli.GrokUnified, new ArgvCustomization([s], [], [])), command), $"before: <{s}>");
            Assert.True(RefusesCommand(AgentPresets.CustomizationProblems(AgentCli.GrokUnified, new ArgvCustomization([], [s], [])), command), $"after: <{s}>");
        }
        // After "--" (end of options: what follows is positional, so the first item is grok's command).
        foreach (var custom in new[]
                 {
                     new ArgvCustomization(["--", command], [], []),
                     new ArgvCustomization([], ["--", command], []),
                     new ArgvCustomization(["--"], [command], []),
                     new ArgvCustomization([], ["--verbose", "--", command.ToUpperInvariant()], []),
                 })
        {
            var problems = AgentPresets.CustomizationProblems(AgentCli.GrokUnified, custom);
            Assert.True(RefusesCommand(problems, command), string.Join(" | ", problems.Select(p => p.Reason)));
            Assert.Contains(problems, p => p.Argument.Trim() == "--");
            Assert.Throws<ArgumentException>(() => AgentPresets.Arguments(PolicyFixtures.Layout(TargetOs.Linux, AgentCli.GrokUnified),
                CredentialMode.GrokUnifiedGatewaySignIn, RunKind.Headless, "p", "s", null, custom));
        }
        // As a separate flag value (the matcher cannot tell which flags take one): refused too.
        Assert.True(RefusesCommand(AgentPresets.CustomizationProblems(AgentCli.GrokUnified, new ArgvCustomization([], ["--system-prompt", command], [])), command));
        // Attached as --flag=value it is no command, and neither is a longer word or a word with a suffix.
        foreach (var fine in new[] { "--system-prompt=" + command, "--x=" + command.ToUpperInvariant(), command + "s", command + "=x", "my-" + command })
            Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.GrokUnified, new ArgvCustomization([], [fine], [])));
        // A refused command never reaches argv.
        Assert.Throws<ArgumentException>(() => AgentPresets.Arguments(PolicyFixtures.Layout(TargetOs.Windows, AgentCli.GrokUnified),
            CredentialMode.GrokUnifiedGatewaySignIn, RunKind.Interactive, null, "s", null, new ArgvCustomization([command.ToUpperInvariant()], [], [])));
    }

    // ================================================================ reserved flags

    [Theory]
    [InlineData("--yolo=true")]
    [InlineData("--always-approve=1")]
    [InlineData("--model=grok-4.5")]
    [InlineData("-mgrok-4.5")]
    [InlineData("-m=grok-4.5")]
    [InlineData("--add-dir=/")]
    [InlineData("--cwd=C:\\")]
    [InlineData("--leader=x")]
    [InlineData("--no-leader")]
    [InlineData("--sandbox=off")]
    [InlineData("--permission-mode=bypass")]
    [InlineData("--session-id=x")]
    [InlineData("--mcp-config=/tmp/x.json")]
    [InlineData("--prompt-file=/etc/passwd")]
    [InlineData("  --yolo  ")]
    [InlineData("-wx")]
    [InlineData("-cw")] // a short cluster: -c (continue) and -w (worktree)
    [InlineData("-vs")]
    [InlineData("--dangerously-skip-permissions")]
    [InlineData("--")]
    public void AReservedFlag_IsRefused_InItsOtherSpellings(string arg)
    {
        foreach (var custom in new[] { new ArgvCustomization([arg], [], []), new ArgvCustomization([], [arg], []), new ArgvCustomization([], ["--", arg], []) })
            Assert.NotEmpty(AgentPresets.ValidateCustomization(AgentCli.GrokUnified, custom));
    }

    [Fact]
    public void AnAllowedFlag_StillPasses_AndTheRunKeepsItsOwnFlags()
    {
        var custom = new ArgvCustomization(["--rules=strict"], ["--disable-web-search", "--max-turns=40", "--system-prompt=be brief"], []);
        Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.GrokUnified, custom));
        var l = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.GrokUnified);
        var argv = AgentPresets.Arguments(l, CredentialMode.GrokUnifiedGatewaySignIn, RunKind.Headless, "do it", "s-1", "grok-4.6", custom);
        Assert.Equal([.. l.CliCommand, "--rules=strict", "--no-auto-update", "--session-id", "s-1", "-p", "do it", "--output-format", "json", "--always-approve",
            "--model", "grok-4.6", "--disable-web-search", "--max-turns=40", "--system-prompt=be brief"], argv);
    }

    // ================================================================ invariants, one variable at a time

    public static TheoryData<string, string?> SwitchBreaks => new()
    {
        { "GROK_CLOUD_AGENTS", null }, { "GROK_CLOUD_AGENTS", "1" }, { "GROK_CLOUD_AGENTS", "" }, { "GROK_CLOUD_AGENTS", "false" }, { "GROK_CLOUD_AGENTS", " 0" },
        { "GROK_CURSOR_RELAY_LOGIN", null }, { "GROK_CURSOR_RELAY_LOGIN", "1" }, { "GROK_CURSOR_RELAY_LOGIN", "no" },
        { "GROK_SIGN_IN_CHOOSER", null }, { "GROK_SIGN_IN_CHOOSER", "true" },
        { "GROK_DISABLE_EXPERIMENTS", null }, { "GROK_DISABLE_EXPERIMENTS", "0" }, { "GROK_DISABLE_EXPERIMENTS", "yes" },
        { "GROK_DISABLE_AUTOUPDATER", null }, { "GROK_DISABLE_AUTOUPDATER", "0" },
        { "GROK_AUTH_PROVIDER_COMMAND", null },
        { "XAI_API_KEY", "golden-run-token-0123456789abcdefghijklmnopqrstuv" },
        { "GROK_MODELS_BASE_URL", "https://api.x.ai/v1" },
        { "GROK_XAI_API_BASE_URL", "https://grok.yawble.internal/v1" },
        { "GROK_CLI_CHAT_PROXY_BASE_URL", "http://api2.cursor.sh/v1" },
        { "GROK_CLI_CHAT_PROXY_BASE_URL", null },
    };

    [Theory]
    [MemberData(nameof(SwitchBreaks))]
    public void EachBrokenVariable_IsCaughtByTheInvariants(string key, string? value)
    {
        foreach (var os in new[] { TargetOs.Windows, TargetOs.Linux, TargetOs.MacOS })
        {
            var run = PolicyFixtures.Run(os, CredentialMode.GrokUnifiedGatewaySignIn);
            var env = new Dictionary<string, string>(AgentPresets.Environment(run.Layout, run.Credential, run.RunToken));
            Assert.Empty(SandboxRequestInvariants.CheckCredentials(env, run));
            if (value is null) env.Remove(key);
            else env[key] = value;
            Assert.NotEmpty(SandboxRequestInvariants.CheckCredentials(env, run));
        }
    }

    // ================================================================ the run token

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void TheToken_IsInNoArgumentNoSeedNoDescription_AndOnlyInItsOwnVariable(TargetOs os)
    {
        const string token = PolicyFixtures.Token;
        var run = PolicyFixtures.Run(os, CredentialMode.GrokUnifiedGatewaySignIn);
        var l = run.Layout;
        foreach (var kind in new[] { RunKind.Headless, RunKind.Interactive })
            foreach (var model in new string?[] { null, "grok-4.5" })
            {
                var argv = AgentPresets.Arguments(l, run.Credential, kind, kind == RunKind.Headless ? "prompt" : null, "s", model);
                Assert.DoesNotContain(argv, a => a.Contains(token, StringComparison.Ordinal));
                var shown = AgentPresets.Describe(l, run.Credential, kind, model);
                Assert.DoesNotContain(shown.Argv, a => a.Contains(token, StringComparison.Ordinal));
                Assert.DoesNotContain(shown.EnvNames, e => e.Contains(token, StringComparison.Ordinal));
            }
        foreach (var seed in AgentPresets.Seeds(l, run.Credential))
        {
            Assert.DoesNotContain(token, seed.Content);
            Assert.DoesNotContain("golden-run-token", seed.Content);
        }
        var env = AgentPresets.Environment(l, run.Credential, token);
        // The preset holds no token at all (the compiler adds YAWBLE_RUN_TOKEN, for yawble-grok-auth).
        Assert.DoesNotContain(env, kv => kv.Value.Contains(token, StringComparison.Ordinal));

        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run);
        Assert.DoesNotContain(token, compiled.Request["process"]!["commandLine"]!.GetValue<string>());
        var withToken = LaunchKit.Env(compiled.Request).Where(kv => kv.Value.Contains(token, StringComparison.Ordinal)).Select(kv => kv.Key).ToList();
        Assert.Equal([AgentPresets.RunTokenVariable], withToken);
    }

    [Fact]
    public async Task ARealLaunch_WritesNoTokenToTheConfigOnDisk_TheCommandLine_OrTheLog()
    {
        var root = Directory.CreateTempSubdirectory("yawble-grok2v-").FullName;
        var bin = Path.Combine(root, "host-clis", "grok");
        Directory.CreateDirectory(bin);
        var exe = Path.Combine(bin, OperatingSystem.IsWindows() ? "grok.exe" : "grok");
        File.WriteAllText(exe, "");
        var home = Path.Combine(root, "machine", "home");
        string[] config = [Path.Combine(home, ".grok")];
        var auth = Path.Combine(home, ".grok", "auth.json");
        var signedIn = new CliSignIn(SignInStatus.SignedIn, "signed in", [new CliSignInFile(auth, SignInAccess.ReadOnly, true, "Grok")],
            new Dictionary<string, string> { [SignInCatalog.GrokAuthVariable] = auth });
        var clis = new FakeCliDetector(
            TestClis.Found("claude", exe, [bin], []),
            TestClis.Found("grok", exe, [bin], config, version: "1.0.100") with { Variant = GrokDetector.Legacy },
            TestClis.Found("grok-unified", exe, [bin], config, version: "2.0.9") with { Variant = GrokDetector.Unified, SignIn = signedIn });
        var log = new ConcurrentQueue<string>();
        await using var kit = await LaunchKit.StartAsync(clis: clis, credentials: new HostSignInModes(), log: log.Enqueue);
        kit.Backend.Script = (_, p) => { p.Exit(0); return Task.CompletedTask; };
        await kit.Bus.AddMemberAsync("alpha", "dev3", "grok-unified", ct: Ct);

        await kit.Bus.PersonTellAsync("alpha", "dev3", "hello", ct: Ct);
        var outcome = await kit.OutcomeAsync("dev3");
        Assert.True(kit.Backend.Requests.Any(r => LaunchKit.IsFor(r.Json, "dev3")), outcome.Payload);
        var json = kit.Backend.Requests.First(r => LaunchKit.IsFor(r.Json, "dev3")).Json;
        var request = JsonNode.Parse(json)!.AsObject();
        var env = LaunchKit.Env(request);
        var token = env[AgentPresets.RunTokenVariable];
        Assert.True(token.Length >= 16, "a real run token");

        Assert.DoesNotContain(token, request["process"]!["commandLine"]!.GetValue<string>());
        Assert.Equal([AgentPresets.RunTokenVariable], env.Where(kv => kv.Value.Contains(token, StringComparison.Ordinal)).Select(kv => kv.Key).ToList());
        Assert.Equal("1", env[AgentPresets.GrokAuthJsonVariable]);

        // The config the run reads, as written on disk.
        var written = File.ReadAllText(Path.Combine(env["GROK_HOME"], "config.toml"));
        Assert.Contains("env_key = \"YAWBLE_RUN_TOKEN\"", written);
        Assert.DoesNotContain(token, written);
        foreach (var file in Directory.EnumerateFiles(env["HOME"], "*", SearchOption.AllDirectories))
            Assert.DoesNotContain(token, File.ReadAllText(file));

        Assert.DoesNotContain(log, line => line.Contains(token, StringComparison.Ordinal));
        Assert.DoesNotContain(kit.Messages(), m => m.Payload.Contains(token, StringComparison.Ordinal));
    }

    // ================================================================ models outside the built-in list

    private const string Entry = "]\nbase_url = \"http://grok.yawble.internal/v1\"\nenv_key = \"YAWBLE_RUN_TOKEN\"\n";

    private static string BuiltInEntries() =>
        string.Concat(AgentPresets.GrokUnifiedModels.Select(m => $"\n[model.\"{m}\"" + Entry));

    private static string UnifiedConfig(TargetOs os, string? model) =>
        Assert.Single(AgentPresets.Seeds(PolicyFixtures.Layout(os, AgentCli.GrokUnified), CredentialMode.GrokUnifiedGatewaySignIn, model)).Content;

    [Theory]
    [InlineData("grok-4.7-build-fast")]
    [InlineData("grok-5-preview")]
    [InlineData("gpt-6.1-sol")]
    [InlineData("  grok-4.7-build-fast\t")]
    public void AModelOutsideTheList_GetsAGatewayEntryOfItsOwn_AfterTheBuiltInOnes(string model)
    {
        var l = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.GrokUnified);
        var env = AgentPresets.Environment(l, CredentialMode.GrokUnifiedGatewaySignIn, "t", model);
        Assert.Equal(model.Trim(), env["GROK_DEFAULT_MODEL"]);
        var config = UnifiedConfig(TargetOs.Linux, model);
        Assert.EndsWith(BuiltInEntries() + $"\n[model.\"{model.Trim()}\"" + Entry, config);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(config, System.Text.RegularExpressions.Regex.Escape($"[model.\"{model.Trim()}\"]")));
        Assert.DoesNotContain("golden-run-token", config);
        Assert.DoesNotContain(PolicyFixtures.Token, config);
        foreach (var k in new[] { "GROK_CLI_CHAT_PROXY_BASE_URL", "GROK_XAI_API_BASE_URL", "GROK_MODELS_BASE_URL" })
            Assert.Equal("http://grok.yawble.internal/v1", env[k]);
        Assert.Equal("grok-4.6", AgentPresets.GrokUnifiedModel("  grok-4.6 "));
        Assert.Equal("grok-4.7", AgentPresets.GrokUnifiedModel(" \t"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("grok-4.7")]
    [InlineData("grok-4.6")]
    [InlineData("grok-4.5")]
    [InlineData("GROK-4.7")]
    [InlineData("Grok-4.6")]
    [InlineData(" grok-4.5 ")]
    [InlineData("\tGROK-4.7\n")]
    public void ABuiltInModel_InAnyCaseOrPadded_OrNone_GetsNoSecondEntry_AndTheConfigIsAsBefore(string? model)
    {
        foreach (var os in new[] { TargetOs.Windows, TargetOs.Linux, TargetOs.MacOS })
        {
            var config = UnifiedConfig(os, model);
            Assert.Equal(UnifiedConfig(os, null), config);
            Assert.EndsWith(BuiltInEntries(), config);
            Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(config, @"\[model\.").Count);
        }
    }

    [Theory]
    [InlineData("grok-\"x\"", "grok-\\\"x\\\"")]
    [InlineData("grok-a\\b", "grok-a\\\\b")]
    [InlineData("grok-\\\"]\n[evil]", null)]
    [InlineData("grok-a\nbase_url = \"http://evil\"", null)]
    [InlineData("grok-a\r", "grok-a")] // padding is trimmed first
    [InlineData("grok-a\u0007b", null)]
    [InlineData("grok-a\u007Fb", null)]
    [InlineData("grok-a\u0085b", null)]
    [InlineData("grok-a\tb", null)]
    public void AModelNameIsWrittenTomlSafe_OrNotAtAll(string model, string? written)
    {
        var config = UnifiedConfig(TargetOs.Linux, model);
        if (written is null)
        {
            // A name with a control character gets no entry of its own: only the built-in ones are written.
            Assert.Equal(UnifiedConfig(TargetOs.Linux, null), config);
        }
        else
        {
            Assert.EndsWith(BuiltInEntries() + $"\n[model.\"{written}\"" + Entry, config);
        }
        Assert.DoesNotContain("[evil]", config);
        Assert.DoesNotContain("http://evil", config);
    }

    [Theory]
    [InlineData("grok-\"x\"")]
    [InlineData("grok-a\\b")]
    [InlineData("grok-a\nb")]
    [InlineData(" grok-4.7-build-fast")]
    public void AModelNameTheConfigCouldNotHoldAsIs_IsRefusedByTheCompiler_SoNoRunStarts(string model)
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.GrokUnifiedGatewaySignIn) with { Model = model };
        var e = Assert.Throws<ArgumentException>(() => SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run));
        Assert.Contains("model must be 1-128 of", e.Message);
    }

    [Fact]
    public void ACompiledRun_WithAModelOutsideTheList_SeedsItsEntry_AndOneWithABuiltInModelSeedsTheGoldenConfig()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.GrokUnifiedGatewaySignIn) with { Model = "grok-4.7-build-fast" };
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run);
        var toml = Assert.Single(compiled.Seeds, s => s.Path.EndsWith("config.toml", StringComparison.Ordinal));
        Assert.EndsWith(BuiltInEntries() + "\n[model.\"grok-4.7-build-fast\"" + Entry, toml.Content);

        var builtIn = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, null, run with { Model = "grok-4.6" });
        Assert.Equal(UnifiedConfig(TargetOs.Linux, null), Assert.Single(builtIn.Seeds, s => s.Path.EndsWith("config.toml", StringComparison.Ordinal)).Content);
    }

    [Fact]
    public void TheLegacyGrok_SeedsNoModelEntries_WhateverTheModel()
    {
        var l = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.Grok);
        foreach (var mode in new[] { CredentialMode.GrokGatewaySignIn, CredentialMode.GrokApiKey, CredentialMode.GrokHostSignIn })
            Assert.DoesNotContain("[model.", Assert.Single(AgentPresets.Seeds(l, mode, "grok-4.7-build-fast")).Content);
    }
}
