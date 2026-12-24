using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Finding yawble-agent on a fake host (every OS, from any OS): its installers' folders, the read-only grant, the config
/// folders reported for blocking, and its "--version" probe (update check off), including the output a real terminal can
/// add around the version line. Fakes only.
/// </summary>
public class YawbleAgentDetectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<DetectedCli> Detect(FakeHost f) => new YawbleAgentDetector().DetectAsync(f.Host(), Ct);

    private static FakeHost Win() => new FakeHost(TargetOs.Windows, @"C:\Users\u")
    {
        Vars = { ["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local", ["USERPROFILE"] = @"C:\Users\u" },
    };

    [Fact]
    public void TheRegistry_ListsIt_Last()
    {
        Assert.Equal(AgentClis.YawbleAgent, CliDetectorRegistry.Default[^1].CliId);
        // Every agent that runs, in the ids' order: one that does not run has no detector.
        Assert.Equal(AgentClis.Ids.Where(id => AgentClis.RunRefusal(id) is null), CliDetectorRegistry.Default.Select(d => d.CliId));
    }

    [Fact]
    public async Task Windows_InstallPs1Folder_IsFoundOffPath_AndOnlyItsFolderIsGranted()
    {
        var f = Win().File(@"C:\Users\u\AppData\Local\Programs\yawble-agent\yawble-agent.exe", FakeHost.Pe);
        f.VersionOutput = "yawble-agent 2026.12.05.1\n";

        var c = await Detect(f);

        Assert.True(c.Found);
        Assert.Equal("yawble-agent", c.CliId);
        Assert.Equal(@"C:\Users\u\AppData\Local\Programs\yawble-agent\yawble-agent.exe", c.ExecutablePath);
        Assert.Equal("native", c.InstallKind);
        Assert.Equal([@"C:\Users\u\AppData\Local\Programs\yawble-agent"], c.ReadOnlyFolders);
        Assert.Equal([@"C:\Users\u\.yawble-agent"], c.ConfigFolders);
        Assert.Equal("2026.12.05.1", c.Version);
        // Off PATH: found, with the hint to add the folder.
        Assert.Contains(c.Problems, p => p.Contains("not on your PATH", StringComparison.Ordinal));
        var probe = Assert.Single(f.Probes);
        Assert.Equal(["--version"], probe.Arguments);
        Assert.Equal("1", probe.Environment["YAWBLE_AGENT_NO_UPDATE"]);
        Assert.Null(c.SignIn); // the app does not use a Yawble Agent sign-in yet
    }

    [Theory]
    [InlineData(TargetOs.Linux, "/home/u")]
    [InlineData(TargetOs.MacOS, "/Users/u")]
    public async Task LinuxAndMac_LocalBin_OnPath_IsFound(TargetOs os, string home)
    {
        var f = new FakeHost(os, home).File(home + "/.local/bin/yawble-agent", os == TargetOs.MacOS ? FakeHost.MachO : FakeHost.Elf)
            .OnPath("/usr/bin", home + "/.local/bin");
        f.VersionOutput = "yawble-agent 2026.12.05.1+dev.cd09ae6.dirty\n";

        var c = await Detect(f);

        Assert.True(c.Found);
        Assert.Equal(home + "/.local/bin/yawble-agent", c.ExecutablePath);
        Assert.Equal([home + "/.local/bin"], c.ReadOnlyFolders);
        Assert.Equal("2026.12.05.1", c.Version); // the number; a dev build's +dev.<sha> is not part of it
        Assert.Empty(c.Problems);
    }

    [Fact]
    public async Task ACustomHome_IsReportedForBlockingToo()
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u") { Vars = { ["YAWBLE_AGENT_HOME"] = "/data/ya" } }
            .File("/usr/local/bin/yawble-agent", FakeHost.Elf).OnPath("/usr/local/bin");
        f.VersionOutput = "yawble-agent 2026.12.05.1";
        var c = await Detect(f);
        Assert.Equal(["/home/u/.yawble-agent", "/data/ya"], c.ConfigFolders);
    }

    [Fact]
    public async Task NotInstalled_SaysHowToInstallIt()
    {
        var c = await Detect(new FakeHost(TargetOs.Linux, "/home/u").OnPath("/usr/bin"));
        Assert.False(c.Found);
        Assert.Contains("cloud.yawble.ai/agent", c.InstallHelp);
        var w = await Detect(Win());
        Assert.Contains("install.ps1", w.InstallHelp);
    }

    public static TheoryData<string, string?> VersionOutputs() => new()
    {
        { "yawble-agent 2026.12.05.1\n", "2026.12.05.1" },
        { "yawble-agent 2026.12.05.1\r\n", "2026.12.05.1" },
        { "\uFEFFyawble-agent 2026.12.05.1\n", "2026.12.05.1" },                                         // a byte order mark
        { "WARNING: config.json is world-readable\nyawble-agent 2026.12.05.1\n", "2026.12.05.1" },  // a warning first
        { "[INFO] using cached models\n\nyawble-agent 2026.12.05.1\n", "2026.12.05.1" },
        // An update notice naming a newer version, before the real, unmarked version line: never the notice's version.
        { "yawble-agent 2026.12.09.3 is available\nyawble-agent 2026.12.05.1\n", "2026.12.05.1" },
        { "Update available: 2026.12.09.3 — run /update\nyawble-agent 2026.12.05.1\n", "2026.12.05.1" },
        { "YAWBLE-AGENT  v2026.12.05.1 \n", "2026.12.05.1" },                                         // letter case, a v, padding
        { "yawble-agent 0.0.0+dev.unknown\n", "0.0.0+dev.unknown" },
        // Not its version line: no version, or a notice alone.
        { "yawble-agent\n", null },
        { "yawble-agent 2026.12.09.3 is available\n", null },
        { "Update available: 2026.12.09.3 — run /update\n", null },
        { "2026.12.05.1\n", null },
        { "grok 1.0.100 (a43f92cc35ed) [stable]\n", null },
        { "", null },
    };

    [Theory]
    [MemberData(nameof(VersionOutputs))]
    public async Task TheVersion_IsReadFromItsOwnVersionLineOnly(string output, string? version)
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u").File("/usr/bin/yawble-agent", FakeHost.Elf).OnPath("/usr/bin");
        f.VersionOutput = output;
        var c = await Detect(f);
        Assert.True(c.Found);
        Assert.Equal(version, c.Version);
        if (version is null)
        {
            Assert.Contains(c.Problems, p => p.Contains("does not look like Yawble Agent", StringComparison.Ordinal));
            Assert.Contains(c.Problems, p => p.Contains("printed no version number", StringComparison.Ordinal));
        }
        else Assert.Empty(c.Problems);
    }

    [Fact]
    public async Task AFailingVersionProbe_IsAProblem_WithItsFirstLine()
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u").File("/usr/bin/yawble-agent", FakeHost.Elf).OnPath("/usr/bin");
        f.Respond = _ => new CliProbeResult(2, "", "unknown flag: --version\n", false);
        var c = await Detect(f);
        Assert.Null(c.Version);
        Assert.Contains(c.Problems, p => p.Contains("exit code 2", StringComparison.Ordinal) && p.Contains("unknown flag", StringComparison.Ordinal));
    }

    [Fact]
    public void Readiness_IsNotReady_UntilTheAppKnowsItsSignIn()
    {
        var found = TestClis.Found("yawble-agent", "/usr/bin/yawble-agent", ["/usr/bin"], ["/home/u/.yawble-agent"], version: "2026.12.05.1");
        var choice = AgentReadiness.Of("yawble-agent", found);
        Assert.False(choice.Ready);
        Assert.Equal("the app does not know how to use its sign-in", choice.Detail);
        Assert.Equal("not installed on this computer", AgentReadiness.Of("yawble-agent", TestClis.Missing("yawble-agent")).Detail);
    }
}
