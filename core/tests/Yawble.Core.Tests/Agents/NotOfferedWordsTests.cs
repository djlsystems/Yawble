using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The same words on Windows, macOS and Linux for the agent that is not offered and for Grok Build (xAI) when only grok 2.x
/// is installed; only the install command differs. Fakes only: a scripted 'grok --version', no real grok, no network.
/// </summary>
public class NotOfferedWordsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<TargetOs> Systems => new() { TargetOs.Windows, TargetOs.MacOS, TargetOs.Linux };

    private static string Command(TargetOs os) => os == TargetOs.Windows ? "irm https://x.ai/cli/install.ps1 | iex" : "curl -fsSL https://x.ai/cli/install.sh | bash";

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task OnlyGrok2xInstalled_TheGrokBuildCardSaysItNeeds1xAndHowToInstallIt_WithTheSameSentence(TargetOs os)
    {
        var grok = await new GrokDetector().DetectAsync(GrokNotOnWindowsTests.Computer(os, GrokUnifiedTests.UnifiedVersion).Host(), Ct);
        const string sentence = "Grok Build (xAI) needs Grok 1.0.x, but only Grok 2.x is installed on this computer (grok 2.0.9). To install Grok 1.0.x, run in a terminal: ";
        Assert.Equal(sentence + Command(os), grok.WrongAgent);
        Assert.False(grok.NotOnThisSystem);
        Assert.DoesNotContain("Windows", grok.WrongAgent);
        Assert.DoesNotContain("GROK_VERSION", grok.WrongAgent);
        var choice = AgentReadiness.Of(AgentClis.Grok, grok);
        Assert.Equal(new Yawble.Core.Bus.AgentChoice(AgentClis.Grok, false, grok.WrongAgent!), choice);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task NoGrokInstalled_TheInstallHelpIsTheSameWords_ExceptTheCommand(TargetOs os)
    {
        var none = await new GrokDetector().DetectAsync(GrokNotOnWindowsTests.Computer(os, null).Host(), Ct);
        Assert.Equal(new GrokDetector().InstallHelp(TargetOs.Linux).Replace(Command(TargetOs.Linux), Command(os)), none.InstallHelp);
        Assert.Contains("This agent needs Grok 1.0.x.", none.InstallHelp);
        Assert.DoesNotContain("GROK_VERSION", none.InstallHelp);
        Assert.DoesNotContain("Windows", none.InstallHelp);
        Assert.Equal(os == TargetOs.Windows ? GrokDetector.WindowsInstall : GrokDetector.PosixInstall, GrokDetector.InstallCommand(os));
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task OnlyGrok1xInstalled_TheNotOfferedAgentGivesTheNotice_OnWindowsAndWithTheVersionNamedElsewhere(TargetOs os)
    {
        var unified = await new GrokUnifiedDetector().DetectAsync(GrokNotOnWindowsTests.Computer(os, GrokUnifiedTests.LegacyVersion).Host(), Ct);
        Assert.Equal(os == TargetOs.Windows ? AgentClis.GrokUnifiedNotice : "grok 1.0.100 is installed, and Grok (unified) needs Grok 2.x. " + AgentClis.GrokUnifiedNotice,
            unified.WrongAgent);
        Assert.EndsWith(AgentClis.GrokUnifiedNotice, unified.WrongAgent);
        Assert.DoesNotContain("'Grok'", unified.WrongAgent);
    }

    [Fact]
    public void TheInstallCommandHasNoVersion_AndNoWordNamesJustGrokForTheAgent()
    {
        Assert.Equal("irm https://x.ai/cli/install.ps1 | iex", GrokDetector.WindowsInstall);
        Assert.Equal("curl -fsSL https://x.ai/cli/install.sh | bash", GrokDetector.PosixInstall);
        var install = InstallCommands.For(AgentCli.Grok)![^1];
        Assert.StartsWith(GrokDetector.WindowsInstall + ";", install);
        Assert.DoesNotContain("GROK_VERSION", install);
        Assert.DoesNotContain(typeof(GrokDetector).GetFields().Select(f => f.Name), n => n == "WindowsVersion");

        foreach (var cli in Enum.GetValues<AgentCli>().Where(c => c.IsGrok()))
            Assert.DoesNotMatch(@"^Grok$", cli.DisplayName());
        Assert.Equal(["Grok Build (xAI)", "Grok (unified)"], new[] { AgentCli.Grok.DisplayName(), AgentCli.GrokUnified.DisplayName() });
    }
}
