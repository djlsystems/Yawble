using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// With only the legacy grok 1.0.x installed, the "Grok (unified)" agent is not ready: its readiness says the installed
/// version and that it needs Grok 2.x, while the "Grok" agent stays ready. With 2.x installed it is the other way round.
/// On Linux: on Windows the unified agent never runs (<see cref="GrokNotOnWindowsTests"/>).
/// Fakes only: a scripted 'grok --version', no grok, no network.
/// </summary>
public class GrokLegacyOnlyReadinessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeHost LinuxGrok(string versionOutput)
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u")
            .File("/home/u/.grok/downloads/grok-x", FakeHost.Elf)
            .Link("/home/u/.grok/bin/grok", "../downloads/grok-x")
            .File("/home/u/.grok/auth.json", SignInTests.GrokAuthJson)
            .OnPath("/home/u/.grok/bin", "/usr/bin");
        f.VersionOutput = versionOutput;
        return f;
    }

    private static async Task<(AgentChoice Legacy, AgentChoice Unified, DetectedCli UnifiedCli)> Readiness(string versionOutput)
    {
        var legacy = await new GrokDetector().DetectAsync(LinuxGrok(versionOutput).Host(), Ct);
        var unified = await new GrokUnifiedDetector().DetectAsync(LinuxGrok(versionOutput).Host(), Ct);
        return (AgentReadiness.Of(AgentClis.Grok, legacy), AgentReadiness.Of(AgentClis.GrokUnified, unified), unified);
    }

    [Theory]
    [InlineData("grok 1.0.100 (a43f92cc35ed) [stable]")]
    [InlineData("grok 1.0.100 (a43f92cc35ed)")]
    [InlineData("grok 1.0.100")]
    [InlineData("\uFEFFgrok 1.0.100 (a43f92cc35ed) [stable]\r\n")]
    // An update notice naming a 2.x or 3.x before the real, unmarked 1.0.100 line.
    [InlineData("grok 3.0.0 is available\ngrok 1.0.100 (a43f92cc35ed)")]
    [InlineData("WARNING: grok 2.1.0 is available\r\ngrok 1.0.100 (a43f92cc35ed)\r\n")]
    // A [unified] marker on a line with no version names nothing.
    [InlineData("[unified]\ngrok 1.0.100 (a43f92cc35ed)")]
    [InlineData("grok [unified]\ngrok 1.0.100 (a43f92cc35ed)")]
    public async Task OnlyLegacy100Installed_UnifiedNeedsGrok2x_LegacyReady(string output)
    {
        var (legacy, unified, cli) = await Readiness(output);

        Assert.True(cli.Found);
        Assert.Equal(GrokDetector.Legacy, cli.Variant);
        Assert.False(unified.Ready);
        Assert.Equal("grok 1.0.100 is installed; Grok (unified) needs Grok 2.x. Set the team or member to the 'Grok' agent, which runs 1.0.x.", unified.Detail);
        Assert.Equal(cli.WrongAgent, unified.Detail);
        Assert.Contains(cli.WrongAgent!, cli.Problems);

        Assert.True(legacy.Ready, legacy.Detail);
        Assert.Contains("1.0.100", legacy.Detail);
    }

    [Theory]
    [InlineData("grok 2.0.9 (a43f92cc35ed, public 1.0.100) [unified]")]
    [InlineData("grok 2.0.9 (a43f92cc35ed, public 1.0.100)")]
    [InlineData("grok 1.0.100 (x) [unified]")]
    [InlineData("grok 4.0.0 is available\ngrok 2.0.9 (a43f92cc35ed, public 1.0.100)")]
    public async Task Grok2xInstalled_UnifiedReady_LegacyNot(string output)
    {
        var (legacy, unified, cli) = await Readiness(output);

        Assert.True(unified.Ready, unified.Detail);
        Assert.Null(cli.WrongAgent);
        Assert.DoesNotContain("needs Grok 2.x", unified.Detail);

        Assert.False(legacy.Ready);
        Assert.StartsWith("The Grok CLI on this computer is ", legacy.Detail);
        Assert.Contains(", the unified CLI (grok 2.x). The 'Grok' agent needs Grok 1.0.x. "
            + "The 'Grok (unified)' agent is the agent for Grok 2.x and works only if this computer already has a Grok (xAI) sign-in.", legacy.Detail);
        Assert.DoesNotContain("press Sign in", legacy.Detail);
        Assert.DoesNotContain("grok login", legacy.Detail);
    }

    [Fact]
    public async Task UnknownVersion_RefusesNeitherAgentOnTheBuild()
    {
        var (legacy, unified, cli) = await Readiness("not grok at all");
        Assert.Null(cli.WrongAgent);
        Assert.True(unified.Ready, unified.Detail);
        Assert.True(legacy.Ready, legacy.Detail);
    }

    [Fact]
    public void Of_TheWrongBuildWinsOverTheSignIn_ButNotOverNotInstalled()
    {
        var wrong = "grok 1.0.100 is installed; Grok (unified) needs Grok 2.x.";
        var signedOut = new DetectedCli(AgentClis.GrokUnified, true, "grok", "grok", "1.0.100", "native", [], [], [wrong], "")
        { WrongAgent = wrong, SignIn = null };
        Assert.Equal(new AgentChoice(AgentClis.GrokUnified, false, wrong), AgentReadiness.Of(AgentClis.GrokUnified, signedOut));

        var missing = signedOut with { Found = false };
        Assert.Equal("not installed on this computer", AgentReadiness.Of(AgentClis.GrokUnified, missing).Detail);

        // An empty reason is no reason: the sign-in decides as before.
        Assert.Equal("the app does not know how to use its sign-in", AgentReadiness.Of(AgentClis.GrokUnified, signedOut with { WrongAgent = "" }).Detail);
    }
}
