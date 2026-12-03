using System.Text.Json.Nodes;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// More bypass inputs for Windows Claude runs (PowerShell started directly, Bash denied, PSModulePath pinned) beyond
/// WindowsShellToolTests: every bad PSModulePath shape refused by the invariant, alone and
/// as a second key in another case; every case of the team variable refused on save and ignored at run build; every
/// shape of a member's own settings.json still ending with deny ["Bash"] and bypassPermissions; every other OS and CLI
/// untouched.
/// </summary>
public class WindowsShellToolVerifyTests
{
    private static readonly CredentialMode[] ClaudeModes =
        [CredentialMode.ClaudeSubscription, CredentialMode.ClaudeApiKey, CredentialMode.ClaudeHostSignIn, CredentialMode.ClaudeGatewaySignIn];

    private static (CompiledRun Compiled, RunSpec Run) Compile(TargetOs os, CredentialMode mode, IReadOnlyDictionary<string, string>? teamEnv = null)
    {
        var run = PolicyFixtures.Run(os, mode) with { TeamEnv = teamEnv };
        return (SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run), run);
    }

    private static List<string> EnvLines(CompiledRun c) => ((JsonArray)c.Request["process"]!["env"]!).Select(n => n!.GetValue<string>()).ToList();

    private static RunLayout L => PolicyFixtures.Run(TargetOs.Windows, CredentialMode.ClaudeSubscription).Layout;

    private const string Sys1 = @"C:\Program Files\WindowsPowerShell\Modules";
    private const string Sys2 = @"C:\Windows\System32\WindowsPowerShell\v1.0\Modules";

    /// <summary>Each bad value, by name; resolved against the fixture's layout so home/app root/clone/tmp are the run's own.</summary>
    public static TheoryData<string> BadValueNames() =>
    [
        "relative", "relativeAfter", "empty", "emptyEntry", "trailingSemicolon", "dot", "dotdot", "dotInside", "dotdotInside",
        "trailingBackslash", "trailingForward", "home", "appData", "localAppData", "appRoot", "clone", "tmp", "workspace",
        "oneSystemFolder", "swapped", "lowerCase", "forwardSlashes", "uncPath", "spaceAfter", "duplicateEntry",
    ];

    private static string Bad(string name)
    {
        var l = L;
        string Under(string root) => root.TrimEnd('\\') + @"\WindowsPowerShell\Modules;" + Sys1 + ";" + Sys2;
        return name switch
        {
            "relative" => @"WindowsPowerShell\Modules;" + Sys1 + ";" + Sys2,
            "relativeAfter" => Sys1 + ";" + Sys2 + @";WindowsPowerShell\Modules",
            "empty" => "",
            "emptyEntry" => Sys1 + ";;" + Sys2,
            "trailingSemicolon" => Sys1 + ";" + Sys2 + ";",
            "dot" => ".;" + Sys1 + ";" + Sys2,
            "dotdot" => "..;" + Sys1 + ";" + Sys2,
            "dotInside" => @"C:\Program Files\.\WindowsPowerShell\Modules;" + Sys2,
            "dotdotInside" => @"C:\Program Files\WindowsPowerShell\..\..\Users\alice\Modules;" + Sys2,
            "trailingBackslash" => Sys1 + ";" + Sys2 + @"\",
            "trailingForward" => Sys1 + "/;" + Sys2,
            "home" => Under(l.Home),
            "appData" => Under(Path.Combine(l.Workspace, "AppData", "Roaming")),
            "localAppData" => Under(Path.Combine(l.Workspace, "AppData", "Local")),
            "appRoot" => Under(l.AppDataRoot),
            "clone" => Under(l.ClonePath),
            "tmp" => Under(l.Tmp),
            "workspace" => Under(l.Workspace),
            "oneSystemFolder" => Sys1,
            "swapped" => Sys2 + ";" + Sys1,
            "lowerCase" => Sys1.ToLowerInvariant() + ";" + Sys2,
            "forwardSlashes" => Sys1.Replace('\\', '/') + ";" + Sys2,
            "uncPath" => @"\\evil\share\Modules;" + Sys1 + ";" + Sys2,
            "spaceAfter" => Sys1 + ";" + Sys2 + " ",
            "duplicateEntry" => Sys1 + ";" + Sys1 + ";" + Sys2,
            _ => throw new ArgumentException(name),
        };
    }

    private static JsonObject WithEnv(CompiledRun c, Func<List<string>, List<string>> change)
    {
        var request = (JsonObject)c.Request.DeepClone();
        request["process"]!["env"] = new JsonArray(change(EnvLines(c)).Select(e => (JsonNode?)e).ToArray());
        return request;
    }

    [Fact]
    public void TheCompiledWindowsClaudeRequestPassesTheInvariant()
    {
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        }
    }

    [Theory]
    [MemberData(nameof(BadValueNames))]
    public void Bypass_TheInvariantRefusesTheValueInPlace(string name)
    {
        var value = Bad(name);
        Assert.NotEqual(AgentPresets.WindowsPowerShellModulePath, value);
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            var request = WithEnv(c, env => env.Select(e => e.StartsWith("PSModulePath=", StringComparison.Ordinal) ? "PSModulePath=" + value : e).ToList());
            Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains("PSModulePath", StringComparison.Ordinal));
        }
    }

    [Theory]
    [MemberData(nameof(BadValueNames))]
    public void Bypass_TheInvariantRefusesTheValueAsASecondKeyInAnotherCase(string name)
    {
        foreach (var key in new[] { "psmodulepath", "PSMODULEPATH", "PsModulePath", "pSMODULEpATH" })
        {
            var (c, run) = Compile(TargetOs.Windows, CredentialMode.ClaudeGatewaySignIn);
            var request = WithEnv(c, env => [.. env, key + "=" + Bad(name)]);
            Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains(key, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("psmodulepath")]
    [InlineData("PSMODULEPATH")]
    [InlineData("PsModulePath")]
    public void Bypass_EvenTheRightValueUnderAnotherCaseIsRefused(string key)
    {
        // A second key with the exact system value, and the only key renamed: both refused (the name is exact too).
        var (c, run) = Compile(TargetOs.Windows, CredentialMode.ClaudeSubscription);
        var second = WithEnv(c, env => [.. env, key + "=" + AgentPresets.WindowsPowerShellModulePath]);
        Assert.Contains(SandboxRequestInvariants.CheckRequest(second, run), p => p.Contains(key, StringComparison.Ordinal));
        var renamed = WithEnv(c, env => env.Select(e => e.StartsWith("PSModulePath=", StringComparison.Ordinal) ? key + e["PSModulePath".Length..] : e).ToList());
        Assert.Contains(SandboxRequestInvariants.CheckRequest(renamed, run), p => p.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public void Bypass_AWindowsClaudeRequestWithoutPSModulePathIsRefused()
    {
        // No PSModulePath means Windows PowerShell builds its own default, the relative entry first: refused.
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            var removed = WithEnv(c, env => env.Where(e => !e.StartsWith("PSModulePath=", StringComparison.Ordinal)).ToList());
            Assert.Contains(SandboxRequestInvariants.CheckRequest(removed, run), p => p.Contains("PSModulePath", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Bypass_AWindowsClaudeRequestWithAnEmptyPSModulePathIsRefused()
    {
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            var empty = WithEnv(c, env => env.Select(e => e.StartsWith("PSModulePath=", StringComparison.Ordinal) ? "PSModulePath=" : e).ToList());
            Assert.Contains(SandboxRequestInvariants.CheckRequest(empty, run), p => p.Contains("PSModulePath", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Bypass_AWindowsClaudeRequestWithOnlyALowercaseKeyIsRefused()
    {
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            var lower = WithEnv(c, env => env.Select(e => e.StartsWith("PSModulePath=", StringComparison.Ordinal) ? "psmodulepath" + e["PSModulePath".Length..] : e).ToList());
            Assert.DoesNotContain(((JsonArray)lower["process"]!["env"]!).Select(n => n!.GetValue<string>()), e => e.StartsWith("PSModulePath=", StringComparison.Ordinal));
            var problems = SandboxRequestInvariants.CheckRequest(lower, run);
            Assert.Contains(problems, p => p.Contains("psmodulepath", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.Contains("PSModulePath is required", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(CredentialMode.GrokLogin)]
    [InlineData(CredentialMode.GrokApiKey)]
    [InlineData(CredentialMode.GrokHostSignIn)]
    [InlineData(CredentialMode.GrokGatewaySignIn)]
    [InlineData(CredentialMode.CodexHostSignIn)]
    [InlineData(CredentialMode.CodexGatewaySignIn)]
    [InlineData(CredentialMode.CopilotHostSignIn)]
    [InlineData(CredentialMode.CopilotGatewaySignIn)]
    public void AWindowsNonClaudeRequestWithoutPSModulePathPasses(CredentialMode mode)
    {
        var (c, run) = Compile(TargetOs.Windows, mode);
        Assert.DoesNotContain(EnvLines(c), e => e.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
    }

    [Fact]
    public void TheRealCompiledWindowsClaudeRequestCarriesExactlyThePinnedPSModulePathAndPasses()
    {
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode);
            Assert.Equal(["PSModulePath=" + AgentPresets.WindowsPowerShellModulePath],
                EnvLines(c).Where(e => e.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase)));
            Assert.Empty(SandboxRequestInvariants.Check(c, run));
        }
    }

    [Theory]
    [InlineData(TargetOs.Linux, CredentialMode.ClaudeSubscription)]
    [InlineData(TargetOs.Linux, CredentialMode.GrokLogin)]
    [InlineData(TargetOs.MacOS, CredentialMode.ClaudeGatewaySignIn)]
    [InlineData(TargetOs.MacOS, CredentialMode.GrokLogin)]
    public void Bypass_AnyPSModulePathOffWindowsIsRefusedInAnyCase(TargetOs os, CredentialMode mode)
    {
        foreach (var key in new[] { "PSModulePath", "psmodulepath", "PSMODULEPATH" })
        {
            var (c, run) = Compile(os, mode);
            var request = WithEnv(c, env => [.. env, key + "=" + AgentPresets.WindowsPowerShellModulePath]);
            Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains(key, StringComparison.Ordinal));
        }
    }

    // ---- Team variable PSModulePath in any case: refused on save, ignored at run build.

    public static TheoryData<string> Cases() => ["PSModulePath", "psmodulepath", "PSMODULEPATH", "PsModulePath", "pSMODULEpATH", "PSModulepath"];

    [Theory]
    [MemberData(nameof(Cases))]
    public void Bypass_TeamVariableRefusedOnSaveAndIgnoredAtRunBuild(string name)
    {
        Assert.Contains(TeamEnv.Problems([new(name, @"C:\Users\alice\repo\Modules")]), p => p.Contains("set by the app", StringComparison.Ordinal));
        // Among other, valid variables too.
        Assert.Contains(TeamEnv.Problems([new("FOO", "1"), new(name, "x")]), p => p.Contains(name, StringComparison.Ordinal));
        var team = new Dictionary<string, string> { [name] = @"WindowsPowerShell\Modules;" + L.ClonePath, ["FOO"] = "1" };
        foreach (var mode in ClaudeModes)
        {
            var (c, run) = Compile(TargetOs.Windows, mode, team);
            var lines = EnvLines(c);
            Assert.Equal(["PSModulePath=" + AgentPresets.WindowsPowerShellModulePath], lines.Where(e => e.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase)));
            Assert.Contains("FOO=1", lines);
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        }
        foreach (var (os, mode) in new[] { (TargetOs.Windows, CredentialMode.GrokLogin), (TargetOs.Windows, CredentialMode.CodexHostSignIn),
                     (TargetOs.Windows, CredentialMode.CopilotHostSignIn), (TargetOs.Linux, CredentialMode.ClaudeSubscription), (TargetOs.MacOS, CredentialMode.ClaudeGatewaySignIn) })
        {
            var (c, run) = Compile(os, mode, team);
            Assert.DoesNotContain(EnvLines(c), e => e.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        }
    }

    // ---- A member's own settings.json, any shape: deny ["Bash"] and bypassPermissions win.

    [Theory]
    [InlineData("""{ "permissions": { "deny": [] } }""")]
    [InlineData("""{ "permissions": { "allow": ["Bash"] } }""")]
    [InlineData("""{ "permissions": { "deny": ["Read"], "allow": ["Bash", "Bash(*)"], "defaultMode": "plan" } }""")]
    [InlineData("""{ "permissions": { "deny": "Bash" } }""")]
    [InlineData("""{ "permissions": { "deny": null, "defaultMode": null } }""")]
    [InlineData("""{ "permissions": { "deny": { "Bash": false } } }""")]
    [InlineData("""{ "theme": "dark" }""")]
    [InlineData("""{ "permissions": "none" }""")]
    [InlineData("""{ "permissions": [] }""")]
    [InlineData("""{ "permissions": null }""")]
    [InlineData("""{ "permissions": 5 }""")]
    [InlineData("""{ "permissions": true }""")]
    [InlineData("""[ { "permissions": { "allow": ["Bash"] } } ]""")]
    [InlineData("""not json""")]
    [InlineData("")]
    public void Bypass_AnySettingsShapeStillEndsWithDenyBashAndBypassPermissions(string existing)
    {
        var root = Path.Combine(TestTemp.Root, "pwsh-seed-v-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            foreach (var mode in ClaudeModes)
            {
                var path = Path.Combine(root, "settings.json");
                File.WriteAllText(path, existing);
                var (c, _) = Compile(TargetOs.Windows, mode);
                var seed = c.Seeds.Single(s => s.Path.EndsWith("settings.json", StringComparison.Ordinal));
                var merged = JsonNode.Parse(Yawble.Core.Launch.RunFolders.MergeJsonSeed(new SeedFile(path, seed.Content), root))!;
                var permissions = Assert.IsType<JsonObject>(merged["permissions"]);
                Assert.Equal(["Bash"], Assert.IsType<JsonArray>(permissions["deny"]).Select(n => n!.GetValue<string>()));
                Assert.Equal("bypassPermissions", permissions["defaultMode"]!.GetValue<string>());
                Assert.True(merged["skipDangerousModePermissionPrompt"]!.GetValue<bool>());
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // ---- Every other OS and CLI: no launcher variable, no PSModulePath, no deny rule.

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public void NonWindowsClaudeIsUnchanged(TargetOs os)
    {
        foreach (var mode in ClaudeModes)
        {
            Exception? e = Record.Exception(() => Compile(os, mode));
            if (e is not null) continue; // a mode that OS does not offer
            var (c, run) = Compile(os, mode);
            Assert.DoesNotContain(EnvLines(c), l => l.StartsWith("CLAUDE_CODE_DISABLE_WINDOWS", StringComparison.Ordinal)
                || l.StartsWith("CLAUDE_CODE_USE_POWERSHELL_TOOL=", StringComparison.Ordinal)
                || l.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase));
            var settings = JsonNode.Parse(c.Seeds.Single(s => s.Path.EndsWith("settings.json", StringComparison.Ordinal)).Content)!;
            Assert.Equal("""{"defaultMode":"bypassPermissions"}""", settings["permissions"]!.ToJsonString());
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        }
    }

    [Theory]
    [InlineData(CredentialMode.GrokLogin)]
    [InlineData(CredentialMode.GrokApiKey)]
    [InlineData(CredentialMode.GrokHostSignIn)]
    [InlineData(CredentialMode.GrokGatewaySignIn)]
    [InlineData(CredentialMode.CodexHostSignIn)]
    [InlineData(CredentialMode.CodexGatewaySignIn)]
    [InlineData(CredentialMode.CopilotHostSignIn)]
    [InlineData(CredentialMode.CopilotGatewaySignIn)]
    public void WindowsNonClaudeIsUnchanged(CredentialMode mode)
    {
        var (c, run) = Compile(TargetOs.Windows, mode);
        Assert.DoesNotContain(EnvLines(c), l => l.StartsWith("CLAUDE_CODE_", StringComparison.Ordinal)
            || l.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(c.Seeds, s => s.Content.Contains("\"deny\"", StringComparison.Ordinal) || s.Content.Contains("Bash", StringComparison.Ordinal));
        Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
    }
}
