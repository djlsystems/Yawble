using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Ops;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Switching the CLI removes only the seed files Yawble wrote for the other CLIs. Sessions, history and anything
/// at a path that is not a seed stay, including in the member's home. The person's own home is not a workspace here.
/// </summary>
public class CliSeedSwitchTests
{
    private static RunLayout Layout(string root, AgentCli cli)
    {
        var home = Path.Combine(root, "home");
        return RunLayout.Standard(TargetOsExtensions.Host, home, Path.Combine(root, "app"), Path.Combine(root, "install"),
            new MemberRef("alpha", "dev1"), cli, TestClis.InstallFor(root, home, cli), []);
    }

    private static void Use(AgentCli cli, Action<RunLayout, string> body)
    {
        var root = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "cli-seed-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try { body(Layout(root, cli), root); }
        finally
        {
            PathLinks.SeenAsLink.Value = null;
            TestLinks.DeleteTree(root);
        }
    }

    private static string SeedEnding(RunLayout layout, CredentialMode mode, string ending) =>
        AgentPresets.Seeds(layout, mode).Single(s => s.Path.EndsWith(ending, StringComparison.OrdinalIgnoreCase)).Path;

    /// <summary>Files a run must not treat as seeds: history, a neighbour under a CLI's folder, and the sign-in files Seeds does not write.</summary>
    private sealed record Neighbours(string History, string GrokExtra, string Credentials, string CodexAuth, string AntigravityToken);

    private static Neighbours Plant(RunLayout layout)
    {
        string Write(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        var planted = new Neighbours(
            Write(Path.Combine(AgentPresets.ClaudeConfigDir(layout), "history.jsonl"), "session\n"),
            Write(Path.Combine(AgentPresets.GrokHome(layout), "sessions", "keep.json"), "keep"),
            Write(Path.Combine(AgentPresets.ClaudeConfigDir(layout), ".credentials.json"), "creds"),
            Write(AgentPresets.CodexAuthFile(layout), "auth"),
            Write(AgentPresets.AntigravityTokenFile(layout), "token"));
        var seeds = AgentPresets.SeedPaths(layout);
        Assert.DoesNotContain(planted.History, seeds);
        Assert.DoesNotContain(planted.GrokExtra, seeds);
        Assert.DoesNotContain(planted.Credentials, seeds);
        Assert.DoesNotContain(planted.CodexAuth, seeds);
        Assert.DoesNotContain(planted.AntigravityToken, seeds);
        return planted;
    }

    private static void AssertKept(Neighbours planted)
    {
        Assert.Equal("session\n", File.ReadAllText(planted.History));
        Assert.Equal("keep", File.ReadAllText(planted.GrokExtra));
        Assert.Equal("creds", File.ReadAllText(planted.Credentials));
        Assert.Equal("auth", File.ReadAllText(planted.CodexAuth));
        Assert.Equal("token", File.ReadAllText(planted.AntigravityToken));
    }

    private static bool Absent(string path) => !File.Exists(path) && !Directory.Exists(path);

    [Fact]
    public void SwitchingFromClaudeToGrokDropsClaudeSeedsAndRestoresThem()
    {
        Use(AgentCli.Claude, (layout, _) =>
        {
            Assert.Equal(TargetOs.Windows, layout.Os);
            var claudeMode = CredentialMode.ClaudeSubscription;
            var claude = AgentPresets.Seeds(layout, claudeMode);
            RunFolders.Prepare(layout, claude);
            var planted = Plant(layout);
            var settings = SeedEnding(layout, claudeMode, "settings.json");
            var state = SeedEnding(layout, claudeMode, ".claude.json");
            var mcp = AgentPresets.McpConfigPath(layout);

            var rewritten = JsonNode.Parse(File.ReadAllText(settings))!.AsObject();
            rewritten["permissions"]!.AsObject()["deny"] = new JsonArray();
            File.WriteAllText(settings, rewritten.ToJsonString());
            Assert.Empty(JsonNode.Parse(File.ReadAllText(settings))!["permissions"]!["deny"]!.AsArray());

            var grok = layout with { Cli = AgentCli.Grok };
            var grokSeeds = AgentPresets.Seeds(grok, CredentialMode.GrokGatewaySignIn);
            RunFolders.Prepare(grok, grokSeeds);

            Assert.True(Absent(settings));
            Assert.True(Absent(state));
            Assert.True(Absent(mcp));
            Assert.True(File.Exists(grokSeeds.Single().Path));
            AssertKept(planted);

            RunFolders.Prepare(layout, claude);
            Assert.True(File.Exists(settings));
            Assert.True(File.Exists(state));
            Assert.True(File.Exists(mcp));
            Assert.True(Absent(grokSeeds.Single().Path));
            var permissions = JsonNode.Parse(File.ReadAllText(settings))!["permissions"]!.AsObject();
            Assert.Equal("bypassPermissions", permissions["defaultMode"]!.GetValue<string>());
            Assert.Equal("Bash", Assert.Single(permissions["deny"]!.AsArray())!.GetValue<string>());
            AssertKept(planted);
        });
    }

    [Fact]
    public void APathThisRunSeedsIsRewrittenNotDropped()
    {
        Use(AgentCli.Claude, (layout, _) =>
        {
            RunFolders.Prepare(layout, AgentPresets.Seeds(layout, CredentialMode.ClaudeSubscription));
            var mcp = AgentPresets.McpConfigPath(layout);
            var node = JsonNode.Parse(File.ReadAllText(mcp))!.AsObject();
            node["memberAdded"] = "kept";
            File.WriteAllText(mcp, node.ToJsonString());

            var yawble = layout with { Cli = AgentCli.YawbleAgent };
            RunFolders.Prepare(yawble, AgentPresets.Seeds(yawble, CredentialMode.YawbleAgentGatewayModel));
            var after = JsonNode.Parse(File.ReadAllText(mcp))!.AsObject();
            Assert.Equal("kept", after["memberAdded"]!.GetValue<string>());
            Assert.True(after["mcpServers"]!.AsObject().ContainsKey("bus"));

            var grok = layout with { Cli = AgentCli.Grok };
            var grokToml = AgentPresets.Seeds(grok, CredentialMode.GrokGatewaySignIn).Single().Path;
            RunFolders.Prepare(grok, AgentPresets.Seeds(grok, CredentialMode.GrokGatewaySignIn));
            File.WriteAllText(grokToml, "member = true\n");
            var unified = layout with { Cli = AgentCli.GrokUnified };
            var unifiedSeed = AgentPresets.Seeds(unified, CredentialMode.GrokUnifiedGatewaySignIn).Single();
            RunFolders.Prepare(unified, [unifiedSeed]);
            Assert.Equal(unifiedSeed.Content, File.ReadAllText(grokToml));
        });
    }

    [Fact]
    public void ALinkAtAnotherClisSeedPathIsRemovedAndTheTargetStays()
    {
        Use(AgentCli.Grok, (layout, root) =>
        {
            var person = Directory.CreateDirectory(Path.Combine(root, "person")).FullName;
            var settings = SeedEnding(layout with { Cli = AgentCli.Claude }, CredentialMode.ClaudeSubscription, "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            var theirs = Path.Combine(person, "settings.json");
            File.WriteAllText(theirs, "outside");
            if (!TestLinks.TryFileLink(settings, theirs)) Assert.Skip("this file system refuses a symbolic link");

            RunFolders.Prepare(layout, AgentPresets.Seeds(layout, CredentialMode.GrokGatewaySignIn));

            Assert.False(PathLinks.IsLink(settings));
            Assert.True(Absent(settings));
            Assert.Equal("outside", File.ReadAllText(theirs));
        });
    }

    [Fact]
    public void AParentFolderThatIsALinkIsNotFollowed()
    {
        Use(AgentCli.Grok, (layout, root) =>
        {
            var person = Directory.CreateDirectory(Path.Combine(root, "person")).FullName;
            Directory.CreateDirectory(layout.Workspace);
            var claudeDir = AgentPresets.ClaudeConfigDir(layout);
            var behind = TestLinks.FolderLinkOrStandIn(claudeDir, person);
            File.WriteAllText(Path.Combine(behind, "settings.json"), "the person's own");
            File.WriteAllText(Path.Combine(behind, ".claude.json"), "state");
            File.WriteAllText(Path.Combine(behind, "history.jsonl"), "session\n");

            RunFolders.Prepare(layout, AgentPresets.Seeds(layout, CredentialMode.GrokGatewaySignIn));

            Assert.Equal("the person's own", File.ReadAllText(Path.Combine(behind, "settings.json")));
            Assert.Equal("state", File.ReadAllText(Path.Combine(behind, ".claude.json")));
            Assert.Equal("session\n", File.ReadAllText(Path.Combine(behind, "history.jsonl")));
            Assert.True(Directory.Exists(claudeDir) || PathLinks.IsLink(claudeDir));
            Assert.True(File.Exists(SeedEnding(layout, CredentialMode.GrokGatewaySignIn, "config.toml")));
        });
    }

    [Fact]
    public void ADirectoryAtASeedPathIsLeftInPlace()
    {
        Use(AgentCli.Grok, (layout, _) =>
        {
            var settings = SeedEnding(layout with { Cli = AgentCli.Claude }, CredentialMode.ClaudeSubscription, "settings.json");
            var inside = Path.Combine(settings, "kept.txt");
            Directory.CreateDirectory(settings);
            File.WriteAllText(inside, "kept");

            RunFolders.Prepare(layout, AgentPresets.Seeds(layout, CredentialMode.GrokGatewaySignIn));

            Assert.True(Directory.Exists(settings));
            Assert.Equal("kept", File.ReadAllText(inside));
            Assert.True(File.Exists(SeedEnding(layout, CredentialMode.GrokGatewaySignIn, "config.toml")));
        });
    }

    [Fact]
    public void AfterASwitchEachCliHasOnlyItsOwnSeedFiles()
    {
        Use(AgentCli.Claude, (layout, _) =>
        {
            Assert.Equal(TargetOs.Windows, layout.Os);
            var planted = Plant(layout);
            var policyPath = AgentPresets.YawbleAgentPolicyPath(layout);
            var comparer = new PolicyPaths(layout.Os, layout.Home).Comparer;
            foreach (AgentCli cli in Enum.GetValues<AgentCli>())
            {
                var current = layout with { Cli = cli };
                var mode = AgentPresets.HostSignInMode(cli);
                Directory.CreateDirectory(Path.GetDirectoryName(policyPath)!);
                File.WriteAllText(policyPath, """{"stale":true}""");
                var seeds = AgentPresets.Seeds(current, mode);
                RunFolders.Prepare(current, seeds);

                var own = new HashSet<string>(seeds.Select(s => s.Path), comparer);
                foreach (var path in AgentPresets.SeedPaths(current))
                {
                    if (own.Contains(path)) Assert.True(File.Exists(path), $"{cli} keeps {path}");
                    else Assert.True(Absent(path), $"{cli} drops {path}");
                }
                if (cli == AgentCli.Claude)
                {
                    var permissions = JsonNode.Parse(File.ReadAllText(SeedEnding(current, mode, "settings.json")))!["permissions"]!.AsObject();
                    Assert.Equal("bypassPermissions", permissions["defaultMode"]!.GetValue<string>());
                    Assert.Equal("Bash", Assert.Single(permissions["deny"]!.AsArray())!.GetValue<string>());
                }
                AssertKept(planted);
            }

            var yawble = layout with { Cli = AgentCli.YawbleAgent };
            var policy = new YawbleAgentPolicyFile("inst_local", """{"agent":{"kept":true}}""");
            RunFolders.Prepare(yawble, AgentPresets.Seeds(yawble, CredentialMode.YawbleAgentGatewayModel, agentPolicy: policy));
            Assert.Contains("kept", File.ReadAllText(policyPath));
            RunFolders.Prepare(yawble, AgentPresets.Seeds(yawble, CredentialMode.YawbleAgentGatewayModel));
            Assert.True(Absent(policyPath));
            Assert.True(File.Exists(AgentPresets.McpConfigPath(layout)));
            AssertKept(planted);
        });
    }

    [Theory]
    [InlineData(CredentialMode.GrokLogin)]
    [InlineData(CredentialMode.GrokApiKey)]
    [InlineData(CredentialMode.GrokHostSignIn)]
    [InlineData(CredentialMode.GrokGatewaySignIn)]
    [InlineData(CredentialMode.GrokUnifiedGatewaySignIn)]
    public void CompiledGrokEnvironmentDoesNotNameAClaudeConfig(CredentialMode mode)
    {
        foreach (var os in new[] { TargetOs.Windows, TargetOs.Linux, TargetOs.MacOS })
        {
            var run = PolicyFixtures.Run(os, mode);
            var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, run);
            var env = compiled.Request["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>())
                .Select(line => line.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
            Assert.False(env.ContainsKey("CLAUDE_CONFIG_DIR"), $"{mode} on {os}");
            var sep = os == TargetOs.Windows ? '\\' : '/';
            var cloneClaude = run.Layout.ClonePath + sep + ".claude";
            var paths = new PolicyPaths(os, run.Layout.Home);
            foreach (var seed in compiled.Seeds)
            {
                Assert.False(paths.IsWithin(seed.Path, run.Layout.ClonePath), seed.Path);
                Assert.DoesNotContain(cloneClaude, seed.Content, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(".claude", seed.Content, StringComparison.OrdinalIgnoreCase);
            }
            foreach (var value in env.Values)
                Assert.DoesNotContain(cloneClaude, value, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(AgentCli.Grok, CredentialMode.GrokGatewaySignIn)]
    [InlineData(AgentCli.GrokUnified, CredentialMode.GrokUnifiedGatewaySignIn)]
    public void AClaudeSettingsFileInTheCloneStays(AgentCli cli, CredentialMode mode)
    {
        Use(cli, (layout, _) =>
        {
            var settings = Path.Combine(layout.ClonePath, ".claude", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            const string body = """{"permissions":{"deny":["Bash"]}}""";
            File.WriteAllText(settings, body);
            RunFolders.Prepare(layout, AgentPresets.Seeds(layout, mode));
            Assert.Equal(body, File.ReadAllText(settings));
        });
    }
}
