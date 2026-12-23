using System.ComponentModel;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The Grok (unified) sign-in: what is wrong with auth.json (reason and the exact words), the command and the notes, the terminal
/// that signs in on each system, agents.signIn and who may call it. Fakes only: no grok, no window, no auth.json of the person.
/// </summary>
public class GrokUnifiedSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Middle = "Signing in to Grok 2.x can save a Cursor sign-in, which Yawble cannot use yet.";

    private const string CursorOnlySentence =
        "You are signed in to Grok. Yawble cannot use this kind of sign-in yet.";

    private const string Auth = "/home/alice/.grok/auth.json";

    private static readonly DateTimeOffset Now = new(2026, 11, 22, 15, 0, 0, TimeSpan.Zero);
    private static readonly long Past = Now.AddHours(-1).ToUnixTimeSeconds();
    private static readonly long Future = Now.AddHours(1).ToUnixTimeSeconds();

    private static string Xai(string fields) => """{"https://auth.x.ai::00000000-0000-0000-0000-000000000000":""" + fields + "}";

    private static string Cursor() => "\"cursor::session\":{\"key\":\"FAKE-cursor\",\"refresh_token\":\"FAKE-cr\",\"expires_at\":" + Future + "}";

    private static string XaiUsable => "\"https://auth.x.ai::1\":{\"access_token\":\"FAKE-grok\",\"refresh_token\":\"FAKE-gr\",\"expires_at\":" + Future + "}";

    private static string XaiExpired => "\"https://auth.x.ai::1\":{\"access_token\":\"FAKE-old\",\"expires_at\":" + Past + "}";

    private static CliSignIn Unified(string? auth, Action<FakeHost>? more = null)
    {
        var host = new FakeHost(TargetOs.Linux, "/home/alice");
        if (auth is not null) host.File(Auth, auth);
        more?.Invoke(host);
        return SignInCatalog.GrokUnified(host.Host(), Now);
    }

    // ------------------------------------------------------------------ auth.json: reason and words

    public static TheoryData<string?, string, string> States => new()
    {
        { null, GrokSignInReason.None, "You are not signed in to Grok. " + Middle },
        { "{}", GrokSignInReason.None, "You are not signed in to Grok. " + Middle },
        { "", GrokSignInReason.Unreadable, "Grok's sign-in file is empty or is not a sign-in grok can read. " + Middle },
        { "{not json", GrokSignInReason.Unreadable, "Grok's sign-in file is empty or is not a sign-in grok can read. " + Middle },
        { "[]", GrokSignInReason.Unreadable, "Grok's sign-in file is empty or is not a sign-in grok can read. " + Middle },
        { "{" + "\"cursor::session\":{\"key\":\"FAKE-cursor\",\"refresh_token\":\"FAKE-cr\"}}", GrokSignInReason.CursorOnly, CursorOnlySentence },
        { "{" + XaiExpired + "}", GrokSignInReason.Expired, "Your Grok (xAI) sign-in has expired and cannot be renewed. " + Middle },
        { "{" + Cursor() + "," + XaiExpired + "}", GrokSignInReason.Expired, "Your Grok (xAI) sign-in has expired and cannot be renewed. " + Middle },
    };

    [Theory]
    [MemberData(nameof(States))]
    public void AuthJsonThatHoldsNoGrokSignIn_SaysWhy_AndAlwaysEndsWithTheNeed_AndOffersNoSignIn(string? auth, string reason, string words)
    {
        var s = Unified(auth);
        Assert.Equal(SignInStatus.NotSignedIn, s.Status);
        Assert.Equal(reason, s.Reason);
        Assert.Equal(words, s.Detail);
        Assert.DoesNotContain("1.0", s.Detail);
        Assert.Null(s.SignInCommand);
        Assert.DoesNotContain("press Sign in", s.Detail);
        Assert.DoesNotContain("choose Grok", s.Detail);
        Assert.DoesNotContain("grok login", s.Detail);
        Assert.DoesNotContain("FAKE-", s.Detail);
        Assert.DoesNotContain("/home/alice", s.Detail); // no path, no value from the file
    }

    [Fact]
    public void TheCursorOnlySentence_IsTheContractsWordForWord()
    {
        Assert.Equal(CursorOnlySentence, GrokSignIn.CursorOnlyText);
        Assert.Equal(CursorOnlySentence, Unified("{\"cursor::session\":{\"key\":\"FAKE\"}}").Detail);
    }

    [Fact]
    public void TheFiveReasonsHaveFiveDifferentSentences()
    {
        var texts = new[] { GrokSignIn.NoneText, GrokSignIn.CursorOnlyText, GrokSignIn.ExpiredText, GrokSignIn.UnreadableText, GrokSignIn.RefusedText("x") };
        Assert.Equal(5, texts.Distinct().Count());
        Assert.All(texts, t => Assert.DoesNotContain("1.0", t));
        Assert.All(texts.Where(t => t != GrokSignIn.CursorOnlyText), t => Assert.EndsWith(Middle, t));
        Assert.Equal("The app's last Grok request was refused: why. " + Middle, GrokSignIn.RefusedText("why"));
        Assert.Equal(["none", "cursor-only", "expired", "unreadable", "refused"],
            [GrokSignInReason.None, GrokSignInReason.CursorOnly, GrokSignInReason.Expired, GrokSignInReason.Unreadable, GrokSignInReason.Refused]);
    }

    [Fact]
    public void AnXaiSession_WithOrWithoutACursorOne_IsSignedIn_AndAnExpiredOneWithARefreshTokenStaysUsable()
    {
        var xai = Unified("{" + XaiUsable + "}");
        Assert.Equal(SignInStatus.SignedIn, xai.Status);
        Assert.Null(xai.Reason);
        Assert.Null(xai.SignInNote);
        Assert.StartsWith("Signed in on this computer (" + Auth + ")", xai.Detail);

        var both = Unified("{" + Cursor() + "," + XaiUsable + "}");
        Assert.Equal(SignInStatus.SignedIn, both.Status);
        Assert.Null(both.Reason);
        Assert.Equal(GrokSignIn.CursorNote, both.SignInNote);

        var renewable = Unified("{\"https://auth.x.ai::1\":{\"access_token\":\"FAKE\",\"refresh_token\":\"FAKE-r\",\"expires_at\":" + Past + "}}");
        Assert.Equal(SignInStatus.SignedIn, renewable.Status);
        Assert.Null(renewable.Reason);
    }

    [Fact]
    public void ANoteAboutTheCursorSession_SaysWhatGrok2025Did_AsItHappened()
    {
        var s = Unified("{\"cursor::session\":{\"key\":\"FAKE\"}}");
        Assert.Equal(GrokSignIn.CursorNote, s.SignInNote);
        Assert.Equal("Your Cursor sign-in is kept in the same file. On grok 2.0.25 a new sign-in replaced it with another Cursor sign-in, even with Grok chosen.", s.SignInNote);
        Assert.Null(Unified("{}").SignInNote);
        Assert.Null(Unified(null).SignInNote);
    }

    // ------------------------------------------------------------------ force_cursor_sign_in

    private const string Config = "/home/alice/.grok/config.toml";

    private static string? NoteFor(string? toml, string? auth = "{}") =>
        Unified(auth, h => { if (toml is not null) h.File(Config, toml); }).SignInNote;

    [Theory]
    [InlineData("[auth]\nforce_cursor_sign_in = true")]
    [InlineData("[auth]\nforce_cursor_sign_in=true # keep")]
    [InlineData("model = \"grok-4.5\"\n[auth]\nx = 1\n  force_cursor_sign_in   =   true\r\n")]
    [InlineData("[grok_com_config]\nforce_cursor_sign_in = true")]
    [InlineData("auth.force_cursor_sign_in = true")]
    [InlineData("grok_com_config.force_cursor_sign_in = true")]
    [InlineData("[auth]\nforce_cursor_sign_in = false\n[grok_com_config]\nforce_cursor_sign_in = true")]
    public void ForceCursorSignIn_On_NamesTheSettingAndItsFile(string toml)
    {
        var note = NoteFor(toml);
        Assert.Equal(GrokSignIn.ForceCursorNote(Config), note);
        Assert.Contains("force_cursor_sign_in", note);
        Assert.Contains(Config, note);
        Assert.Equal($"Grok's setting force_cursor_sign_in is on in {Config}: grok's sign-in opens Cursor's page.", note);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("[auth]\nforce_cursor_sign_in = false")]
    [InlineData("[auth]\nforce_cursor_sign_in = true\n[grok_com_config]\nforce_cursor_sign_in = false")]
    // Not where the docs put it: the top level and any other table mean nothing.
    [InlineData("force_cursor_sign_in = true")]
    [InlineData("model = \"grok-4.5\"\nforce_cursor_sign_in = true\n")]
    [InlineData("[a]\nx = 1\n[a.b]\n  force_cursor_sign_in   =   true\r\n")]
    [InlineData("[cli]\nforce_cursor_sign_in = true")]
    [InlineData("# force_cursor_sign_in = true")]
    [InlineData("other_force_cursor_sign_in = true")]
    [InlineData("name = \"force_cursor_sign_in = true\"")]
    // Malformed: no note and no failure.
    [InlineData("[unclosed\nforce_cursor_sign_in = true")]
    [InlineData("[auth]\nforce_cursor_sign_in = ???")]
    [InlineData("[auth]\nforce_cursor_sign_in = \"true\"")]
    [InlineData("\0\0\0 not toml")]
    public void ForceCursorSignIn_OffMissingOrMalformed_GivesNoNote(string? toml) => Assert.Null(NoteFor(toml));

    [Fact]
    public void ForceCursorSignIn_FollowsGrokHome_AndBothNotesJoin()
    {
        var host = new FakeHost(TargetOs.Linux, "/home/alice")
            .File("/srv/grok/auth.json", "{\"cursor::session\":{\"key\":\"FAKE\"}}")
            .File("/srv/grok/config.toml", "[auth]\nforce_cursor_sign_in = true")
            .File("/home/alice/.grok/config.toml", "[auth]\nforce_cursor_sign_in = false");
        host.Vars["GROK_HOME"] = "/srv/grok";
        var s = SignInCatalog.GrokUnified(host.Host(), Now);
        Assert.Equal(GrokSignIn.ForceCursorNote("/srv/grok/config.toml") + " " + GrokSignIn.CursorNote, s.SignInNote);
        Assert.Equal(GrokSignInReason.CursorOnly, s.Reason);
    }

    [Fact]
    public void ForceCursorSignIn_SignedIn_StillNamesTheSetting_ButTheTomlIsNeverKeptOrShown()
    {
        var s = Unified("{" + XaiUsable + "}", h => h.File(Config, "api_key = \"FAKE-secret\"\n[auth]\nforce_cursor_sign_in = true"));
        Assert.Equal(GrokSignIn.ForceCursorNote(Config), s.SignInNote);
        Assert.DoesNotContain("FAKE-secret", s.SignInNote);
        Assert.Null(s.Reason);
    }

    private const string ManagedEtc = "/etc/grok/managed_config.toml";
    private const string ManagedHome = "/home/alice/.grok/managed_config.toml";
    private const string RequirementsHome = "/home/alice/.grok/requirements.toml";
    private const string RequirementsEtc = "/etc/grok/requirements.toml";
    private const string On = "[auth]\nforce_cursor_sign_in = true";
    private const string Off = "[auth]\nforce_cursor_sign_in = false";

    [Theory]
    [InlineData(ManagedEtc)]
    [InlineData(ManagedHome)]
    [InlineData(RequirementsHome)]
    [InlineData(RequirementsEtc)]
    public void ForceCursorSignIn_InAManagedOrRequirementsFile_NamesThatFile(string file)
    {
        var s = Unified("{}", h => h.File(file, On));
        Assert.Equal(GrokSignIn.ForceCursorNote(file), s.SignInNote);
    }

    [Fact]
    public void ForceCursorSignIn_SameTable_TheHigherFileWins_AndGrokComConfigBeatsAuthFromAnyFile()
    {
        // config.toml outranks managed_config.toml in one table: the user's false stands.
        Assert.Null(Unified("{}", h => h.File(ManagedEtc, On).File(Config, Off)).SignInNote);
        // requirements.toml outranks config.toml.
        Assert.Equal(GrokSignIn.ForceCursorNote(RequirementsHome), Unified("{}", h => h.File(Config, Off).File(RequirementsHome, On)).SignInNote);
        // [grok_com_config] in a managed file beats [auth] in requirements.toml.
        var gcc = "[grok_com_config]\nforce_cursor_sign_in = true";
        Assert.Equal(GrokSignIn.ForceCursorNote(ManagedEtc), Unified("{}", h => h.File(ManagedEtc, gcc).File(RequirementsHome, Off)).SignInNote);
        Assert.Null(Unified("{}", h => h.File(Config, On).File(ManagedEtc, "[grok_com_config]\nforce_cursor_sign_in = false")).SignInNote);
    }

    [Fact]
    public void ForceCursorSignIn_OnWindows_NoEtcGrokIsRead_AndTheProjectFileNeverCounts()
    {
        var host = new FakeHost(TargetOs.Windows, @"C:\Users\alice").File("/etc/grok/managed_config.toml", On);
        Assert.Null(SignInCatalog.GrokUnified(host.Host(), Now).SignInNote);
        Assert.Null(Unified("{}", h => h.File("/work/proj/.grok/config.toml", On)).SignInNote);
    }

    // ------------------------------------------------------------------ the command

    [Fact]
    public void TheCommand_IsPlainWhenGrokIsOnPath_AndQuotedWithItsFullPathWhenNot()
    {
        Assert.Equal("$env:GROK_SIGN_IN_CHOOSER='1'; grok login", GrokSignIn.Command(TargetOs.Windows, null));
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 grok login", GrokSignIn.Command(TargetOs.MacOS, null));
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 grok login", GrokSignIn.Command(TargetOs.Linux, null));
        Assert.Equal("$env:GROK_SIGN_IN_CHOOSER='1'; & 'C:\\Users\\u v\\.grok\\bin\\grok.exe' login", GrokSignIn.Command(TargetOs.Windows, @"C:\Users\u v\.grok\bin\grok.exe"));
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 '/Users/u v/.grok/bin/grok' login", GrokSignIn.Command(TargetOs.MacOS, "/Users/u v/.grok/bin/grok"));
        // A quote in the path: PowerShell doubles it, a POSIX shell closes, escapes and reopens.
        Assert.Equal("$env:GROK_SIGN_IN_CHOOSER='1'; & 'C:\\Users\\o''neil\\grok.exe' login", GrokSignIn.Command(TargetOs.Windows, @"C:\Users\o'neil\grok.exe"));
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 '/home/o'\\''neil/grok' login", GrokSignIn.Command(TargetOs.Linux, "/home/o'neil/grok"));
    }

    private static FakeHost LinuxInstall(string home, bool onPath)
    {
        var f = new FakeHost(TargetOs.Linux, home)
            .File(home + "/.grok/downloads/agent-host-2.0.9-linux-x86_64", FakeHost.Elf)
            .Link(home + "/.grok/bin/grok", "../downloads/agent-host-2.0.9-linux-x86_64")
            .File(home + "/.grok/auth.json", "{}");
        if (onPath) f.OnPath(home + "/.grok/bin", "/usr/bin"); else f.OnPath("/usr/bin");
        f.VersionOutput = GrokUnifiedTests.UnifiedVersion;
        return f;
    }

    [Fact]
    public async Task Detected_WhileTheSwitchIsOff_NoCommandIsOffered_InAnyState()
    {
        Assert.False(GrokSignIn.SignInAvailable);
        foreach (var auth in new string?[] { null, "{}", "", "{not json", "{\"cursor::session\":{\"key\":\"FAKE\"}}", "{" + XaiExpired + "}", "{" + Cursor() + "," + XaiExpired + "}" })
        {
            var f = LinuxInstall("/home/u", true);
            if (auth is not null) f.File("/home/u/.grok/auth.json", auth);
            var found = await new GrokUnifiedDetector().DetectAsync(f.Host(), Ct);
            Assert.NotEqual(SignInStatus.SignedIn, found.SignIn!.Status);
            Assert.Null(found.SignIn.SignInCommand);
            Assert.DoesNotContain("grok login", found.SignIn.Detail);
        }
    }

    [Fact]
    public async Task Detected_OnLinux_TheCommandNamesGrokOnPath_OrItsQuotedFullPath()
    {
        GrokSignIn.SignInAvailable = true;
        var onPath = await new GrokUnifiedDetector().DetectAsync(LinuxInstall("/home/u", true).Host(), Ct);
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 grok login", onPath.SignIn!.SignInCommand);

        var off = await new GrokUnifiedDetector().DetectAsync(LinuxInstall("/home/u", false).Host(), Ct);
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 '/home/u/.grok/bin/grok' login", off.SignIn!.SignInCommand);

        var spaced = await new GrokUnifiedDetector().DetectAsync(LinuxInstall("/home/u v", false).Host(), Ct);
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 '/home/u v/.grok/bin/grok' login", spaced.SignIn!.SignInCommand);
    }

    [Fact]
    public async Task Detected_OnWindows_NoCommandIsOffered_AndTheCommandsWordsArePowerShells()
    {
        GrokSignIn.SignInAvailable = true;
        FakeHost Win(bool onPath)
        {
            var f = new FakeHost(TargetOs.Windows, @"C:\Users\u")
                .File(@"C:\Users\u\.grok\bin\grok.exe", FakeHost.Pe)
                .File(@"C:\Users\u\.grok\bin\agent-host.exe", FakeHost.Pe);
            if (onPath) f.OnPath(@"C:\Users\u\.grok\bin");
            f.Vars["LOCALAPPDATA"] = @"C:\Users\u\AppData\Local";
            f.VersionOutput = GrokUnifiedTests.UnifiedVersion;
            return f;
        }
        var onPath = await new GrokUnifiedDetector().DetectAsync(Win(true).Host(), Ct);
        Assert.Null(onPath.SignIn!.SignInCommand);
        Assert.Equal(GrokSignInReason.None, onPath.SignIn.Reason);

        var off = await new GrokUnifiedDetector().DetectAsync(Win(false).Host(), Ct);
        Assert.Null(off.SignIn!.SignInCommand);

        Assert.Equal("$env:GROK_SIGN_IN_CHOOSER='1'; grok login", GrokSignIn.Command(TargetOs.Windows, null));
        Assert.Equal(@"$env:GROK_SIGN_IN_CHOOSER='1'; & 'C:\Users\u\.grok\bin\grok.exe' login", GrokSignIn.Command(TargetOs.Windows, @"C:\Users\u\.grok\bin\grok.exe"));
    }

    [Fact]
    public async Task NoCommand_WhenGrokIsNotInstalled_OrIsTheOtherBuild()
    {
        var f = LinuxInstall("/home/u", true);
        f.VersionOutput = GrokUnifiedTests.LegacyVersion;
        var wrong = await new GrokUnifiedDetector().DetectAsync(f.Host(), Ct);
        Assert.NotNull(wrong.WrongAgent);
        Assert.Null(wrong.SignIn!.SignInCommand);

        var missing = await new GrokUnifiedDetector().DetectAsync(new FakeHost(TargetOs.Linux, "/home/u").Host(), Ct);
        Assert.False(missing.Found);
        Assert.Null(missing.SignIn!.SignInCommand);
        Assert.Equal(GrokSignInReason.None, missing.SignIn.Reason);
    }

    [Fact]
    public async Task OtherClis_HaveNoNewFields_AndTheLegacyGrokKeepsItsWords()
    {
        var legacyHost = LinuxInstall("/home/u", true);
        legacyHost.VersionOutput = GrokUnifiedTests.LegacyVersion;
        var legacy = await new GrokDetector().DetectAsync(legacyHost.Host(), Ct);
        Assert.Null(legacy.SignIn!.Reason);
        Assert.Null(legacy.SignIn.SignInCommand);
        Assert.Null(legacy.SignIn.SignInNote);
        Assert.StartsWith(SignInCatalog.GrokNotSignedIn + ".", legacy.SignIn.Detail);

        var claude = SignInCatalog.Claude(new FakeHost(TargetOs.Linux, "/home/alice").File("/home/alice/.claude/.credentials.json", "{}").Host());
        var codex = SignInCatalog.Codex(new FakeHost(TargetOs.Linux, "/home/alice").Host());
        var plainGrok = SignInCatalog.Grok(new FakeHost(TargetOs.Linux, "/home/alice").File(Auth, "{\"cursor::s\":{\"key\":\"x\"}}").Host(), Now);
        foreach (var s in new[] { claude, codex, plainGrok })
        {
            Assert.Null(s.Reason);
            Assert.Null(s.SignInCommand);
            Assert.Null(s.SignInNote);
        }
    }

    [Fact]
    public void TheWireNamesAreTheContractsOwn()
    {
        var json = System.Text.Json.JsonSerializer.SerializeToNode(
            new CliSignIn("not-signed-in", "d", [], new Dictionary<string, string>(), null, "cursor-only", "cmd", "note"), RpcDispatcher.Json)!;
        Assert.Equal("cursor-only", json["reason"]!.GetValue<string>());
        Assert.Equal("cmd", json["signInCommand"]!.GetValue<string>());
        Assert.Equal("note", json["signInNote"]!.GetValue<string>());
        Assert.Equal("d", json["detail"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ refused, and letting go

    private sealed class Moving(Func<DetectedCli> cli) : ICliDetector
    {
        public Task<IReadOnlyList<DetectedCli>> DetectAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DetectedCli>>([cli()]);
    }

    [Fact]
    public async Task Refused_HasItsOwnWordsAndReason_AndLetsGoWhenAuthJsonChanges()
    {
        var auth = "{" + XaiUsable + "}";
        var inner = new Moving(() => TestClis.Found("grok-unified", "/home/alice/.grok/bin/grok", [], []) with
        {
            SignIn = SignInCatalog.GrokUnified(new FakeHost(TargetOs.Linux, "/home/alice").File(Auth, auth).Host(), Now) with { SignInCommand = "GROK_SIGN_IN_CHOOSER=1 grok login" },
        });
        var watch = new GrokSignInWatch();
        var overlay = new GatewaySignInOverlay(inner, watch, p => p == Auth ? auth : null);
        async Task<CliSignIn> Tile() => (await overlay.DetectAllAsync(Ct)).Single().SignIn!;

        Assert.Equal(SignInStatus.SignedIn, (await Tile()).Status);
        watch.Refused(Now, "xAI refused the session", GrokHome.Parse(auth));
        var refused = await Tile();
        Assert.Equal(SignInStatus.NotSignedIn, refused.Status);
        Assert.Equal(GrokSignInReason.Refused, refused.Reason);
        Assert.Equal("The app's last Grok request was refused: xAI refused the session. " + Middle, refused.Detail);
        Assert.DoesNotContain(SignInCatalog.GrokNotSignedIn, refused.Detail); // not the legacy words
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 grok login", refused.SignInCommand);
        Assert.Equal(Now.ToUniversalTime(), refused.RefusedAt);

        // The person signs in again: a different session in auth.json, so the refusal is about one that is gone.
        auth = "{\"https://auth.x.ai::2\":{\"access_token\":\"FAKE-grok-new\",\"refresh_token\":\"FAKE-r2\"}}";
        var after = await Tile();
        Assert.Equal(SignInStatus.SignedIn, after.Status);
        Assert.Null(after.Reason);
        Assert.Null(after.RefusedAt);
    }

    [Fact]
    public async Task Refused_ForTheLegacyGrok_KeepsTheLegacyWords_AndNoReason()
    {
        var auth = "{" + XaiUsable + "}";
        var inner = new Moving(() => TestClis.Found("grok", "/home/alice/.grok/bin/grok", [], []) with
        {
            SignIn = SignInCatalog.Grok(new FakeHost(TargetOs.Linux, "/home/alice").File(Auth, auth).Host(), Now),
        });
        var watch = new GrokSignInWatch();
        watch.Refused(Now, "why", GrokHome.Parse(auth));
        var tile = (await new GatewaySignInOverlay(inner, watch, p => p == Auth ? auth : null).DetectAllAsync(Ct)).Single().SignIn!;
        Assert.StartsWith(SignInCatalog.GrokNotSignedIn + ". The app's last Grok request was refused: why", tile.Detail);
        Assert.Null(tile.Reason);
    }

    // ------------------------------------------------------------------ the terminal

    private static string[] Withheld => [.. HostPaneTerminals.Withheld];

    [Fact]
    public void Windows_StartsCmdWithTheChooserSet_AndTheCredentialsRemoved()
    {
        var start = LoginTerminal.GrokSignIn(@"C:\Users\u v\.grok\bin\grok.exe", @"C:\Users\u v", null, "cmd-shown", TargetOs.Windows, _ => null, "t");
        Assert.EndsWith("cmd.exe", start.FileName);
        Assert.Equal("/c start \"Grok sign-in\" /D \"C:\\Users\\u v\" cmd.exe /k \"\"C:\\Users\\u v\\.grok\\bin\\grok.exe\" login\"", start.Arguments);
        Assert.Equal(@"C:\Users\u v", start.WorkingDirectory);
        Assert.Equal("cmd-shown", start.Command);
        Assert.Equal("1", start.Environment["GROK_SIGN_IN_CHOOSER"]);
        Assert.Contains("YAWBLE_IPC_TOKEN", start.Unset);
        Assert.Contains("XAI_API_KEY", start.Unset);
        Assert.All(Withheld, w => Assert.Contains(w, start.Unset));
        Assert.DoesNotContain("GROK_HOME", start.Environment.Keys); // the person's own, inherited
    }

    [Fact]
    public void Windows_AQuoteOrAMetacharacterInThePath_IsRefused_NeverSplicedIn()
    {
        foreach (var bad in new[] { "C:\\a\"b\\grok.exe", "C:\\a&b\\grok.exe", "C:\\a%b%\\grok.exe", "C:\\a\r\nb\\grok.exe" })
            Assert.Throws<ArgumentException>(() => LoginTerminal.GrokSignIn(bad, @"C:\Users\u", null, "c", TargetOs.Windows, _ => null, "t"));
        Assert.Throws<ArgumentException>(() => LoginTerminal.GrokSignIn(@"C:\g.exe", @"C:\Users\u&x", null, "c", TargetOs.Windows, _ => null, "t"));
    }

    [Fact]
    public void MacOs_RunsAScriptThroughOpen_WhichSetsTheVariableItself()
    {
        var start = LoginTerminal.GrokSignIn("/Users/o'neil x/.grok/bin/grok", "/Users/o'neil x", "/Users/o'neil x/gh", "c", TargetOs.MacOS, _ => null, "/tmp");
        Assert.Equal(LoginTerminal.MacOpen, start.FileName);
        Assert.Equal(["-a", "Terminal", start.Script!.Path], start.ArgumentList);
        Assert.Contains("yawble-grok-sign-in-", start.Script.Path);
        Assert.EndsWith(".command", start.Script.Path);
        var lines = start.Script.Text.Split('\n');
        Assert.Equal("#!/bin/sh", lines[0]);
        Assert.Contains("export GROK_SIGN_IN_CHOOSER=1", lines);
        Assert.Contains("export GROK_HOME='/Users/o'\\''neil x/gh'", lines);
        Assert.Contains("'/Users/o'\\''neil x/.grok/bin/grok' login", lines);
        Assert.Contains("cd -- '/Users/o'\\''neil x' || exit 1", lines);
        var unset = lines.Single(l => l.StartsWith("unset ", StringComparison.Ordinal));
        Assert.All(Withheld, w => Assert.Contains(w, unset));
        Assert.True(Array.IndexOf(lines, "export GROK_SIGN_IN_CHOOSER=1") < Array.IndexOf(lines, "'/Users/o'\\''neil x/.grok/bin/grok' login"));
        Assert.Equal("1", start.Environment["GROK_SIGN_IN_CHOOSER"]);

        var noHome = LoginTerminal.GrokSignIn("/g", "/Users/u", null, "c", TargetOs.MacOS, _ => null, "/tmp");
        Assert.DoesNotContain("GROK_HOME", noHome.Script!.Text);
    }

    [Theory]
    [InlineData("x-terminal-emulator", new[] { "-e" })]
    [InlineData("gnome-terminal", new[] { "--working-directory=/home/u", "--" })]
    [InlineData("konsole", new[] { "--workdir", "/home/u", "-e" })]
    [InlineData("xterm", new[] { "-e" })]
    public void Linux_EachTerminal_GetsAFixedShellScript_AndTheWordsAsArguments(string terminal, string[] first)
    {
        const string path = "/home/u/o'neil x/.grok/bin/grok";
        var start = LoginTerminal.GrokSignIn(path, "/home/u", "/srv/gh", "c", TargetOs.Linux, name => name == terminal ? "/usr/bin/" + terminal : null, "/tmp");
        Assert.Equal("/usr/bin/" + terminal, start.FileName);
        Assert.Equal(first.Concat(["sh", "-c"]).ToArray(), start.ArgumentList.Take(first.Length + 2).ToArray());
        var script = start.ArgumentList[first.Length + 2];
        Assert.Equal(["/home/u", "/srv/gh", path, "login"], start.ArgumentList.Skip(first.Length + 3));
        // The variable is set inside the script (a terminal server would not pass the starter's); nothing from the person is in its text.
        Assert.Contains("export GROK_SIGN_IN_CHOOSER=1", script);
        Assert.Contains("unset " + string.Join(' ', Withheld), script);
        Assert.DoesNotContain("neil", script);
        Assert.DoesNotContain("/srv/gh", script);
        Assert.DoesNotContain("/home/u", script);
        Assert.Equal("1", start.Environment["GROK_SIGN_IN_CHOOSER"]);
        Assert.Contains("YAWBLE_IPC_TOKEN", start.Unset);
    }

    [Fact]
    public void Linux_TakesTheFirstTerminalFound_AndWithoutGrokHomeGivesAnEmptyWord()
    {
        var start = LoginTerminal.GrokSignIn("/g", "/home/u", null, "c", TargetOs.Linux, n => n is "konsole" or "xterm" ? "/usr/bin/" + n : null, "/tmp");
        Assert.Equal("/usr/bin/konsole", start.FileName);
        Assert.Equal("", start.ArgumentList[^3]);
    }

    [Fact]
    public void NoTerminalProgram_Throws_WithTheExactCommandToRun()
    {
        var e = Assert.Throws<NoTerminalException>(() =>
            LoginTerminal.GrokSignIn("/g", "/home/u", null, "GROK_SIGN_IN_CHOOSER=1 grok login", TargetOs.Linux, _ => null, "/tmp"));
        Assert.Contains("No terminal program was found", e.Message);
        Assert.EndsWith("run: GROK_SIGN_IN_CHOOSER=1 grok login", e.Message);
    }

    // ------------------------------------------------------------------ agents.signIn

    private sealed class NoTerminal : IUpdateTerminal
    {
        public void Open(string title, IReadOnlyList<string> command) => throw new InvalidOperationException("signIn never uses the update terminal");
    }

    private sealed record Rig(AgentInfoRpc Rpc, List<TerminalStart> Started) : IAsyncDisposable
    {
        public required Tests.Launch.LaunchKit Kit { get; init; }

        public ValueTask DisposeAsync() => Kit.DisposeAsync();
    }

    private static async Task<Rig> StartAsync(DetectedCli grok, TargetOs os = TargetOs.Linux, Func<string, string?>? find = null, Func<string, string?>? env = null)
    {
        var kit = await Tests.Launch.LaunchKit.StartAsync();
        var started = new List<TerminalStart>();
        var rpc = new AgentInfoRpc(kit.Launcher, kit.Defaults, new ModelCatalog(), new FakeCliDetector(grok), kit.Records,
            new SqliteMemberDirectory(kit.Db.ConnectionString), new NoTerminal())
        {
            TerminalOs = os,
            FindTerminal = find ?? (n => n == "xterm" ? "/usr/bin/xterm" : null),
            StartTerminal = started.Add,
            UserHome = "/home/u",
            EnvironmentVariable = env ?? (_ => null),
        };
        return new Rig(rpc, started) { Kit = kit };
    }

    private static DetectedCli Installed(string path = "/home/u/.grok/bin/grok", string? command = "GROK_SIGN_IN_CHOOSER=1 grok login") =>
        TestClis.Found("grok-unified", path, [], []) with
        {
            SignIn = new CliSignIn(SignInStatus.NotSignedIn, "d", [], new Dictionary<string, string>(), null, GrokSignInReason.None, command, null),
        };

    private static JsonObject Cli(string? cli = "grok-unified") => cli is null ? new JsonObject() : new JsonObject { ["cli"] = cli };

    [Fact]
    public async Task SignIn_WhileTheSwitchIsOff_IsUnavailable_WithAPlainSentence_AndOpensNothing()
    {
        await using var rig = await StartAsync(Installed());
        using (Actor.Use(Actor.Window))
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct));
            Assert.Equal(("unavailable", GrokSignIn.SignInUnavailable), (e.Code, e.Message));
            Assert.Equal("Yawble's Sign in cannot help with Grok 2.x yet: it saves a Cursor sign-in, which Yawble cannot use.", e.Message);
        }
        Assert.Empty(rig.Started);
    }

    [Fact]
    public async Task SignIn_InTheWindow_OpensTheTerminalWithTheCommand_AndTheEnvironment()
    {
        GrokSignIn.SignInAvailable = true;
        await using var rig = await StartAsync(Installed(), env: n => n == "GROK_HOME" ? "/srv/gh" : "FAKE-" + n);
        JsonNode? answer;
        using (Actor.Use(Actor.Window)) answer = await rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct);
        Assert.True(answer!["opened"]!.GetValue<bool>());
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 grok login", answer["command"]!.GetValue<string>());
        var start = Assert.Single(rig.Started);
        Assert.Equal("/usr/bin/xterm", start.FileName);
        Assert.Equal("/home/u", start.WorkingDirectory); // the person's folder, never the app's grok-home
        Assert.Equal(["/home/u", "/srv/gh", "/home/u/.grok/bin/grok", "login"], start.ArgumentList.TakeLast(4));
        Assert.Equal("1", start.Environment["GROK_SIGN_IN_CHOOSER"]);
        Assert.Contains("YAWBLE_IPC_TOKEN", start.Unset);
        Assert.DoesNotContain(start.Environment.Values, v => v.StartsWith("FAKE-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SignIn_WithoutADetectedCommand_BuildsTheFullPathOne()
    {
        GrokSignIn.SignInAvailable = true;
        await using var rig = await StartAsync(TestClis.Found("grok-unified", "/opt/g x/grok", [], []));
        JsonNode? answer;
        using (Actor.Use(Actor.Window)) answer = await rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct);
        Assert.Equal("GROK_SIGN_IN_CHOOSER=1 '/opt/g x/grok' login", answer!["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task SignIn_IsTheWindowsOnly_ACloudViewerIsRefused_FullAccessIncluded()
    {
        await using var rig = await StartAsync(Installed());
        foreach (var actor in new[] { Actor.CloudViewer("v", "full"), Actor.CloudViewer("v", "read"), new Actor(Actor.Concierge, null), new Actor(Actor.Agent, null), new Actor(Actor.External, "x") })
            using (Actor.Use(actor))
                Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct))).Code);
        using (Actor.Use(Actor.CloudViewer("v", "full")))
            Assert.Equal(AgentInfoRpc.SignInWindowOnly, (await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct))).Message);
        Assert.Empty(rig.Started);
    }

    [Theory]
    [InlineData("grok")]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("")]
    [InlineData("GROK-UNIFIED")]
    [InlineData(null)]
    public async Task SignIn_AnyOtherCli_IsBadParams(string? cli)
    {
        await using var rig = await StartAsync(Installed());
        using (Actor.Use(Actor.Window))
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(cli), Ct))).Code);
        Assert.Empty(rig.Started);
    }

    [Fact]
    public async Task SignIn_NotInstalled_OrTheOtherBuild_IsUnavailable_AndOpensNothing()
    {
        GrokSignIn.SignInAvailable = true;
        await using (var rig = await StartAsync(TestClis.Missing("grok-unified")))
        using (Actor.Use(Actor.Window))
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct));
            Assert.Equal("unavailable", e.Code);
            Assert.Contains("not installed", e.Message);
            Assert.Empty(rig.Started);
        }
        await using (var rig = await StartAsync(Installed() with { WrongAgent = "grok 1.0.100 is installed; Grok (unified) needs Grok 2.x." }))
        using (Actor.Use(Actor.Window))
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct));
            Assert.Equal(("unavailable", "grok 1.0.100 is installed; Grok (unified) needs Grok 2.x."), (e.Code, e.Message));
            Assert.Empty(rig.Started);
        }
    }

    [Fact]
    public async Task SignIn_NoTerminalProgram_OrAFailedStart_IsUnavailable_WithTheCommandInTheMessage()
    {
        GrokSignIn.SignInAvailable = true;
        await using (var rig = await StartAsync(Installed(), find: _ => null))
        using (Actor.Use(Actor.Window))
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct));
            Assert.Equal("unavailable", e.Code);
            Assert.Contains("GROK_SIGN_IN_CHOOSER=1 grok login", e.Message);
        }
        await using (var rig = await StartAsync(Installed()))
        using (Actor.Use(Actor.Window))
        {
            rig.Rpc.StartTerminal = _ => throw new Win32Exception("no such file");
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct));
            Assert.Equal("unavailable", e.Code);
            Assert.EndsWith("run: GROK_SIGN_IN_CHOOSER=1 grok login", e.Message);
        }
        // A Windows path no cmd line can carry safely: the same refusal, with the command.
        await using (var rig = await StartAsync(Installed("C:\\a\"b\\grok.exe", "cmd"), TargetOs.Windows))
        using (Actor.Use(Actor.Window))
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => rig.Rpc.DispatchAsync("agents.signIn", Cli(), Ct));
            Assert.Equal(("unavailable", true), (e.Code, e.Message.EndsWith("run: cmd", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public void SignIn_IsDispatchedByTheInfoRpc_ClassifiedAsAChange_AndAVisitorCannotCallIt()
    {
        Assert.True(AgentInfoRpc.Handles("agents.signIn"));
        Assert.True(RemoteAccess.OnAllowList("agents.signIn"));
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["agents.signIn"]);
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal("agents.signIn", Cli(), RemoteAccess.Read));
        Assert.Null(RemoteAccess.Refusal("agents.signIn", Cli(), RemoteAccess.Full)); // the RPC itself refuses a cloud viewer
    }

    // ------------------------------------------------------------------ the shared words

    [Fact]
    public void TheInstallTexts_UseTheLoginWordsForGrokOnePointZero_AndSendNobodyRoundTheUnifiedSignIn()
    {
        var words = GrokSignIn.LoginWords;
        Assert.Equal("run 'grok login' and sign in with your Grok (xAI) account", words);
        Assert.DoesNotContain("GROK_SIGN_IN_CHOOSER", words);
        Assert.Contains(words, new GrokDetector().InstallHelp(TargetOs.Windows));
        Assert.Contains(words, new GrokDetector().InstallHelp(TargetOs.MacOS));
        Assert.Contains("needs Grok 1.0.x", new GrokDetector().InstallHelp(TargetOs.Linux));
        foreach (var os in new[] { TargetOs.MacOS, TargetOs.Linux })
        {
            var help = new GrokUnifiedDetector().InstallHelp(os);
            Assert.Contains("Yawble uses only a Grok (xAI) session", help);
            Assert.Contains(Middle, help);
            Assert.DoesNotContain("1.0", help);
            Assert.DoesNotContain("press Sign in", help);
            Assert.DoesNotContain("grok login", help);
            Assert.DoesNotContain("GROK_SIGN_IN_CHOOSER", help);
        }
        var login = Assert.Single(Yawble.Core.Sandboxing.AgentPresets.CustomizationProblems(AgentCli.GrokUnified, new ArgvCustomization([], ["login"], [])));
        Assert.DoesNotContain("grok login", login.Reason);
        Assert.DoesNotContain("GROK_SIGN_IN_CHOOSER", login.Reason);
        var install = InstallCommands.For(AgentCli.Grok)!;
        Assert.StartsWith("irm https://x.ai/cli/install.ps1 | iex;", install[^1]);
        Assert.DoesNotContain("GROK_VERSION", install[^1]);
        Assert.Contains(words.Replace("'", "''"), install[^1]);
        Assert.DoesNotContain('"', install[^1]); // the install window drops a double quote
    }
}
