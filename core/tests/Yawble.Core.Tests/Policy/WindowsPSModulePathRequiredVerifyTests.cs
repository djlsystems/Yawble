using System.Text.Json.Nodes;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// SandboxRequestInvariants.CheckRequest requires the key spelled exactly PSModulePath, with exactly the pinned
/// system value, on every Windows Claude run. Bypass inputs for all four Claude modes are refused with a message
/// naming PSModulePath (as spelled in the request); the real compiled request passes; Windows non-Claude modes pass
/// without the key; any PSModulePath off Windows is refused for Claude and non-Claude alike.
/// </summary>
public class WindowsPSModulePathRequiredVerifyTests
{
    private const string Key = "PSModulePath";

    private static readonly CredentialMode[] ClaudeModes =
        [CredentialMode.ClaudeSubscription, CredentialMode.ClaudeApiKey, CredentialMode.ClaudeHostSignIn, CredentialMode.ClaudeGatewaySignIn];

    private static readonly CredentialMode[] NonClaudeModes =
    [
        CredentialMode.GrokLogin, CredentialMode.GrokApiKey, CredentialMode.GrokHostSignIn, CredentialMode.GrokGatewaySignIn,
        CredentialMode.CodexHostSignIn, CredentialMode.CodexGatewaySignIn, CredentialMode.CopilotHostSignIn, CredentialMode.CopilotGatewaySignIn, CredentialMode.AntigravityHostSignIn,
        CredentialMode.GrokUnifiedGatewaySignIn, CredentialMode.GrokUnifiedSignInCopyTrial, CredentialMode.YawbleAgentGatewayModel,
    ];

    private static string Pinned => AgentPresets.WindowsPowerShellModulePath;

    private static (CompiledRun Compiled, RunSpec Run) Compile(TargetOs os, CredentialMode mode)
    {
        var run = PolicyFixtures.Run(os, mode);
        return (SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run), run);
    }

    private static List<string> EnvLines(JsonObject request) => ((JsonArray)request["process"]!["env"]!).Select(n => n!.GetValue<string>()).ToList();

    private static bool IsPsKeyAnyCase(string line)
    {
        var eq = line.IndexOf('=');
        return eq > 0 && line[..eq].Trim().Equals(Key, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The compiled env with every PSModulePath-like key (any case, any surrounding space) removed, then the given lines added.</summary>
    private static JsonObject WithPsLines(CompiledRun c, params string[] lines)
    {
        var request = (JsonObject)c.Request.DeepClone();
        var env = EnvLines(c.Request).Where(l => !IsPsKeyAnyCase(l)).Concat(lines).ToList();
        request["process"]!["env"] = new JsonArray(env.Select(e => (JsonNode?)e).ToArray());
        return request;
    }

    public static TheoryData<string> BypassNames() =>
    [
        "removed", "lowercaseOnly", "uppercaseOnly", "empty", "trailingSemicolon", "trailingSpace", "leadingSpace",
        "relativeEntry", "relativeOnly", "oneMoreFolder", "pinnedPlusLowercasePinned", "pinnedPlusUppercasePinned",
        "keyTrailingSpace", "keyLeadingSpace", "keyTwice",
    ];

    private static string[] Bypass(string name) => name switch
    {
        "removed" => [],
        "lowercaseOnly" => ["psmodulepath=" + Pinned],
        "uppercaseOnly" => ["PSMODULEPATH=" + Pinned],
        "empty" => [Key + "="],
        "trailingSemicolon" => [Key + "=" + Pinned + ";"],
        "trailingSpace" => [Key + "=" + Pinned + " "],
        "leadingSpace" => [Key + "= " + Pinned],
        "relativeEntry" => [Key + "=Modules;" + Pinned],
        "relativeOnly" => [Key + "=Modules"],
        "oneMoreFolder" => [Key + "=" + Pinned + @";C:\Extra\Modules"],
        "pinnedPlusLowercasePinned" => [Key + "=" + Pinned, "psmodulepath=" + Pinned],
        "pinnedPlusUppercasePinned" => [Key + "=" + Pinned, "PSMODULEPATH=" + Pinned],
        "keyTrailingSpace" => [Key + " =" + Pinned],
        "keyLeadingSpace" => [" " + Key + "=" + Pinned],
        "keyTwice" => [Key + "=" + Pinned, Key + "=" + Pinned],
        _ => throw new ArgumentException(name),
    };

    [Theory]
    [MemberData(nameof(BypassNames))]
    public void Bypass_EveryWindowsClaudeModeRefusesItNamingPSModulePath(string name)
    {
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            // The allowed call passes for this same mode: exactly one PSModulePath line with the pinned value.
            Assert.Empty(SandboxRequestInvariants.CheckRequest(WithPsLines(c, Key + "=" + Pinned), run));
            var request = WithPsLines(c, Bypass(name));
            var problems = SandboxRequestInvariants.CheckRequest(request, run);
            // The other-case rule names the key as the request spelled it (psmodulepath, PSMODULEPATH).
            Assert.True(problems.Any(p => p.Contains(Key, StringComparison.OrdinalIgnoreCase)),
                $"{name} / {mode}: expected a PSModulePath refusal, got [{string.Join(" | ", problems)}]");
        }
    }

    [Fact]
    public void Removed_GivesTheRequiredMessage()
    {
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            Assert.Contains("env PSModulePath is required on a Windows Claude run (exactly the system module folders)",
                SandboxRequestInvariants.CheckRequest(WithPsLines(c), run));
        }
    }

    [Fact]
    public void TheRealCompiledWindowsClaudeRequestPasses_AndCarriesExactlyThePinnedKey()
    {
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            Assert.Equal([Key + "=" + Pinned], EnvLines(c.Request).Where(IsPsKeyAnyCase));
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
            // Rebuilding it with the same line passes too (the helper itself does not break a good request).
            Assert.Empty(SandboxRequestInvariants.CheckRequest(WithPsLines(c, Key + "=" + Pinned), run));
        }
    }

    [Fact]
    public void AllWindowsNonClaudeModesPassWithoutTheKey()
    {
        Assert.Equal(Enum.GetValues<CredentialMode>().Length, ClaudeModes.Length + NonClaudeModes.Length);
        foreach (var mode in NonClaudeModes)
        {
            if (mode == CredentialMode.AntigravityHostSignIn && Record.Exception(() => Compile(TargetOs.Windows, mode)) is not null) continue;
            var (c, run) = Compile(TargetOs.Windows, mode);
            Assert.DoesNotContain(EnvLines(c.Request), IsPsKeyAnyCase);
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        }
    }

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void OffWindows_AnyPSModulePathIsRefused_ClaudeAndNonClaude(TargetOs os)
    {
        var checkedClaude = 0;
        foreach (var mode in ClaudeModes.Concat(NonClaudeModes))
        {
            if (Record.Exception(() => Compile(os, mode)) is not null) continue; // a mode that OS does not offer
            var (c, run) = Compile(os, mode);
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
            if (ClaudeModes.Contains(mode)) checkedClaude++;
            foreach (var line in new[] { Key + "=" + Pinned, "psmodulepath=" + Pinned, Key + "=/usr/share/powershell/Modules", Key + "=" })
                Assert.Contains(SandboxRequestInvariants.CheckRequest(WithPsLines(c, line), run), p => p.Contains("PSModulePath", StringComparison.OrdinalIgnoreCase));
        }
        Assert.True(checkedClaude >= 3, $"only {checkedClaude} Claude modes compiled on {os}");
    }

    [Fact]
    public void TheInvariantsClaudeListMatchesTheCompilersClaudeModes()
    {
        // The compiler maps a mode to Claude via AgentPresets.CliFor; every mode it maps to Claude must be required.
        var compilerClaude = Enum.GetValues<CredentialMode>().Where(m => AgentPresets.CliOf(m) == AgentCli.Claude).ToHashSet();
        Assert.Equal(ClaudeModes.ToHashSet(), compilerClaude);
        foreach (var mode in Enum.GetValues<CredentialMode>())
        {
            if (Record.Exception(() => Compile(TargetOs.Windows, mode)) is not null) { Assert.DoesNotContain(mode, compilerClaude); continue; }
            var (c, run) = Compile(TargetOs.Windows, mode);
            var refused = SandboxRequestInvariants.CheckRequest(WithPsLines(c), run).Any(p => p.Contains("is required on a Windows Claude run", StringComparison.Ordinal));
            Assert.Equal(compilerClaude.Contains(mode), refused);
        }
    }
}
