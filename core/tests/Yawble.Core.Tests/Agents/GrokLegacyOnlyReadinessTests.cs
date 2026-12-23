using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// With grok 1.0.x installed, the one Grok agent is not ready: its readiness says the installed version, that Yawble needs
/// Grok 2.x and how to update (xAI's installer for this system, https://x.ai/cli). With 2.x installed it is ready.
/// Fakes only: a scripted 'grok --version', no grok, no network.
/// </summary>
public class GrokLegacyOnlyReadinessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static FakeHost WindowsGrok(string versionOutput)
    {
        var f = new FakeHost(TargetOs.Windows, @"C:\Users\u")
            .File(@"C:\Users\u\.grok\bin\grok.exe", FakeHost.Pe)
            .File(@"C:\Users\u\.grok\auth.json", SignInTests.GrokAuthJson)
            .OnPath(@"C:\Users\u\.grok\bin");
        f.Vars["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local";
        f.VersionOutput = versionOutput;
        return f;
    }

    private static async Task<(AgentChoice Choice, DetectedCli Cli)> Readiness(string versionOutput)
    {
        var cli = await new GrokDetector().DetectAsync(WindowsGrok(versionOutput).Host(), Ct);
        return (AgentReadiness.Of(AgentClis.Grok, cli), cli);
    }

    public const string WindowsWrongAgent =
        "grok 1.0.100 is installed; Yawble needs Grok 2.x. To update, run xAI's installer: irm https://x.ai/cli/install.ps1 | iex (see https://x.ai/cli).";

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
    public async Task Grok100Installed_NeedsGrok2x_WithTheWayToUpdate(string output)
    {
        var (choice, cli) = await Readiness(output);

        Assert.True(cli.Found);
        Assert.Equal(GrokDetector.Legacy, cli.Variant);
        Assert.False(choice.Ready);
        Assert.Equal(WindowsWrongAgent, choice.Detail);
        Assert.Equal(cli.WrongAgent, choice.Detail);
        Assert.Contains(cli.WrongAgent!, cli.Problems);
        // No button that cannot help: no sign-in command, and nothing says 1.0.x is something to install or sign in to.
        Assert.Null(cli.SignIn!.SignInCommand);
        Assert.DoesNotContain("Grok (unified)", choice.Detail);
        Assert.DoesNotContain("grok update", choice.Detail);
        Assert.DoesNotContain("grok login", choice.Detail);
    }

    [Theory]
    [InlineData("grok 1.0.100 (a43f92cc35ed) [stable]", false)]
    [InlineData("grok 2.0.9 (a43f92cc35ed, public 1.0.100) [unified]", true)]
    public async Task TheUpdateWordsNameTheInstallerOfThisSystem(string output, bool ready)
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u").File("/home/u/.grok/bin/grok", FakeHost.Elf).File("/home/u/.grok/auth.json", SignInTests.GrokAuthJson).OnPath("/home/u/.grok/bin");
        f.VersionOutput = output;
        var cli = await new GrokDetector().DetectAsync(f.Host(), Ct);
        Assert.Equal(ready, AgentReadiness.Of(AgentClis.Grok, cli).Ready);
        if (ready) Assert.Null(cli.WrongAgent);
        else Assert.Equal("grok 1.0.100 is installed; Yawble needs Grok 2.x. To update, run xAI's installer: curl -fsSL https://x.ai/cli/install.sh | bash (see https://x.ai/cli).", cli.WrongAgent);
    }

    [Theory]
    [InlineData("grok 2.0.9 (a43f92cc35ed, public 1.0.100) [unified]")]
    [InlineData("grok 2.0.9 (a43f92cc35ed, public 1.0.100)")]
    [InlineData("grok 1.0.100 (x) [unified]")]
    [InlineData("grok 4.0.0 is available\ngrok 2.0.9 (a43f92cc35ed, public 1.0.100)")]
    public async Task Grok2xInstalled_IsReady(string output)
    {
        var (choice, cli) = await Readiness(output);

        Assert.True(choice.Ready, choice.Detail);
        Assert.Null(cli.WrongAgent);
        Assert.DoesNotContain("needs Grok 2.x", choice.Detail);
    }

    [Fact]
    public async Task UnknownVersion_DoesNotRefuseOnTheBuild()
    {
        var (choice, cli) = await Readiness("not grok at all");
        Assert.Null(cli.WrongAgent);
        Assert.True(choice.Ready, choice.Detail);
    }

    [Fact]
    public void Of_TheWrongBuildWinsOverTheSignIn_ButNotOverNotInstalled()
    {
        var wrong = WindowsWrongAgent;
        var signedOut = new DetectedCli(AgentClis.Grok, true, "grok", "grok", "1.0.100", "native", [], [], [wrong], "")
        { WrongAgent = wrong, SignIn = null };
        Assert.Equal(new AgentChoice(AgentClis.Grok, false, wrong), AgentReadiness.Of(AgentClis.Grok, signedOut));

        var missing = signedOut with { Found = false };
        Assert.Equal("not installed on this computer", AgentReadiness.Of(AgentClis.Grok, missing).Detail);

        // An empty reason is no reason: the sign-in decides as before.
        Assert.Equal("the app does not know how to use its sign-in", AgentReadiness.Of(AgentClis.Grok, signedOut with { WrongAgent = "" }).Detail);
    }
}