using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// macOS and Linux: an agent and its Node.js are looked for on the login shell's PATH first, then on the core's, then at the
/// known places. A copy only the terminal finds never takes the place of one that works without it, and is granted
/// no more than its own folder or its one program file. No real shell runs here.
/// </summary>
public class LoginShellSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<TargetOs, string> Systems => new() { { TargetOs.Linux, "/home/u" }, { TargetOs.MacOS, "/Users/u" } };

    /// <summary>A computer whose app was started from the Dock or the desktop: the core has the system's short PATH.</summary>
    private static FakeHost Dock(TargetOs os, string home, params string[] terminal)
    {
        var f = new FakeHost(os, home).OnPath("/usr/bin", "/bin", "/usr/sbin", "/sbin");
        f.ShellPath = [.. terminal, .. f.PathDirs];
        f.VersionOutput = "2.1.318 (Claude Code)";
        return f;
    }

    private static byte[] Native(TargetOs os) => os == TargetOs.MacOS ? FakeHost.MachO : FakeHost.Elf;

    private static Task<DetectedCli> Claude(FakeHost f) => new ClaudeDetector().DetectAsync(f.Host(), Ct);

    private static FakeHost WithNvm(FakeHost f, string nvm) => f
        .File($"{nvm}/lib/node_modules/@anthropic-ai/claude-code/cli.js", "#!/usr/bin/env node\nimport './x.js'\n")
        .Link($"{nvm}/bin/claude", "../lib/node_modules/@anthropic-ai/claude-code/cli.js")
        .File($"{nvm}/bin/node", Native(f.Os));

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task AnNvmAgentIsFoundWithNvmsNode(TargetOs os, string home)
    {
        var nvm = $"{home}/.nvm/versions/node/v22.11.0";
        var package = $"{nvm}/lib/node_modules/@anthropic-ai/claude-code";
        var f = WithNvm(Dock(os, home, $"{nvm}/bin"), nvm);

        var c = await Claude(f);

        Assert.True(c.Found);
        Assert.Equal($"{nvm}/bin/claude", c.LauncherPath);
        Assert.Equal("npm", c.InstallKind);
        Assert.Equal("2.1.318", c.Version);
        Assert.Empty(c.Problems);
        Assert.Equal([package, $"{nvm}/bin"], c.ReadOnlyFolders);
        Assert.Equal($"{nvm}/bin/node", Assert.Single(f.Probes).FileName);
        var run = CliInstall.FromDetected(os, home, c, new FakeFolders(os, $"{nvm}/bin/node", $"{package}/cli.js"));
        Assert.Equal([$"{nvm}/bin/node", $"{package}/cli.js"], run.Command);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task TheTerminalsNodeIsUsedForAnAgentTheCoreFinds(TargetOs os, string home)
    {
        var nvm = $"{home}/.nvm/versions/node/v22.11.0";
        var f = Dock(os, home, $"{nvm}/bin")
            .File("/usr/bin/claude.js", "#!/usr/bin/env node\n").Link("/usr/bin/claude", "claude.js")
            .File("/usr/bin/node", Native(os)).File($"{nvm}/bin/node", Native(os));

        var c = await Claude(f);

        Assert.Equal("/usr/bin/claude", c.LauncherPath);
        Assert.Equal($"{nvm}/bin/node", c.NodeExecutable);
        Assert.Equal(["/usr/bin", $"{nvm}/bin"], c.ReadOnlyFolders);
        // The granted /usr/bin holds another node: the run still takes the one detection used.
        var run = CliInstall.FromDetected(os, home, c, new FakeFolders(os, "/usr/bin/node", "/usr/bin/claude.js", $"{nvm}/bin/node"));
        Assert.Equal([$"{nvm}/bin/node", "/usr/bin/claude.js"], run.Command);
        Assert.Equal([$"{nvm}/bin", "/usr/bin"], run.PathFolders);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task ATerminalNodeTheAgentDoesNotRunOnGivesWayToTheCores(TargetOs os, string home)
    {
        var old = $"{home}/.nvm/versions/node/v12.0.0/bin";
        var f = Dock(os, home, $"{home}/.volta/bin", old)
            .File("/usr/lib/node_modules/@anthropic-ai/claude-code/cli.js", "#!/usr/bin/env node\n")
            .Link("/usr/bin/claude", "../lib/node_modules/@anthropic-ai/claude-code/cli.js")
            .File("/usr/bin/node", Native(os))
            .File($"{home}/.volta/bin/volta-shim", Native(os)).Link($"{home}/.volta/bin/node", "volta-shim")
            .File($"{old}/node", Native(os));
        f.Respond = p => p.FileName == "/usr/bin/node"
            ? new CliProbeResult(0, "2.1.318 (Claude Code)", "", false) : new CliProbeResult(1, "", "SyntaxError", false);

        var c = await Claude(f);

        Assert.Equal("2.1.318", c.Version);
        Assert.Empty(c.Problems);
        Assert.Equal("/usr/bin/node", c.NodeExecutable);
        Assert.Equal(["/usr/lib/node_modules/@anthropic-ai/claude-code", "/usr/bin"], c.ReadOnlyFolders);
    }

    /// <summary>An older copy the app finds without the shell, and a newer one the terminal has first.</summary>
    [Theory]
    [InlineData(TargetOs.Linux, "/home/u", "/usr/bin/claude")]
    [InlineData(TargetOs.Linux, "/home/u", "/home/linuxbrew/.linuxbrew/bin/claude")]
    [InlineData(TargetOs.MacOS, "/Users/u", "/usr/bin/claude")]
    [InlineData(TargetOs.MacOS, "/Users/u", "/opt/homebrew/bin/claude")]
    public async Task TheTerminalsNewerCopyWins(TargetOs os, string home, string older)
    {
        var nvm = $"{home}/.nvm/versions/node/v22.11.0";
        var f = WithNvm(Dock(os, home, $"{nvm}/bin", older[..older.LastIndexOf('/')]), nvm).File(older, Native(os));
        f.Respond = p => new CliProbeResult(0, p.FileName == older ? "1.0.0 (Claude Code)" : "2.1.318 (Claude Code)", "", false);

        var c = await Claude(f);

        Assert.Equal($"{nvm}/bin/claude", c.LauncherPath);
        Assert.Equal("2.1.318", c.Version);
        Assert.Empty(c.Problems);
    }

    private const string Asdf = "#!/usr/bin/env bash\nexec asdf exec \"claude\" \"$@\"\n";

    /// <summary>A shim in ~/shims: Volta (a link to its own program), asdf (a script), mise (a link; it answers --version itself).</summary>
    private static FakeHost WithShim(FakeHost f, string manager)
    {
        var shim = $"{f.Home}/shims/claude";
        _ = manager switch
        {
            "volta" => f.File($"{f.Home}/shims/volta-shim", Native(f.Os)).Link(shim, "volta-shim"),
            "asdf" => f.File(shim, Asdf),
            _ => f.File($"{f.Home}/tools/mise", Native(f.Os)).Link(shim, $"{f.Home}/tools/mise"),
        };
        f.Respond = p => p.FileName.EndsWith("/mise", StringComparison.Ordinal) ? new CliProbeResult(0, "2026.12.1 linux-x64", "", false)
            : p.FileName.Contains("/shims/", StringComparison.Ordinal) ? new CliProbeResult(126, "", "no version is set", false)
            : new CliProbeResult(0, "2.1.318 (Claude Code)", "", false);
        return f;
    }

    public static TheoryData<TargetOs, string, string> Shims()
    {
        var data = new TheoryData<TargetOs, string, string>();
        foreach (var manager in new[] { "volta", "asdf", "mise" })
        {
            data.Add(TargetOs.Linux, "/home/u", manager);
            data.Add(TargetOs.MacOS, "/Users/u", manager);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Shims))]
    public async Task AWorkingHomebrewCopyWinsOverAShim(TargetOs os, string home, string manager)
    {
        var brew = os == TargetOs.MacOS ? "/opt/homebrew" : "/home/linuxbrew/.linuxbrew";
        var f = WithShim(Dock(os, home, $"{home}/shims"), manager)
            .File($"{brew}/Caskroom/claude-code/2.1.318/claude", Native(os))
            .Link($"{brew}/bin/claude", "../Caskroom/claude-code/2.1.318/claude");
        f.ShellPath!.Insert(1, $"{brew}/bin");

        var c = await Claude(f);

        Assert.Equal($"{brew}/bin/claude", c.LauncherPath);
        Assert.Equal("2.1.318", c.Version);
        Assert.Equal([$"{brew}/Caskroom/claude-code/2.1.318"], c.ReadOnlyFolders);
        Assert.Empty(c.Problems);
    }

    [Theory]
    [MemberData(nameof(Shims))]
    public async Task AShimAloneIsReportedWithItsProblem(TargetOs os, string home, string manager)
    {
        var f = WithShim(Dock(os, home, $"{home}/shims"), manager);

        var c = await Claude(f);

        Assert.True(c.Found);
        Assert.Equal($"{home}/shims/claude", c.LauncherPath);
        Assert.Null(c.Version);
        Assert.Contains(c.Problems, p => p.Contains(manager switch { "volta" => "exit code 126", "asdf" => "could not be followed", _ => "a version manager" }));
        Assert.Equal(manager switch { "volta" => [$"{home}/shims/volta-shim"], "asdf" => [$"{home}/shims/claude"], _ => Array.Empty<string>() }, c.ReadOnlyFolders);
    }

    [Fact]
    public async Task AnAgentWithoutNodeGivesWayToOneThatRuns()
    {
        var f = Dock(TargetOs.Linux, "/home/u", "/opt/npm/bin")
            .File("/opt/npm/lib/node_modules/@anthropic-ai/claude-code/cli.js", "#!/usr/bin/env node\n")
            .Link("/opt/npm/bin/claude", "../lib/node_modules/@anthropic-ai/claude-code/cli.js")
            .File("/usr/bin/claude", FakeHost.Elf);

        Assert.Equal("/usr/bin/claude", (await Claude(f)).LauncherPath);
    }

    [Fact]
    public async Task TheCopyThatWorksTodayStaysWhenEveryOtherIsBroken()
    {
        // Its own --version fails too: what was reported before is still what is reported.
        var f = WithShim(Dock(TargetOs.Linux, "/home/u", "/home/u/shims"), "volta").File("/usr/bin/claude", FakeHost.Elf);
        f.Respond = _ => new CliProbeResult(null, "", "", true);

        var c = await Claude(f);

        Assert.Equal("/usr/bin/claude", c.LauncherPath);
        Assert.Contains("did not answer", Assert.Single(c.Problems));
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task AProgramInASharedFolderIsGrantedAlone(TargetOs os, string home)
    {
        var f = Dock(os, home, $"{home}/bin").File($"{home}/bin/claude", Native(os)).File($"{home}/bin/other", Native(os));

        var c = await Claude(f);

        Assert.Equal("2.1.318", c.Version);
        Assert.Equal([$"{home}/bin/claude"], c.ReadOnlyFolders);
        Assert.Equal([$"{home}/bin/claude"], CliInstall.FromDetected(os, home, c, new FakeFolders(os, $"{home}/bin/claude")).Command);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task ANodeInASharedFolderIsGrantedAloneWhateverItsName(TargetOs os, string home)
    {
        var package = $"{home}/npm/lib/node_modules/@anthropic-ai/claude-code";
        var f = Dock(os, home, $"{home}/npm/bin", $"{home}/.local/bin")
            .File($"{package}/cli.js", "#!/usr/bin/env node\n").Link($"{home}/npm/bin/claude", "../lib/node_modules/@anthropic-ai/claude-code/cli.js")
            .File($"{home}/.local/bin/node22", Native(os)).Link($"{home}/.local/bin/node", "node22");

        var c = await Claude(f);

        Assert.Equal([package, $"{home}/.local/bin/node22"], c.ReadOnlyFolders);
        var run = CliInstall.FromDetected(os, home, c, new FakeFolders(os, $"{package}/cli.js", $"{home}/.local/bin/node22"));
        Assert.Equal([$"{home}/.local/bin/node22", $"{package}/cli.js"], run.Command);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task ALinkedFolderIsGrantedByItsRealPath(TargetOs os, string home)
    {
        var f = Dock(os, home, $"{home}/bin").Link($"{home}/bin", "/data/tools").File("/data/tools/claude", Native(os));

        var c = await Claude(f);

        Assert.Equal($"{home}/bin/claude", c.LauncherPath);
        Assert.Equal(["/data/tools/claude"], c.ReadOnlyFolders);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task AProgramDirectlyInTheHomeFolderIsRefused(TargetOs os, string home)
    {
        var f = Dock(os, home, home).File($"{home}/claude", Native(os));

        var alone = await Claude(f);
        Assert.True(alone.Found);
        Assert.Empty(alone.ReadOnlyFolders);
        Assert.Contains(alone.Problems, p => p.Contains("whole home folder"));
        var e = Assert.Throws<ArgumentException>(() => CliInstall.FromDetected(os, home, alone, new FakeFolders(os, $"{home}/claude")));
        Assert.Contains("whole home folder", e.Message);

        f.File("/usr/bin/claude", Native(os));
        Assert.Equal("/usr/bin/claude", (await Claude(f)).LauncherPath);
    }

    [Theory]
    [MemberData(nameof(Systems))]
    public async Task YawbleAgentOutsideItsOwnFolderIsGrantedAlone(TargetOs os, string home)
    {
        var f = Dock(os, home, $"{home}/bin").File($"{home}/bin/yawble-agent", Native(os));
        f.VersionOutput = "yawble-agent 2026.12.01.1";

        Assert.Equal([$"{home}/bin/yawble-agent"], (await new YawbleAgentDetector().DetectAsync(f.Host(), Ct)).ReadOnlyFolders);
    }

    [Fact]
    public async Task AGrokOfTheOtherKindInTheTerminalDoesNotTakeAWorkingOnesPlace()
    {
        var f = Dock(TargetOs.Linux, "/home/u", "/home/u/bin").File("/home/u/bin/grok", FakeHost.Elf).File("/usr/bin/grok", FakeHost.Elf);
        f.Respond = p => new CliProbeResult(0, p.FileName == "/usr/bin/grok" ? "grok 1.0.77 (x) [stable]" : "grok 2.0.9 (x) [unified]", "", false);

        var legacy = await new GrokDetector().DetectAsync(f.Host(), Ct);
        Assert.Equal(("/usr/bin/grok", null), (legacy.LauncherPath, legacy.WrongAgent));
        var unified = await new GrokUnifiedDetector().DetectAsync(f.Host(), Ct);
        Assert.Equal(("/home/u/bin/grok", null), (unified.LauncherPath, unified.WrongAgent));
        Assert.Equal(["/home/u/bin/grok"], unified.ReadOnlyFolders);
        Assert.DoesNotContain(unified.Problems, p => p.Contains("not on your PATH"));
        if (unified.SignIn?.SignInCommand is { } command) Assert.DoesNotContain("/home/u/bin", command); // by name: the terminal finds it
    }

    [Fact]
    public async Task RelativeEntriesOfTheTerminalsPathAreIgnored()
    {
        var f = Dock(TargetOs.Linux, "/home/u", "bin", "./node_modules/.bin", ".").File("/bin/claude", FakeHost.Elf);

        Assert.Equal("/bin/claude", (await Claude(f)).LauncherPath);
    }

    [Fact]
    public async Task FishFindsAnNvmAgentToo()
    {
        const string nvm = "/home/u/.nvm/versions/node/v22.11.0";
        var f = WithNvm(Dock(TargetOs.Linux, "/home/u", $"{nvm}/bin"), nvm);
        f.Shell = "/usr/bin/fish";

        Assert.Equal($"{nvm}/bin/claude", (await Claude(f)).LauncherPath);
        Assert.Contains("(string join : $PATH)", Assert.Single(f.ShellRuns).Arguments[1]);
    }

    [Fact]
    public async Task WindowsNeverAsksAShell()
    {
        var f = new FakeHost(TargetOs.Windows, @"C:\Users\u").File(@"C:\tools\claude.exe", FakeHost.Pe);
        f.Vars["SHELL"] = "/bin/bash";
        f.ShellPath = [@"C:\tools"];

        Assert.False((await Claude(f)).Found);
        Assert.Empty(f.ShellRuns);
    }

    // ---------------------------------------------------------------- the time the shell takes

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly CliProbeResult TimedOut = new(null, "", "", true);

    /// <summary>An nvm agent, with one reader of the shell for every detection, as in the real app.</summary>
    private static (FakeHost Host, Clock Clock) Shared()
    {
        const string nvm = "/home/u/.nvm/versions/node/v22.11.0";
        var f = WithNvm(Dock(TargetOs.Linux, "/home/u", $"{nvm}/bin"), nvm);
        var clock = new Clock();
        f.SharedShell = new LoginShellPath(f.ShellProcess, clock);
        return (f, clock);
    }

    [Fact]
    public async Task OneAnswerIsUsedForAMinute()
    {
        var (f, clock) = Shared();
        Assert.True((await Claude(f)).Found);
        clock.Now += LoginShellPath.Reuse - TimeSpan.FromSeconds(1);
        Assert.True((await Claude(f)).Found);
        Assert.Single(f.ShellRuns);

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.True((await Claude(f)).Found);
        Assert.Equal(2, f.ShellRuns.Count);
        Assert.Equal(TimeSpan.FromMinutes(1), LoginShellPath.Reuse);
    }

    [Fact]
    public async Task ATimeOutUsesTheLastGoodPath()
    {
        var (f, clock) = Shared();
        Assert.True((await Claude(f)).Found);

        f.ShellRespond = _ => TimedOut;
        clock.Now += LoginShellPath.Reuse;
        Assert.True((await Claude(f)).Found);
        clock.Now += LoginShellPath.Reuse;
        Assert.True((await Claude(f)).Found);
        Assert.Equal(3, f.ShellRuns.Count);
    }

    [Fact]
    public async Task ATimeOutWithNoEarlierAnswerIsTodaysSearchAndIsReusedToo()
    {
        var (f, clock) = Shared();
        f.ShellRespond = _ => TimedOut;
        Assert.False((await Claude(f)).Found);
        f.File("/usr/bin/claude", FakeHost.Elf);
        Assert.Equal("/usr/bin/claude", (await Claude(f)).LauncherPath);
        Assert.Single(f.ShellRuns);

        f.ShellRespond = null;
        clock.Now += LoginShellPath.Reuse;
        Assert.Contains("/.nvm/", (await Claude(f)).LauncherPath);
    }

    private sealed class HeldShell : ICliProcessRunner
    {
        public TaskCompletionSource<CliProbeResult> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Runs;

        public Task<CliProbeResult> RunAsync(CliProbeCommand command, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Answer.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task CallersShareOneShellAndOneGivingUpDoesNotStopIt()
    {
        var shell = new HeldShell();
        var path = new LoginShellPath(shell);
        using var gaveUp = new CancellationTokenSource();
        var first = path.GetAsync("/bin/zsh", gaveUp.Token);
        var second = path.GetAsync("/bin/zsh", Ct);

        await gaveUp.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        shell.Answer.SetResult(new CliProbeResult(0, $"{DetectionHost.LoginShellMarker}/a:/b{DetectionHost.LoginShellMarker}", "", false));

        Assert.Equal(["/a", "/b"], await second);
        Assert.Equal(1, shell.Runs);
    }

    /// <summary>A program the profile left running can hold the output open for good: the read still ends.</summary>
    [Fact]
    public async Task AShellThatNeverAnswersIsGivenUp()
    {
        Assert.Null(await new LoginShellPath(new HeldShell()).GetAsync("/bin/zsh", Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }
}
