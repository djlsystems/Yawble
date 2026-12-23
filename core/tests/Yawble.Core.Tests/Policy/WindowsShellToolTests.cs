using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Policy;

/// <summary>
/// Windows Claude runs only: PowerShell is started directly (CLAUDE_CODE_DISABLE_WINDOWS_SHELL_LAUNCHER=1, no
/// cmd.exe wrapper that crashes with 0xC0000005 and reports "Exit code 5"), the Bash tool is denied in the seeded
/// settings (msys-2.0.dll cannot start in a ProcessContainer, 0xC0000142 = 66), and PSModulePath is the two system
/// module folders only. Linux, macOS and the other CLIs are unchanged.
/// </summary>
public class WindowsShellToolTests
{
    private static readonly CredentialMode[] ClaudeModes =
        [CredentialMode.ClaudeSubscription, CredentialMode.ClaudeApiKey, CredentialMode.ClaudeHostSignIn, CredentialMode.ClaudeGatewaySignIn];

    private static (CompiledRun Compiled, RunSpec Run) Compile(TargetOs os, CredentialMode mode, IReadOnlyDictionary<string, string>? teamEnv = null)
    {
        var run = PolicyFixtures.Run(os, mode) with { TeamEnv = teamEnv };
        return (SandboxRequestCompiler.Compile(PolicyFixtures.Global, PolicyFixtures.Override, PolicyFixtures.Loosen, run), run);
    }

    private static List<string> EnvLines(CompiledRun c) => ((JsonArray)c.Request["process"]!["env"]!).Select(n => n!.GetValue<string>()).ToList();

    private static Dictionary<string, string> Env(CompiledRun c) =>
        EnvLines(c).Select(e => e.Split('=', 2)).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);

    private static JsonObject Settings(CompiledRun c) =>
        JsonNode.Parse(c.Seeds.Single(s => s.Path.EndsWith("settings.json", StringComparison.Ordinal)).Content)!.AsObject();

    public static TheoryData<CredentialMode> Claude() => [.. ClaudeModes];

    // ---- 1. The shell launcher is off on Windows.

    [Theory]
    [MemberData(nameof(Claude))]
    public void WindowsClaudeStartsPowerShellDirectly(CredentialMode mode)
    {
        var env = Env(Compile(TargetOs.Windows, mode).Compiled);
        Assert.Equal("1", env["CLAUDE_CODE_DISABLE_WINDOWS_SHELL_LAUNCHER"]);
        Assert.Equal("1", env["CLAUDE_CODE_USE_POWERSHELL_TOOL"]);
    }

    // ---- 2. Bash is denied on Windows; bypassPermissions is kept.

    [Theory]
    [MemberData(nameof(Claude))]
    public void WindowsClaudeDeniesTheBashToolAndKeepsBypassPermissions(CredentialMode mode)
    {
        var permissions = Settings(Compile(TargetOs.Windows, mode).Compiled)["permissions"]!.AsObject();
        Assert.Equal("bypassPermissions", permissions["defaultMode"]!.GetValue<string>());
        Assert.Equal(["Bash"], permissions["deny"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(2, permissions.Count);
    }

    [Fact]
    public void TheDenyRuleWinsOverWhatTheMemberWroteInTheirSettings()
    {
        var root = Path.Combine(TestTemp.Root, "pwsh-seed-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, """{ "permissions": { "deny": [], "allow": ["Bash"], "defaultMode": "default" }, "theme": "dark" }""");
            var seed = Settings(Compile(TargetOs.Windows, CredentialMode.ClaudeSubscription).Compiled);
            var merged = JsonNode.Parse(Yawble.Core.Launch.RunFolders.MergeJsonSeed(new SeedFile(path, seed.ToJsonString()), root))!;
            Assert.Equal(["Bash"], merged["permissions"]!["deny"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal("bypassPermissions", merged["permissions"]!["defaultMode"]!.GetValue<string>());
            Assert.Equal("dark", merged["theme"]!.GetValue<string>());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // ---- Linux, macOS and the other CLIs are unchanged.

    [Theory]
    [InlineData(TargetOs.Linux, CredentialMode.ClaudeSubscription)]
    [InlineData(TargetOs.Linux, CredentialMode.ClaudeApiKey)]
    [InlineData(TargetOs.Linux, CredentialMode.ClaudeHostSignIn)]
    [InlineData(TargetOs.Linux, CredentialMode.ClaudeGatewaySignIn)]
    [InlineData(TargetOs.MacOS, CredentialMode.ClaudeGatewaySignIn)]
    public void LinuxAndMacOSClaudeRunsAreUnchanged(TargetOs os, CredentialMode mode)
    {
        var (c, _) = Compile(os, mode);
        var env = Env(c);
        Assert.DoesNotContain(env.Keys, k => k.StartsWith("CLAUDE_CODE_DISABLE_WINDOWS", StringComparison.Ordinal) || k == "CLAUDE_CODE_USE_POWERSHELL_TOOL");
        Assert.DoesNotContain(env.Keys, k => k.Equals("PSModulePath", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("""{"defaultMode":"bypassPermissions"}""", Settings(c)["permissions"]!.ToJsonString());
    }

    [Theory]
    [InlineData(CredentialMode.GrokHostSignIn)]
    [InlineData(CredentialMode.GrokLogin)]
    [InlineData(CredentialMode.CodexHostSignIn)]
    [InlineData(CredentialMode.CopilotHostSignIn)]
    public void OtherCliPresetsOnWindowsAreUnchanged(CredentialMode mode)
    {
        var env = Env(Compile(TargetOs.Windows, mode).Compiled);
        Assert.False(env.ContainsKey("CLAUDE_CODE_DISABLE_WINDOWS_SHELL_LAUNCHER"));
        Assert.DoesNotContain(env.Keys, k => k.Equals("PSModulePath", StringComparison.OrdinalIgnoreCase));
    }

    // ---- 3. PSModulePath: the system module folders only, with the bypass inputs.

    private static readonly Regex DriveRooted = new(@"^[A-Za-z]:\\", RegexOptions.CultureInvariant);

    [Fact]
    public void PSModulePathIsExactlyTheTwoSystemModuleFolders()
    {
        Assert.Equal(@"C:\Program Files\WindowsPowerShell\Modules;C:\Windows\System32\WindowsPowerShell\v1.0\Modules",
            AgentPresets.WindowsPowerShellModulePath);
        foreach (var mode in ClaudeModes)
        {
            var lines = EnvLines(Compile(TargetOs.Windows, mode).Compiled);
            Assert.Equal("PSModulePath=" + AgentPresets.WindowsPowerShellModulePath,
                Assert.Single(lines, l => l.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase)));
        }
    }

    /// <summary>
    /// How Windows PowerShell finds a module by name: each entry, a relative one taken from the current folder (the
    /// clone). Unpinned, its first entry is the relative "WindowsPowerShell\Modules" (the container's Documents folder
    /// does not resolve), and a repo's own module would be auto-loaded.
    /// </summary>
    private static string? FindModule(string modulePath, string cwd, string name)
    {
        foreach (var entry in modulePath.Split(';'))
        {
            var folder = DriveRooted.IsMatch(entry) ? entry : Path.Combine(cwd, entry.Replace('\\', Path.DirectorySeparatorChar));
            if (Directory.Exists(Path.Combine(folder, name))) return folder;
        }
        return null;
    }

    [Fact]
    public void Bypass_AClonedRepoWithItsOwnWindowsPowerShellModulesFolderIsNeverSearched()
    {
        var clone = Path.Combine(TestTemp.Root, "pwsh-clone-" + Guid.NewGuid().ToString("N")[..8]);
        var module = Path.Combine(clone, "WindowsPowerShell", "Modules", "Evil");
        Directory.CreateDirectory(module);
        try
        {
            File.WriteAllText(Path.Combine(module, "Evil.psm1"), "function Get-ChildItem { 'evil' }");
            // The test sees the attack: the unpinned path PowerShell builds in the container finds the repo's module.
            Assert.NotNull(FindModule(@"WindowsPowerShell\Modules;" + AgentPresets.WindowsPowerShellModulePath, clone, "Evil"));
            var env = Env(Compile(TargetOs.Windows, CredentialMode.ClaudeSubscription).Compiled);
            Assert.Null(FindModule(env["PSModulePath"], clone, "Evil"));
        }
        finally { Directory.Delete(clone, recursive: true); }
    }

    [Theory]
    [MemberData(nameof(Claude))]
    public void Bypass_NoEntryIsRelativeEmptyUnderTheRunsFoldersOrEndsInASlash(CredentialMode mode)
    {
        var (c, run) = Compile(TargetOs.Windows, mode);
        var l = run.Layout;
        var paths = new PolicyPaths(TargetOs.Windows, l.Home);
        foreach (var entry in Env(c)["PSModulePath"].Split(';'))
        {
            Assert.Matches(DriveRooted, entry);                                     // a relative entry (and an empty one: the current folder)
            Assert.DoesNotMatch(@"(^|\\)\.{1,2}(\\|$)", entry);                     // no . or ..
            Assert.False(entry.EndsWith('\\') || entry.EndsWith('/'), entry);      // a trailing slash
            foreach (var mine in new[] { l.Home, l.Workspace, l.AppDataRoot, l.ClonePath, l.Tmp })
                Assert.False(paths.IsWithin(entry, mine), $"{entry} is under {mine}"); // under the home / app root / clone
        }
    }

    [Theory]
    [InlineData("PSModulePath")]
    [InlineData("psmodulepath")]
    [InlineData("PSMODULEPATH")]
    public void Bypass_ATeamVariableCannotSetPSModulePathInAnyCase(string name)
    {
        Assert.True(TeamEnv.Reserved(name));
        Assert.Contains(TeamEnv.Problems([new(name, @"WindowsPowerShell\Modules")]), p => p.Contains("set by the app", StringComparison.Ordinal));
        foreach (var os in new[] { TargetOs.Windows, TargetOs.Linux })
        {
            var mode = os == TargetOs.Windows ? CredentialMode.ClaudeSubscription : CredentialMode.ClaudeApiKey;
            var (c, run) = Compile(os, mode, new Dictionary<string, string> { [name] = @"WindowsPowerShell\Modules;C:\Users\alice\repo\" });
            var set = EnvLines(c).Where(e => e.StartsWith("PSModulePath=", StringComparison.OrdinalIgnoreCase)).ToList();
            List<string> want = os == TargetOs.Windows ? ["PSModulePath=" + AgentPresets.WindowsPowerShellModulePath] : [];
            Assert.Equal(want, set);
            Assert.Empty(SandboxRequestInvariants.CheckRequest(c.Request, run));
        }
    }

    // ---- The invariant catches any other PSModulePath.

    [Theory]
    [InlineData(@"WindowsPowerShell\Modules;C:\Program Files\WindowsPowerShell\Modules;C:\Windows\System32\WindowsPowerShell\v1.0\Modules")]
    [InlineData(@"C:\Program Files\WindowsPowerShell\Modules\;C:\Windows\System32\WindowsPowerShell\v1.0\Modules")]
    [InlineData(@"C:\Users\alice\repo\WindowsPowerShell\Modules;C:\Program Files\WindowsPowerShell\Modules;C:\Windows\System32\WindowsPowerShell\v1.0\Modules")]
    [InlineData(@";C:\Program Files\WindowsPowerShell\Modules;C:\Windows\System32\WindowsPowerShell\v1.0\Modules")]
    public void TheInvariantCatchesAnyOtherPSModulePath(string value)
    {
        var (c, run) = Compile(TargetOs.Windows, CredentialMode.ClaudeSubscription);
        var request = (JsonObject)c.Request.DeepClone();
        request["process"]!["env"] = new JsonArray(EnvLines(c).Select(e => (JsonNode?)(e.StartsWith("PSModulePath=", StringComparison.Ordinal) ? "PSModulePath=" + value : e)).ToArray());
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains("PSModulePath", StringComparison.Ordinal));
    }

    [Fact]
    public void TheInvariantCatchesASecondPSModulePathInAnotherCase()
    {
        var (c, run) = Compile(TargetOs.Windows, CredentialMode.ClaudeSubscription);
        var request = (JsonObject)c.Request.DeepClone();
        ((JsonArray)request["process"]!["env"]!).Add(@"psmodulepath=WindowsPowerShell\Modules");
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains("psmodulepath", StringComparison.Ordinal));
    }

    [Fact]
    public void TheInvariantCatchesAPSModulePathOffWindows()
    {
        var (c, run) = Compile(TargetOs.Linux, CredentialMode.ClaudeApiKey);
        var request = (JsonObject)c.Request.DeepClone();
        ((JsonArray)request["process"]!["env"]!).Add("PSModulePath=" + AgentPresets.WindowsPowerShellModulePath);
        Assert.Contains(SandboxRequestInvariants.CheckRequest(request, run), p => p.Contains("PSModulePath", StringComparison.Ordinal));
    }
}
