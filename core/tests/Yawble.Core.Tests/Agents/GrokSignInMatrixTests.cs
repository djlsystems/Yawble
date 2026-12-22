using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Every auth.json state with grok 1.0.x and with grok 2.x installed, for both agents: status, exact text and sign-in command.
/// Fakes only: no grok runs, no real auth.json is read.
/// </summary>
public class GrokSignInMatrixTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Need = "To use Grok in Yawble now, you need Grok 1.0.x with the Grok agent.";
    private const string Middle = "Signing in to Grok 2.x can save a Cursor sign-in, which Yawble cannot use yet.";
    private const string AuthFile = "/home/u/.grok/auth.json";

    private static readonly DateTimeOffset Now = new(2026, 11, 22, 15, 0, 0, TimeSpan.Zero);
    private static readonly long Past = Now.AddHours(-1).ToUnixTimeSeconds();

    private static string Cursor => "\"cursor::session\":{\"key\":\"FAKE-cursor\",\"refresh_token\":\"FAKE-cr\"}";
    private static string Xai => "\"https://auth.x.ai::1\":{\"access_token\":\"FAKE-grok\",\"refresh_token\":\"FAKE-gr\"}";
    private static string XaiExpired => "\"https://auth.x.ai::1\":{\"access_token\":\"FAKE-old\",\"expires_at\":" + Past + "}";

    // missing, {}, empty, malformed, cursor only, xai only, both, expired alone, expired beside cursor
    public static TheoryData<string?, string> States => new()
    {
        { null, "none" },
        { "{}", "none" },
        { "", "unreadable" },
        { "{not json", "unreadable" },
        { "{" + Cursor + "}", "cursor-only" },
        { "{" + Xai + "}", "signed-in" },
        { "{" + Cursor + "," + Xai + "}", "signed-in" },
        { "{" + XaiExpired + "}", "expired" },
        { "{" + Cursor + "," + XaiExpired + "}", "expired" },
    };

    private static FakeHost Install(string version, string? auth)
    {
        var f = new FakeHost(TargetOs.Linux, "/home/u")
            .File("/home/u/.grok/downloads/agent-host-x", FakeHost.Elf)
            .Link("/home/u/.grok/bin/grok", "../downloads/agent-host-x");
        if (auth is not null) f.File(AuthFile, auth);
        f.OnPath("/home/u/.grok/bin", "/usr/bin");
        f.VersionOutput = version;
        return f;
    }

    private static string UnifiedText(string state) => state switch
    {
        "none" => "You are not signed in to Grok. " + Middle + " " + Need,
        "unreadable" => "Grok's sign-in file is empty or is not a sign-in grok can read. " + Middle + " " + Need,
        "expired" => "Your Grok (xAI) sign-in has expired and cannot be renewed. " + Middle + " " + Need,
        "cursor-only" => "You are signed in to Grok. Yawble cannot use this kind of sign-in (a Cursor account) yet. " + Need,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    [Theory]
    [MemberData(nameof(States))]
    public async Task Grok2xInstalled_UnifiedAgent_SaysWhatWorks_AndOffersNoSignIn(string? auth, string state)
    {
        var found = await new GrokUnifiedDetector().DetectAsync(Install(GrokUnifiedTests.UnifiedVersion, auth).Host(), Ct);
        Assert.Null(found.WrongAgent);
        var s = found.SignIn!;
        Assert.Null(s.SignInCommand);
        if (state == "signed-in")
        {
            Assert.Equal(SignInStatus.SignedIn, s.Status);
            Assert.Null(s.Reason);
            return;
        }
        Assert.Equal(SignInStatus.NotSignedIn, s.Status);
        Assert.Equal(state, s.Reason);
        Assert.Equal(UnifiedText(state), s.Detail);
        AssertNoSignInWords(s.Detail, s.SignInNote);
    }

    [Theory]
    [MemberData(nameof(States))]
    public async Task Grok2xInstalled_GrokAgent_NamesTheNeedFirst_AndNoTextSendsThePersonRoundTheSignIn(string? auth, string state)
    {
        _ = state;
        var found = await new GrokDetector().DetectAsync(Install(GrokUnifiedTests.UnifiedVersion, auth).Host(), Ct);
        var wrong = found.WrongAgent!;
        Assert.StartsWith("The Grok CLI on this computer is ", wrong);
        Assert.Contains(", the unified CLI (grok 2.x). " + Need + " The 'Grok' agent runs the 1.0.x CLI: install Grok 1.0.x. "
            + "The 'Grok (unified)' agent works only if this computer already has a Grok (xAI) sign-in.", wrong);
        Assert.True(wrong.IndexOf(Need, StringComparison.Ordinal) < wrong.IndexOf("Grok (unified)", StringComparison.Ordinal));
        Assert.Null(found.SignIn!.SignInCommand);
        AssertNoSignInWords(wrong);
    }

    [Theory]
    [MemberData(nameof(States))]
    public async Task Grok1xInstalled_UnifiedAgent_IsTheWrongAgent_WithNoSignInCommand(string? auth, string state)
    {
        _ = state;
        var found = await new GrokUnifiedDetector().DetectAsync(Install(GrokUnifiedTests.LegacyVersion, auth).Host(), Ct);
        Assert.Matches(@"^grok \S+ is installed; Grok \(unified\) needs Grok 2\.x\. Set the team or member to the 'Grok' agent, which runs 1\.0\.x\.$", found.WrongAgent);
        Assert.Null(found.SignIn!.SignInCommand);
    }

    [Theory]
    [MemberData(nameof(States))]
    public async Task Grok1xInstalled_GrokAgent_KeepsItsStart_AndSaysWhenOnlyACursorSignInIsThere(string? auth, string state)
    {
        var found = await new GrokDetector().DetectAsync(Install(GrokUnifiedTests.LegacyVersion, auth).Host(), Ct);
        Assert.Null(found.WrongAgent);
        var s = found.SignIn!;
        Assert.Null(s.SignInCommand);
        Assert.Null(s.Reason);
        if (state == "signed-in")
        {
            Assert.Equal(SignInStatus.SignedIn, s.Status);
            return;
        }
        Assert.Equal(SignInStatus.NotSignedIn, s.Status);
        Assert.StartsWith(SignInCatalog.GrokNotSignedIn + ". ", s.Detail);
        if (state == "cursor-only")
            Assert.Contains(AuthFile + " holds only a Cursor sign-in, which Yawble cannot use (grok clears the file when xAI refuses to renew a sign-in); then reopen this dialog.", s.Detail);
        else
            Assert.DoesNotContain("Cursor", s.Detail);
    }

    [Fact]
    public async Task Grok1xInstalled_GrokAgent_ACursorEntryBesideAnUnreadableOrExpiredSession_KeepsTheOldWords()
    {
        var expired = await new GrokDetector().DetectAsync(Install(GrokUnifiedTests.LegacyVersion, "{" + Cursor + "," + XaiExpired + "}").Host(), Ct);
        Assert.Contains("has expired and cannot be renewed", expired.SignIn!.Detail);
        Assert.DoesNotContain("holds only a Cursor", expired.SignIn.Detail);
        var empty = await new GrokDetector().DetectAsync(Install(GrokUnifiedTests.LegacyVersion, "{}").Host(), Ct);
        Assert.Contains("holds no sign-in (grok clears it when xAI refuses to renew it)", empty.SignIn!.Detail);
    }

    [Fact]
    public void TheInstallTextsOfBothAgents_NeverNameTheChooserVariable_OrPressSignIn()
    {
        foreach (var os in new[] { TargetOs.Windows, TargetOs.MacOS, TargetOs.Linux })
            foreach (var text in new[] { new GrokDetector().InstallHelp(os), new GrokUnifiedDetector().InstallHelp(os) })
            {
                Assert.DoesNotContain("GROK_SIGN_IN_CHOOSER", text);
                Assert.DoesNotContain("press Sign in", text);
                Assert.DoesNotContain("choose Grok", text);
            }
        var install = string.Join(' ', Yawble.Core.Agents.InstallCommands.For(AgentCli.Grok)!);
        Assert.DoesNotContain("GROK_SIGN_IN_CHOOSER", install);
    }

    private static void AssertNoSignInWords(params string?[] texts)
    {
        foreach (var t in texts.Where(t => t is not null))
        {
            Assert.DoesNotContain("press Sign in", t);
            Assert.DoesNotContain("choose Grok", t);
            Assert.DoesNotContain("grok login", t);
            Assert.DoesNotContain("FAKE-", t);
        }
    }
}
