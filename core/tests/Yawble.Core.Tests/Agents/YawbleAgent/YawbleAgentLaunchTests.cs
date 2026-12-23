using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Gateway;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// The contract the rest of the app builds on (id, display name, its place in the list) and how a Yawble Agent member is
/// launched: headless (-p, stream-json, --yolo, the bus by --mcp-config, its own session id, the model) and in the
/// terminal (a positional prompt), its run environment (YAWBLE_AGENT_HOME in the app's folder of the workspace, its update
/// check off, its model calls to the gateway's model host with the run token as its key), the seeded MCP file, a gateway
/// with the bus and that model host, and the locked flags and commands a custom agent cannot
/// use. Compiled into a real sandbox request on Windows, Linux and macOS.
/// </summary>
public class YawbleAgentLaunchTests
{
    private const CredentialMode Mode = CredentialMode.YawbleAgentGatewayModel;

    [Fact]
    public void TheContract_IdDisplayNameAndPlace()
    {
        Assert.Equal("yawble-agent", AgentClis.YawbleAgent);
        Assert.Equal("yawble-agent", AgentCli.YawbleAgent.Id());
        Assert.Equal("Yawble Agent", AgentCli.YawbleAgent.DisplayName());
        Assert.Equal(["claude", "grok", "grok-unified", "codex", "copilot", "antigravity", "yawble-agent"], AgentClis.Ids);
        foreach (var spelled in new[] { "yawble-agent", "YAWBLE-AGENT", "Yawble-Agent", "  yawble-agent ", "\tYawble-AGENT\n" })
            Assert.Equal(AgentCli.YawbleAgent, AgentClis.Parse(spelled));
        foreach (var wrong in new[] { "yawble", "yawble_agent", "yawbleagent", "yawble agent", "yawble-agent2" })
            Assert.Throws<ArgumentException>(() => AgentClis.Parse(wrong));
        Assert.False(AgentCli.YawbleAgent.IsGrok());
        Assert.Equal(AgentCli.YawbleAgent, Yawble.Core.Agents.Profiles.AgentProfileStore.BuiltIn("Yawble-Agent"));
    }

    [Fact]
    public void ItsCredentialMode_IsItsOwn_HoldsNoSignIn_AndItsModelGoesThroughTheGateway()
    {
        Assert.Equal(Mode, AgentPresets.HostSignInMode(AgentCli.YawbleAgent));
        Assert.Equal(AgentCli.YawbleAgent, AgentPresets.CliOf(Mode));
        Assert.False(AgentPresets.IsHostSignIn(Mode));
        Assert.False(AgentPresets.IsGatewayHeld(Mode));
        Assert.False(AgentPresets.NeedsHostSignIn(Mode));
        Assert.Equal(AgentPresets.SignInHeld, AgentPresets.SignInMode(Mode));
        Assert.Empty(AgentPresets.PassthroughHosts(Mode));
        Assert.Empty(AgentPresets.NeverConnectHosts(Mode));
        // The gateway serves the bus and its own model host (never Claude's, which unknown CLIs get), POST /chat/completions only.
        var vhosts = AgentPresets.Vhosts(Mode);
        Assert.Equal([(AgentPresets.BusHost, "bus"), ("yawble-agent.yawble.internal", "model")], vhosts.Select(v => (v.Host, v.Kind)));
        Assert.Equal(["POST /chat/completions"], vhosts[1].AllowedPaths);
        Assert.Equal(["yawble-agent.yawble.internal"], RunGatewaySpec.VhostsFor("yawble-agent", default));
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void Headless_IsPrintStreamJsonYoloWithTheBus_ThePromptLast(TargetOs os)
    {
        var l = PolicyFixtures.Layout(os, AgentCli.YawbleAgent);
        var argv = AgentPresets.Arguments(l, Mode, RunKind.Headless, "do the card", "s-1", "team-coder");
        Assert.Equal(
        [
            l.CliPath, "--yolo", "--no-update-check", "--mcp-config", AgentPresets.McpConfigPath(l), "--session-id", "s-1",
            "--model", "team-coder", "--output-format", "stream-json", "-p", "do the card",
        ], argv);
        Assert.DoesNotContain("--resume", argv);
        // No model: no --model (the CLI's own default).
        Assert.DoesNotContain("--model", AgentPresets.Arguments(l, Mode, RunKind.Headless, "p", "s-1", null));
        Assert.Throws<ArgumentException>(() => AgentPresets.Arguments(l, Mode, RunKind.Headless, null, "s-1", null));
    }

    [Fact]
    public void Interactive_IsItsTerminalUi_WithAPositionalPrompt_AndTheSameBusAndApprovals()
    {
        var l = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.YawbleAgent);
        var argv = AgentPresets.Arguments(l, Mode, RunKind.Interactive, "start here", "s-1", null);
        Assert.Equal([l.CliPath, "--yolo", "--no-update-check", "--mcp-config", AgentPresets.McpConfigPath(l), "--session-id", "s-1", "start here"], argv);
        Assert.DoesNotContain("-p", argv);
        Assert.DoesNotContain("--output-format", argv);
        Assert.Equal(argv.Take(argv.Count - 1), AgentPresets.Arguments(l, Mode, RunKind.Interactive, null, "s-1", null));
        Assert.Equal(argv.Take(argv.Count - 1), AgentPresets.Arguments(l, Mode, RunKind.Interactive, "  ", "s-1", null));
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void TheRunEnvironment_IsItsOwnHome_NoUpdateCheck_AndTheGatewaysModelHostWithThePlaceholder(TargetOs os)
    {
        var l = PolicyFixtures.Layout(os, AgentCli.YawbleAgent);
        var env = AgentPresets.Environment(l, Mode, "run-token-xyz");
        var sep = os == TargetOs.Windows ? "\\" : "/";
        Assert.Equal(new Dictionary<string, string>
        {
            ["YAWBLE_AGENT_HOME"] = l.Workspace + sep + ".yawble" + sep + "agent",
            ["YAWBLE_AGENT_NO_UPDATE"] = "1",
            ["YAWBLE_AGENT_GATEWAY_URL"] = "http://yawble-agent.yawble.internal",
            ["YAWBLE_AGENT_GATEWAY_TOKEN"] = "run-token-xyz",
            // No model named: its own default deployment (it does not start without one).
            ["YAWBLE_AGENT_MODEL"] = "gpt-5.4-mini",
        }, env);
        Assert.Equal("team-coder", AgentPresets.Environment(l, Mode, "t", "  team-coder ")["YAWBLE_AGENT_MODEL"]);
        // The run token only in the token variable.
        Assert.Equal(["YAWBLE_AGENT_GATEWAY_TOKEN"], env.Where(e => e.Value.Contains("run-token-xyz", StringComparison.Ordinal)).Select(e => e.Key));
        Assert.Contains("YAWBLE_AGENT_GATEWAY_TOKEN", AgentPresets.CredentialVariables);
        // The retired endpoint and key variables are never set, and stay reserved credential names.
        foreach (var retired in new[] { "YAWBLE_AGENT_BASE_URL", "YAWBLE_AGENT_API_KEY", "YAWBLE_AGENT_AUTH_MODE" })
        {
            Assert.DoesNotContain(retired, env.Keys);
            Assert.Contains(retired, AgentPresets.YawbleAgentNeverVariables);
        }
        Assert.Contains("YAWBLE_AGENT_API_KEY", AgentPresets.CredentialVariables);
        Assert.Equal(["YAWBLE_AGENT_GATEWAY_TOKEN", "YAWBLE_AGENT_GATEWAY_URL", "YAWBLE_AGENT_HOME", "YAWBLE_AGENT_MODEL", "YAWBLE_AGENT_NO_UPDATE"],
            AgentPresets.Describe(l, Mode, RunKind.Headless, null).EnvNames);
        // Never a seed in its home: no config.json with a key, no Yawble Cloud sign-in.
        Assert.DoesNotContain(AgentPresets.Seeds(l, Mode), s => s.Path.StartsWith(AgentPresets.YawbleAgentHome(l), StringComparison.Ordinal));
        Assert.Equal(AgentPresets.YawbleAgentHome(l) + sep + "cloud-token.json", AgentPresets.YawbleAgentCloudTokenFile(l));
    }

    [Fact]
    public void TheSeed_IsTheBusMcpFile_InClaudesFormat_StdioOnly()
    {
        var l = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.YawbleAgent);
        var seed = Assert.Single(AgentPresets.Seeds(l, Mode));
        Assert.Equal(AgentPresets.McpConfigPath(l), seed.Path);
        var bus = JsonNode.Parse(seed.Content)!["mcpServers"]!.AsObject();
        Assert.Equal(["bus"], bus.Select(p => p.Key));
        Assert.Equal("stdio", bus["bus"]!["type"]!.GetValue<string>());
        Assert.Equal(AgentPresets.BridgePath(l), bus["bus"]!["command"]!.GetValue<string>());
        Assert.Empty(bus["bus"]!["args"]!.AsArray());
        Assert.Null(bus["bus"]!["env"]); // it passes its own environment (run token, proxy) to the server
    }

    [Fact]
    public void TheShownCommandLine_HasPlaceholders_AndTheLockedGroupsSayWhy()
    {
        var l = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.YawbleAgent);
        var shown = AgentPresets.Describe(l, Mode, RunKind.Headless, null);
        Assert.Contains("<workspace>/.yawble/mcp.json", shown.Argv);
        Assert.Contains("<session id>", shown.Argv);
        Assert.Equal("<prompt>", shown.Argv[^1]);
        var groups = AgentPresets.DescribeGroups(l, Mode, RunKind.Headless, null).Groups;
        Assert.Equal("permissions are handled by the sandbox", groups.Single(g => g.Tokens[0] == "--yolo").Reason);
        Assert.Equal("the agent's tools (the bus) come through it", groups.Single(g => g.Tokens[0] == "--mcp-config").Reason);
        Assert.False(groups.Single(g => g.Tokens[0] == "--no-update-check").Locked);
        Assert.True(groups.Single(g => g.Tokens[0] == "-p").Tail);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("LOGOUT")]
    [InlineData(" update ")]
    [InlineData("config")]
    [InlineData("models")]
    [InlineData("usage")]
    [InlineData("balance")]
    [InlineData("help")]
    [InlineData("completion")]
    public void ACustomAgent_CannotNameOneOfItsCommands_InEitherList(string command)
    {
        foreach (var (before, after) in new[] { (new[] { command }, Array.Empty<string>()), ([], new[] { "--max-turns=5", command }) })
        {
            var problem = Assert.Single(AgentPresets.ValidateCustomization(AgentCli.YawbleAgent, new ArgvCustomization(before, after, [])));
            Assert.Contains($"yawble-agent's own '{command.Trim()}' command", problem);
        }
        // Another CLI's custom agent may pass the same word (it is not that CLI's command).
        Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.Claude, new ArgvCustomization([], ["--append-system-prompt", command], [])));
    }

    [Fact]
    public void ACustomAgent_MayRemoveTheUpdateCheck_ButNotALockedFlag()
    {
        var l = PolicyFixtures.Layout(TargetOs.Linux, AgentCli.YawbleAgent);
        var argv = AgentPresets.Arguments(l, Mode, RunKind.Headless, "p", "s", null, new ArgvCustomization(["--max-turns", "40"], [], ["--no-update-check"]));
        Assert.DoesNotContain("--no-update-check", argv);
        Assert.Equal(["--max-turns", "40"], argv.Skip(1).Take(2));
        Assert.Equal("p", argv[^1]);
        foreach (var locked in new[] { "--yolo", "--mcp-config", "--output-format", "--session-id", "-p" })
            Assert.Contains(AgentPresets.ValidateCustomization(AgentCli.YawbleAgent, new ArgvCustomization([], [], [locked])), p => p.Contains("cannot be removed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--MODEL", "--model")]
    [InlineData("--Model", "--model")]
    [InlineData("--Yolo", "--yolo")]
    [InlineData("--MCP-Config", "--mcp-config")]
    [InlineData("--Output-Format", "--output-format")]
    [InlineData("--Print", "--print")]
    [InlineData("--Session-Id", "--session-id")]
    [InlineData("--RESUME", "--resume")]
    public void ALockedLongFlag_InAnotherLetterCase_IsRefusedLikeItsLowercase(string flag, string lower)
    {
        var why = AgentPresets.LockedFlags(AgentCli.YawbleAgent)[lower];
        foreach (var c in new[]
                 {
                     new ArgvCustomization([flag + "=override"], [], []),
                     new ArgvCustomization([flag, "override"], [], []),
                     new ArgvCustomization([], ["--max-turns=5", " " + flag + "=x "], []),
                     new ArgvCustomization([], [flag, "x"], []),
                 })
        {
            var problem = Assert.Single(AgentPresets.ValidateCustomization(AgentCli.YawbleAgent, c));
            Assert.Contains(flag, problem, StringComparison.Ordinal);
            Assert.Contains(why, problem, StringComparison.Ordinal);
        }
        Assert.Contains(AgentPresets.ValidateCustomization(AgentCli.YawbleAgent, new ArgvCustomization([], [], [flag])),
            p => p.Contains("cannot be removed", StringComparison.Ordinal));
    }

    [Fact]
    public void LetterCaseFolding_IsYawbleAgentsLongFlagsOnly()
    {
        // A short flag keeps its case: -P is not -p.
        Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.YawbleAgent, new ArgvCustomization(["-P", "x"], [], [])));
        Assert.NotEmpty(AgentPresets.ValidateCustomization(AgentCli.YawbleAgent, new ArgvCustomization(["-p", "x"], [], [])));
        // Another CLI's matching is unchanged: Claude's --MODEL is not its locked --model.
        Assert.Empty(AgentPresets.ValidateCustomization(AgentCli.Claude, new ArgvCustomization(["--MODEL=override"], [], [])));
        Assert.NotEmpty(AgentPresets.ValidateCustomization(AgentCli.Claude, new ArgvCustomization(["--model=override"], [], [])));
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void TheCompiledRequest_PassesTheInvariants_AndCarriesTheArgvAndEnv(TargetOs os)
    {
        foreach (var kind in new[] { RunKind.Headless, RunKind.Interactive })
        {
            var run = PolicyFixtures.Run(os, Mode, kind);
            var c = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run);
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
            Assert.Equal(AgentPresets.Arguments(run.Layout, Mode, kind, run.Prompt, run.SessionId, null), c.Argv);
            var env = ((JsonArray)c.Request["process"]!["env"]!).Select(n => n!.GetValue<string>()).ToList();
            Assert.Contains("YAWBLE_AGENT_NO_UPDATE=1", env);
            Assert.Contains(env, e => e.StartsWith("YAWBLE_AGENT_HOME=", StringComparison.Ordinal));
            Assert.DoesNotContain(env, e => e.StartsWith("CLAUDE_", StringComparison.Ordinal) || e.StartsWith("ANTHROPIC_", StringComparison.Ordinal)
                || e.StartsWith("GROK_", StringComparison.Ordinal) || e.StartsWith("XAI_", StringComparison.Ordinal));
            Assert.Equal(AgentPresets.Seeds(run.Layout, Mode), c.Seeds);
            // The person's own ~/.yawble-agent (its config, key and sessions) is denied to the run.
            Assert.Contains(run.Layout.CliInstall.ConfigDenied, d => d.EndsWith(".yawble-agent", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("YAWBLE_AGENT_HOME", null)]
    [InlineData("YAWBLE_AGENT_HOME", "elsewhere")]
    [InlineData("YAWBLE_AGENT_NO_UPDATE", null)]
    [InlineData("YAWBLE_AGENT_NO_UPDATE", "0")]
    [InlineData("YAWBLE_AGENT_NO_UPDATE", "true")]
    [InlineData("YAWBLE_AGENT_GATEWAY_URL", null)]
    [InlineData("YAWBLE_AGENT_GATEWAY_URL", "https://foundry-fake.services.ai.azure.com/openai/v1")]
    [InlineData("YAWBLE_AGENT_GATEWAY_URL", "http://YAWBLE-AGENT.yawble.internal.evil")]
    [InlineData("YAWBLE_AGENT_GATEWAY_URL", "http://127.0.0.1:8080")]
    [InlineData("YAWBLE_AGENT_GATEWAY_TOKEN", null)]
    [InlineData("YAWBLE_AGENT_GATEWAY_TOKEN", "FAKE-real-looking-key-0000")]
    // The retired variables, even pointing where the new ones do.
    [InlineData("YAWBLE_AGENT_BASE_URL", "http://yawble-agent.yawble.internal")]
    [InlineData("YAWBLE_AGENT_API_KEY", "FAKE-real-looking-key-0000")]
    [InlineData("YAWBLE_AGENT_AUTH_MODE", "bearer")]
    [InlineData("YAWBLE_AGENT_MODEL", null)]
    [InlineData("YAWBLE_AGENT_CLOUD_SITE", "https://cloud.yawble.ai")]
    [InlineData("YAWBLE_AGENT_BRAVE_API_KEY", "FAKE-brave-0000")]
    public void ARequestWithoutItsOwnHomeOrWithTheUpdateCheckOn_OrItsModelOffTheGateway_IsRefused(string key, string? value)
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, Mode);
        var c = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run);
        Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        var request = (JsonObject)c.Request.DeepClone();
        var env = ((JsonArray)request["process"]!["env"]!).Select(n => n!.GetValue<string>()).Where(e => !e.StartsWith(key + "=", StringComparison.Ordinal)).ToList();
        if (value is not null) env.Add(key == "YAWBLE_AGENT_HOME" ? $"{key}=/home/alice/.yawble-agent" : $"{key}={value}");
        request["process"]!["env"] = new JsonArray(env.Select(e => (JsonNode?)e).ToArray());
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains(key, StringComparison.Ordinal));
    }

    private const string PolicyInstance = "inst_Q1w2E3r4";

    /// <summary>A policy as the store makes it: the agent keys, and a desktop key the file must never carry.</summary>
    private static YawbleAgentPolicyFile APolicy()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-agentpolicy-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        var store = new Yawble.Core.Link.ComputerPolicyStore(dir, () => PolicyInstance);
        store.Save(new Yawble.Core.Link.AppliedComputerPolicy
        {
            InstanceId = PolicyInstance, Org = "org_A1b2C3d4", OrgName = "Acme", Version = 8, Issued = "2026-12-08T12:00:00.0000000Z",
            Settings = new JsonObject
            {
                ["agent.noYolo"] = true, ["agent.allowedModels"] = new JsonArray("gpt-5.4-mini"), ["desktop.orgActionsLock"] = "run_and_tell",
            },
        });
        return store.AgentFile()!;
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void WithAComputerPolicy_TheRunGetsItsFileAndTheInstanceId_AndWithoutOneNeither(TargetOs os)
    {
        var l = PolicyFixtures.Layout(os, AgentCli.YawbleAgent);
        var policy = APolicy();
        var sep = os == TargetOs.Windows ? "\\" : "/";
        var env = AgentPresets.Environment(l, Mode, "t", null, policy);
        Assert.Equal(l.Workspace + sep + ".yawble" + sep + "agent-policy.json", env["YAWBLE_AGENT_POLICY"]);
        Assert.Equal(AgentPresets.YawbleAgentPolicyPath(l), env["YAWBLE_AGENT_POLICY"]);
        Assert.Equal(PolicyInstance, env["YAWBLE_INSTANCE_ID"]);
        // Its file is seeded with the policy's content: the agent.* keys only.
        var seeds = AgentPresets.Seeds(l, Mode, null, policy);
        Assert.Equal([AgentPresets.McpConfigPath(l), AgentPresets.YawbleAgentPolicyPath(l)], seeds.Select(s => s.Path));
        var body = JsonNode.Parse(seeds[1].Content)!.AsObject();
        Assert.Equal(["agent.noYolo", "agent.allowedModels"], body["settings"]!.AsObject().Select(k => k.Key));
        Assert.DoesNotContain("desktop.", seeds[1].Content);
        Assert.Equal((8, true, PolicyInstance), ((int)body["version"]!, (bool)body["managed"]!, (string)body["instanceId"]!));

        // No policy: neither variable, and no file.
        var none = AgentPresets.Environment(l, Mode, "t");
        Assert.DoesNotContain("YAWBLE_AGENT_POLICY", none.Keys);
        Assert.DoesNotContain("YAWBLE_INSTANCE_ID", none.Keys);
        Assert.Single(AgentPresets.Seeds(l, Mode));
        // Another CLI never gets them, policy or not.
        var claude = PolicyFixtures.Layout(os, AgentCli.Claude);
        var claudeEnv = AgentPresets.Environment(claude, CredentialMode.ClaudeSubscription, "t", null, policy);
        Assert.DoesNotContain("YAWBLE_AGENT_POLICY", claudeEnv.Keys);
        Assert.DoesNotContain("YAWBLE_INSTANCE_ID", claudeEnv.Keys);
        Assert.DoesNotContain(AgentPresets.Seeds(claude, CredentialMode.ClaudeSubscription, null, policy), s => s.Path.EndsWith("agent-policy.json", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(TargetOs.Windows)]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void TheCompiledRequest_WithAComputerPolicy_PassesTheInvariants_AndCarriesTheVariablesAndTheFile(TargetOs os)
    {
        var policy = APolicy();
        var run = PolicyFixtures.Run(os, Mode) with { YawbleAgentPolicy = policy };
        var c = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run);
        Assert.Empty(SandboxRequestInvariants.Check(c, run));
        var env = ((JsonArray)c.Request["process"]!["env"]!).Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains("YAWBLE_AGENT_POLICY=" + AgentPresets.YawbleAgentPolicyPath(run.Layout), env);
        Assert.Contains("YAWBLE_INSTANCE_ID=" + PolicyInstance, env);
        Assert.Equal(policy.Content, c.Seeds.Single(s => s.Path == AgentPresets.YawbleAgentPolicyPath(run.Layout)).Content);

        var plain = PolicyFixtures.Run(os, Mode);
        var p = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, plain);
        Assert.Empty(SandboxRequestInvariants.Check(p, plain));
        var plainEnv = ((JsonArray)p.Request["process"]!["env"]!).Select(n => n!.GetValue<string>()).ToList();
        Assert.DoesNotContain(plainEnv, e => e.StartsWith("YAWBLE_AGENT_POLICY=", StringComparison.Ordinal) || e.StartsWith("YAWBLE_INSTANCE_ID=", StringComparison.Ordinal));
        Assert.DoesNotContain(p.Seeds, s => s.Path == AgentPresets.YawbleAgentPolicyPath(plain.Layout));
    }

    [Theory]
    [InlineData(true, "YAWBLE_AGENT_POLICY", null)]
    [InlineData(true, "YAWBLE_AGENT_POLICY", "/home/alice/policy.json")]
    [InlineData(true, "YAWBLE_INSTANCE_ID", null)]
    [InlineData(true, "YAWBLE_INSTANCE_ID", "inst_Other0001")]
    [InlineData(false, "YAWBLE_AGENT_POLICY", "/tmp/agent-policy.json")]
    [InlineData(false, "YAWBLE_INSTANCE_ID", "inst_Q1w2E3r4")]
    public void APolicyVariableMissingWrongOrWithoutAPolicy_IsRefused(bool withPolicy, string key, string? value)
    {
        var run = withPolicy ? PolicyFixtures.Run(TargetOs.Linux, Mode) with { YawbleAgentPolicy = APolicy() } : PolicyFixtures.Run(TargetOs.Linux, Mode);
        var c = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run);
        Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        var request = (JsonObject)c.Request.DeepClone();
        var env = ((JsonArray)request["process"]!["env"]!).Select(n => n!.GetValue<string>()).Where(e => !e.StartsWith(key + "=", StringComparison.Ordinal)).ToList();
        if (value is not null) env.Add($"{key}={value}");
        request["process"]!["env"] = new JsonArray(env.Select(e => (JsonNode?)e).ToArray());
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void APolicyVariableOnAnotherCli_AMalformedInstanceId_OrAPolicyFileWithADesktopKey_IsRefused()
    {
        // A Claude run carrying either variable.
        var claude = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var cc = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, claude);
        foreach (var key in new[] { "YAWBLE_AGENT_POLICY", "YAWBLE_INSTANCE_ID" })
        {
            var request = (JsonObject)cc.Request.DeepClone();
            request["process"]!["env"]!.AsArray().Add($"{key}=x");
            Assert.Contains(SandboxRequestInvariants.CheckRequest(request, claude), p => p.Contains(key, StringComparison.Ordinal));
        }
        // An instance id that is not one (too long, a space, a slash, empty).
        foreach (var bad in new[] { new string('a', 33), "inst Q1", "inst/Q1", "" })
        {
            var run = PolicyFixtures.Run(TargetOs.Linux, Mode) with { YawbleAgentPolicy = APolicy() with { InstanceId = bad } };
            // The compiler checks its own output: it never builds the request.
            var refused = Assert.Throws<InvalidOperationException>(() => SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run));
            Assert.Contains("YAWBLE_INSTANCE_ID", refused.Message);
        }
        Assert.True(AgentPresets.IsInstanceId(new string('a', 32)));
        Assert.True(AgentPresets.IsInstanceId("A-z_0"));
        // A policy file holding a desktop key, or another content than the policy's, or none at all.
        var ok = PolicyFixtures.Run(TargetOs.Linux, Mode) with { YawbleAgentPolicy = APolicy() };
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, ok);
        var path = AgentPresets.YawbleAgentPolicyPath(ok.Layout);
        var withDesktop = """{"settings":{"agent.noYolo":true,"desktop.orgActionsLock":"run_and_tell"}}""";
        var forged = ok with { YawbleAgentPolicy = ok.YawbleAgentPolicy! with { Content = withDesktop } };
        Assert.Contains(SandboxRequestInvariants.Check(compiled with { Seeds = [.. compiled.Seeds.Where(s => s.Path != path), new SeedFile(path, withDesktop)] }, forged),
            p => p.Contains("desktop.orgActionsLock", StringComparison.Ordinal));
        Assert.Contains(SandboxRequestInvariants.Check(compiled with { Seeds = [.. compiled.Seeds.Where(s => s.Path != path), new SeedFile(path, "{}")] }, ok),
            p => p.Contains(path, StringComparison.Ordinal));
        Assert.Contains(SandboxRequestInvariants.Check(compiled with { Seeds = [.. compiled.Seeds.Where(s => s.Path != path)] }, ok),
            p => p.Contains(path, StringComparison.Ordinal));
        // A file without a policy.
        var plain = PolicyFixtures.Run(TargetOs.Linux, Mode);
        var pc = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, plain);
        Assert.Contains(SandboxRequestInvariants.Check(pc with { Seeds = [.. pc.Seeds, new SeedFile(AgentPresets.YawbleAgentPolicyPath(plain.Layout), "{}")] }, plain),
            p => p.Contains("agent-policy.json", StringComparison.Ordinal));
    }

    [Fact]
    public void AYawbleAgentRequestCompiledWhileThePolicyTurnsYoloOff_IsRefused_AnotherCliIsNot()
    {
        var noYolo = new YawbleAgentNoYolo("Acme", 4);
        const string sentence = "Acme's policy for this computer (version 4) turns off yolo mode (agent.noYolo), so Yawble Agent members cannot run here. Other agents still can.";
        Assert.Equal(sentence, noYolo.Refusal);
        // The compiler checks its own output: a Yawble Agent run that reached it anyway is never built.
        var run = PolicyFixtures.Run(TargetOs.Linux, Mode) with { YawbleAgentPolicy = APolicy(), YawbleAgentNoYolo = noYolo };
        var refused = Assert.Throws<InvalidOperationException>(() => SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run));
        Assert.Contains(sentence, refused.Message);
        // The same request compiled without it passes; with it, the invariants name it.
        var ok = run with { YawbleAgentNoYolo = null };
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, ok);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, ok));
        Assert.Equal([sentence], SandboxRequestInvariants.Check(compiled, run));
        // Another CLI is not held to it.
        var claude = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription) with { YawbleAgentNoYolo = noYolo };
        var cc = SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, claude);
        Assert.Empty(SandboxRequestInvariants.Check(cc, claude));
    }

    [Fact]
    public void ACommitCoAuthoredByIt_IsAiAttribution_ButAPersonAtYawbleIsNot()
    {
        Assert.True(Yawble.Core.Teams.CommitAttribution.Has("fix\n\nCo-Authored-By: Yawble Agent <agent@yawble.ai>"));
        Assert.True(Yawble.Core.Teams.CommitAttribution.Has("fix\n\nCo-Authored-By: yawble-agent <noreply@yawble.ai>"));
        Assert.False(Yawble.Core.Teams.CommitAttribution.Has("fix\n\nCo-Authored-By: Dana Smith <dana@yawble.ai>"));
    }
}
