using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The real claude and grok installed on this machine, through the real filesystem and a real "--version" (with a
/// throwaway HOME and auto-update off).
/// <para>Trait Category=HostCli: run with the HostCli filter (scripts/test-all.sh's
/// header shows it) on each machine whose CLI layout is being checked. Set YAWBLE_HOSTCLI_EXPECT ("&lt;cliId&gt;:&lt;InstallKind&gt; ..." e.g. "claude:native grok:native"): each listed
/// CLI MUST be found with that install kind ("grok:native" alone is enough). A CLI not listed there (or every CLI, when the variable is unset, as on
/// a developer machine) is skipped, with the reason, when it is not installed.</para>
/// <para>"grok" and "grok-unified" are the two agents for the one grok command: 1.0.x runs as "grok", 2.x as "grok-unified".
/// Both find the same program; the agent that cannot run the installed build has WrongAgent set and that one text as its
/// only problem, the other has no problem.</para>
/// </summary>
[Trait("Category", "HostCli")]
public class RealHostDetectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>YAWBLE_HOSTCLI_EXPECT parsed into cliId -> InstallKind; empty when unset.</summary>
    internal static IReadOnlyDictionary<string, string> Expected(string? raw) =>
        (raw ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split(':', 2))
            .ToDictionary(p => p[0], p => p.Length == 2 ? p[1] : "", StringComparer.Ordinal);

    private static IReadOnlyDictionary<string, string> ExpectedHere =>
        Expected(Environment.GetEnvironmentVariable("YAWBLE_HOSTCLI_EXPECT"));

    [Theory]
    [InlineData("claude")]
    [InlineData("grok")]
    [InlineData("grok-unified")]
    public async Task TheCliInstalledOnThisHostIsDetectedWithItsRealFolders(string cliId)
    {
        var all = await CliDetectorRegistry.ForThisHost().DetectAllAsync(Ct);
        var cli = all.Single(d => d.CliId == cliId);
        TestContext.Current.SendDiagnosticMessage($"{cliId}: {System.Text.Json.JsonSerializer.Serialize(cli)}");

        if (ExpectedHere.TryGetValue(cliId, out var kind))
        {
            Assert.True(cli.Found, $"YAWBLE_HOSTCLI_EXPECT lists {cliId}:{kind} but it was not found ({string.Join("; ", cli.Problems)})");
            Assert.Equal(kind, cli.InstallKind);
        }
        else
        {
            Assert.SkipUnless(cli.Found, $"{cliId} is not installed on this host ({string.Join("; ", cli.Problems)})");
        }

        Assert.True(File.Exists(cli.ExecutablePath), cli.ExecutablePath);
        // Inside an agent's sandbox the person's own CLI may be found but not run (its "--version" gives nothing).
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox && string.IsNullOrWhiteSpace(cli.Version) && !ExpectedHere.ContainsKey(cliId),
            $"{cliId} is installed but did not run inside this agent's sandbox (no version); run the HostCli tests outside the sandbox");
        Assert.False(string.IsNullOrWhiteSpace(cli.Version), $"{cliId} reported no version");
        Assert.Matches(@"^\d+\.\d+\.\d+", cli.Version);
        Assert.NotEmpty(cli.ReadOnlyFolders);
        Assert.All(cli.ReadOnlyFolders, f => Assert.True(Directory.Exists(f), f));
        // The program lies inside one of its grants (after links), and no grant is the home folder or above it.
        Assert.Contains(cli.ReadOnlyFolders, f => Paths.Under(cli.ExecutablePath!, f));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.DoesNotContain(cli.ReadOnlyFolders, f => Paths.Same(home, f) || Paths.Under(home, f));
        Assert.Contains(Path.Combine(home, "." + (IsGrok(cliId) ? "grok" : cliId)), cli.ConfigFolders);
        Assert.Empty(ConfigInsideGrants(cli));
        Assert.Empty(ProblemFaults(cli));
        if (IsGrok(cliId) && !string.IsNullOrWhiteSpace(cli.Version))
            Assert.Empty(BuildFaults(all.Single(d => d.CliId == AgentClis.Grok), all.Single(d => d.CliId == AgentClis.GrokUnified)));
    }

    /// <summary>Every CLI YAWBLE_HOSTCLI_EXPECT names is one the app detects (a typo there would otherwise test nothing).</summary>
    [Fact]
    public async Task EveryExpectedCliIsOneTheAppDetects()
    {
        var expected = ExpectedHere;
        Assert.SkipWhen(expected.Count == 0, "YAWBLE_HOSTCLI_EXPECT is not set (set it when running the HostCli filter)");
        var ids = (await CliDetectorRegistry.ForThisHost().DetectAllAsync(Ct)).Select(d => d.CliId).ToHashSet();
        Assert.All(expected, e =>
        {
            Assert.Contains(e.Key, ids);
            Assert.Contains(e.Value, new[] { "native", "npm", "homebrew", "winget", "other" });
        });
    }

    [Fact]
    public void ExpectParsesPairs()
    {
        Assert.Empty(Expected(null));
        Assert.Empty(Expected("  "));
        var e = Expected(" claude:native  grok:native ");
        Assert.Equal("native", e["claude"]);
        Assert.Equal("native", e["grok"]);
        Assert.Equal(2, e.Count);
    }

    [Fact]
    public void GrantsMayNotReachConfigFoldersExceptGrokProgramFolder()
    {
        var home = Path.Combine(Path.GetTempPath(), "h");
        string P(params string[] parts) => Path.Combine([home, .. parts]);
        DetectedCli Cli(string id, string[] grants, string[] configs) =>
            new(id, true, null, null, "1.0.0", "native", grants, configs, [], "");

        var grokProgram = P(".grok", OperatingSystem.IsWindows() ? "bin" : "downloads");
        Assert.Empty(ConfigInsideGrants(Cli("grok", [grokProgram], [P(".grok")])));
        Assert.Single(ConfigInsideGrants(Cli("grok", [P(".grok", "sessions")], [P(".grok")])));
        Assert.Single(ConfigInsideGrants(Cli("grok", [P(".grok")], [P(".grok")])));
        Assert.Empty(ConfigInsideGrants(Cli("grok-unified", [grokProgram], [P(".grok")])));
        Assert.Single(ConfigInsideGrants(Cli("grok-unified", [P(".grok", "sessions")], [P(".grok")])));
        Assert.Single(ConfigInsideGrants(Cli("grok-unified", [P(".grok")], [P(".grok")])));
        Assert.Single(ConfigInsideGrants(Cli("claude", [P(".claude", "local")], [P(".claude"), P(".claude.json")])));
        Assert.Equal(2, ConfigInsideGrants(Cli("claude", [home], [P(".claude"), P(".claude.json")])).Count);
        Assert.Empty(ConfigInsideGrants(Cli("claude", [P(".local", "share", "claude", "versions")], [P(".claude"), P(".claude.json")])));
    }

    private static async Task<(DetectedCli Grok, DetectedCli Unified)> DetectFake(string? versionOutput, TargetOs os = TargetOs.Linux)
    {
        var host = new FakeHost(os, os == TargetOs.Windows ? @"C:\Users\u" : "/home/u");
        if (versionOutput is not null && os != TargetOs.Windows)
        {
            host.File("/home/u/.grok/downloads/grok-x", FakeHost.Elf).Link("/home/u/.grok/bin/grok", "../downloads/grok-x").OnPath("/home/u/.grok/bin", "/usr/bin");
            host.VersionOutput = versionOutput;
        }
        else if (versionOutput is not null)
        {
            host.File(@"C:\Users\u\.grok\bin\grok.exe", FakeHost.Pe).OnPath(@"C:\Users\u\.grok\bin");
            host.VersionOutput = versionOutput;
        }
        host.Vars["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local";
        return (await new GrokDetector().DetectAsync(host.Host(), Ct), await new GrokUnifiedDetector().DetectAsync(host.Host(), Ct));
    }

    [Fact]
    public async Task Grok1x_OnlyTheUnifiedAgentIsWrong_AndTheRuleHolds()
    {
        var (grok, unified) = await DetectFake(GrokUnifiedTests.LegacyVersion);
        Assert.Null(grok.WrongAgent);
        Assert.NotNull(unified.WrongAgent);
        Assert.Empty(BuildFaults(grok, unified));
    }

    [Fact]
    public async Task Grok2x_OnlyTheLegacyAgentIsWrong_AndTheRuleHolds()
    {
        var (grok, unified) = await DetectFake(GrokUnifiedTests.UnifiedVersion);
        Assert.NotNull(grok.WrongAgent);
        Assert.Null(unified.WrongAgent);
        Assert.Empty(BuildFaults(grok, unified));
    }

    [Fact]
    public async Task OnWindows_TheUnifiedAgentIsAlwaysWrong_AndTheRuleHolds()
    {
        var (grok, unified) = await DetectFake(GrokUnifiedTests.UnifiedVersion, TargetOs.Windows);
        Assert.NotNull(grok.WrongAgent);
        Assert.NotNull(unified.WrongAgent);
        Assert.Empty(BuildFaults(grok, unified));
        Assert.NotEmpty(BuildFaults(grok, unified with { WrongAgent = null, Problems = [] }));

        (grok, unified) = await DetectFake(GrokUnifiedTests.LegacyVersion, TargetOs.Windows);
        Assert.Null(grok.WrongAgent);
        Assert.NotNull(unified.WrongAgent);
        Assert.Empty(BuildFaults(grok, unified));
    }

    [Fact]
    public async Task NoGrok_BothAgentsHaveNoWrongAgent_AndTheRuleHolds()
    {
        var (grok, unified) = await DetectFake(null);
        Assert.False(grok.Found);
        Assert.Null(grok.WrongAgent);
        Assert.Null(unified.WrongAgent);
        Assert.Empty(BuildFaults(grok, unified));
    }

    [Fact]
    public async Task TheRuleFails_OnAnExtraProblemBesideWrongAgent_OnAProblemWithNoWrongAgent_AndWhenBothOrNeitherAreWrong()
    {
        var (grok, unified) = await DetectFake(GrokUnifiedTests.UnifiedVersion);
        Assert.NotEmpty(ProblemFaults(grok with { Problems = [.. grok.Problems, "something else"] }));
        Assert.NotEmpty(ProblemFaults(grok with { Problems = [] }));
        Assert.NotEmpty(ProblemFaults(unified with { Problems = ["a problem"] }));
        Assert.NotEmpty(BuildFaults(grok, unified with { WrongAgent = grok.WrongAgent, Problems = grok.Problems }));
        Assert.NotEmpty(BuildFaults(grok with { WrongAgent = null, Problems = [] }, unified));
    }
    /// <summary>
    /// Grants that reach a config/credential folder: a grant that is, or lies inside, a config folder, or one that
    /// contains a config folder. The one allowed case is Grok's own program folder inside ~/.grok: ~/.grok/downloads
    /// (macOS, Linux: the bin entries are links into it) and ~\.grok\bin (Windows: install.ps1 copies grok.exe there).
    /// The launcher keeps the rest of ~/.grok blocked.
    /// </summary>
    internal static IReadOnlyList<string> ConfigInsideGrants(DetectedCli cli)
    {
        var bad = new List<string>();
        foreach (var grant in cli.ReadOnlyFolders)
        foreach (var config in cli.ConfigFolders)
        {
            if (Paths.Under(config, grant)) bad.Add($"{grant} contains {config}");
            else if (Paths.Same(grant, config)) bad.Add($"{grant} is {config}");
            else if (Paths.Under(grant, config) && !AllowedInside(cli.CliId, grant, config)) bad.Add($"{grant} is inside {config}");
        }
        return bad;
    }

    private static bool IsGrok(string cliId) => cliId is AgentClis.Grok or AgentClis.GrokUnified;

    /// <summary>
    /// What is wrong with a CLI's Problems: when the other Grok build is installed (WrongAgent set), Problems is exactly
    /// that one text; otherwise Problems is empty. Empty list = fine.
    /// </summary>
    internal static IReadOnlyList<string> ProblemFaults(DetectedCli cli) =>
        cli.WrongAgent is { } wrong
            ? (cli.Problems.Count == 1 && cli.Problems[0] == wrong ? [] : [$"{cli.CliId}: WrongAgent is set, so Problems must be exactly that text, but it is: {string.Join("; ", cli.Problems)}"])
            : cli.Problems.Select(p => $"{cli.CliId}: problem with no WrongAgent: {p}").ToList();

    /// <summary>
    /// When grok was found and its version read, exactly one of the two Grok agents has no WrongAgent and the other has
    /// one; each one's Problems follow <see cref="ProblemFaults"/>. Where the unified agent cannot run on the system
    /// (Windows), it always has one, whatever the other has.
    /// </summary>
    internal static IReadOnlyList<string> BuildFaults(DetectedCli grok, DetectedCli unified)
    {
        var faults = ProblemFaults(grok).Concat(ProblemFaults(unified)).ToList();
        if (unified.NotOnThisSystem)
        {
            if (unified.Found && unified.WrongAgent is null) faults.Add("grok-unified cannot run on this system, but has no WrongAgent");
        }
        else if (grok.Found && unified.Found && !string.IsNullOrWhiteSpace(grok.Version) && !string.IsNullOrWhiteSpace(unified.Version)
            && (grok.WrongAgent is null) == (unified.WrongAgent is null))
            faults.Add($"exactly one agent must have WrongAgent set, but grok has {(grok.WrongAgent is null ? "none" : "one")} and grok-unified has {(unified.WrongAgent is null ? "none" : "one")}");
        return faults;
    }

    private static bool AllowedInside(string cliId, string grant, string config) =>
        IsGrok(cliId)
        && Path.GetFileName(config.TrimEnd(Path.DirectorySeparatorChar)) == ".grok"
        && Paths.Same(grant, Path.Combine(config, OperatingSystem.IsWindows() ? "bin" : "downloads"));

    private static class Paths
    {
        private static StringComparison Cmp => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private static string Norm(string p) => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        public static bool Same(string a, string b) => string.Equals(Norm(a), Norm(b), Cmp);

        /// <summary>path lies strictly inside folder.</summary>
        public static bool Under(string path, string folder) =>
            Norm(path).StartsWith(Norm(folder) + Path.DirectorySeparatorChar, Cmp);
    }
}
