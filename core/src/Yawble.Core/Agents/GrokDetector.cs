using Yawble.Core.Policy;

namespace Yawble.Core.Agents;

/// <summary>
/// xAI's Grok Build CLI (https://x.ai/cli), NOT the community grok-cli on npm (@vibe-kit/grok-cli), which also
/// installs a 'grok' command. Layouts, from xAI's own installers (install.sh / install.ps1):
/// <list type="bullet">
/// <item>macOS/Linux (curl -fsSL https://x.ai/cli/install.sh | bash): the binary is downloaded to
/// ~/.grok/downloads/grok-&lt;version&gt;-&lt;platform&gt;; ~/.grok/bin/grok and ~/.grok/bin/agent are RELATIVE symlinks
/// to ../downloads/... (absolute when $GROK_BIN_DIR is elsewhere); when ~/.grok/bin is not on PATH the installer
/// also links ~/.local/bin/grok or /usr/local/bin/grok -> ~/.grok/bin/grok. Grant: ~/.grok/downloads only.
/// E.g. ~/.grok/bin/grok -> ../downloads/grok-&lt;version&gt;-linux-x86_64.</item>
/// <item>Windows (irm https://x.ai/cli/install.ps1 | iex): grok.exe is COPIED to %USERPROFILE%\.grok\bin\grok.exe
/// (and agent.exe, with grove.exe, grove-fsmonitor.exe, grove-credential.exe beside it) and %USERPROFILE%\.grok\bin
/// is put on the user PATH; a bundled MinGit is unpacked to %LOCALAPPDATA%\grok\git\&lt;version&gt;. Grant:
/// ~\.grok\bin and %LOCALAPPDATA%\grok\git when present.</item>
/// <item>A plain copy in ~/.grok/bin or $GROK_BIN_DIR on macOS/Linux (the installer copies when the Cursor CLI owns
/// the names): that folder.</item>
/// </list>
/// Config/credentials (never opened, reported to be blocked): ~/.grok as a whole (auth.json, sessions, config.toml,
/// memory ...), and $GROK_HOME when set. The granted downloads/bin folder lies inside it: the launcher must block
/// ~/.grok and allow only that one folder read-only. Auto-update is off for the probe: GROK_DISABLE_AUTOUPDATER=1 and
/// --no-auto-update (grok --no-auto-update --version with an empty HOME writes nothing), and so are experiments.
/// <para>
/// Two builds answer to 'grok': the 1.0.x CLI ("grok 1.0.100 (a43f92cc35ed) [stable]") and the unified 2.x CLI, xAI's
/// agent-host binary, which the installer also copies to ~/.grok/bin/grok.exe beside agent-host.exe ("grok 2.0.9
/// (a43f92cc35ed, public 1.0.100) [unified]"). The app runs them as two agents: this detector is the "Grok" agent's (1.0.x),
/// <see cref="GrokUnifiedDetector"/> the "Grok (unified)" agent's. Both find the same program; <see cref="KindOf"/> tells
/// which build it is, and the agent that cannot run it gets <see cref="DetectedCli.WrongAgent"/>.
/// </para>
/// </summary>
public partial class GrokDetector : AgentCliDetector
{
    /// <summary><see cref="DetectedCli.Variant"/> of the 1.0.x CLI.</summary>
    public const string Legacy = "legacy";

    /// <summary><see cref="DetectedCli.Variant"/> of the unified 2.x CLI.</summary>
    public const string Unified = "unified";

    public override string CliId => AgentClis.Grok;

    /// <summary>The build this agent runs: <see cref="Legacy"/> here, <see cref="Unified"/> for <see cref="GrokUnifiedDetector"/>.</summary>
    protected virtual string Runs => Legacy;

    protected override string Command => "grok";

    protected override IReadOnlyDictionary<string, string> VersionEnvironment { get; } = new Dictionary<string, string>
    {
        ["GROK_DISABLE_AUTOUPDATER"] = "1",
        ["GROK_DISABLE_EXPERIMENTS"] = "1",
    };

    /// <summary>
    /// Which build printed this --version output: <see cref="Unified"/> or <see cref="Legacy"/>, or null when it is not
    /// "grok &lt;version&gt; ...". The version line is read (<see cref="VersionLine"/>); it names a build only when it is a
    /// real version line ("grok x.y.z", then nothing, a "(...)" or a "[...]" marker), never a notice such as
    /// "grok 3.0.0 is available" or a line with no version. A trailing [unified] or [stable] marker on it decides; without
    /// one, the first version after "grok " (the CLI's own; 2.x also prints the public version it matches) is unified from
    /// major 2 up.
    /// </summary>
    public static string? KindOf(string? output)
    {
        var line = VersionLine(output);
        if (line is null) return null;
        var version = GrokVersion().Match(line);
        if (!version.Success) return null;
        if (line.EndsWith("[unified]", StringComparison.OrdinalIgnoreCase)) return Unified;
        if (line.EndsWith("[stable]", StringComparison.OrdinalIgnoreCase)) return Legacy;
        if (!int.TryParse(version.Groups[1].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var major)) return null;
        return major >= 2 ? Unified : Legacy;
    }

    /// <summary>
    /// The line of a --version output that names the build, trimmed: a leading byte order mark is dropped, and blank lines,
    /// lines that are not "grok x.y.z ..." (a warning) and notices ("grok 3.0.0 is available": words after the version
    /// rather than a "(...)" or a marker) are skipped. A version line ending in a [unified] or [stable] marker comes before
    /// one without. With no version line, the first non-blank line (which then names no build); null for empty output.
    /// </summary>
    public static string? VersionLine(string? output)
    {
        var lines = Lines(output);
        if (lines.Count == 0) return null;
        var versions = lines.Where(l => GrokVersion().IsMatch(l)).ToList();
        return versions.FirstOrDefault(l => l.EndsWith("[unified]", StringComparison.OrdinalIgnoreCase) || l.EndsWith("[stable]", StringComparison.OrdinalIgnoreCase))
            ?? versions.FirstOrDefault() ?? lines[0];
    }

    private static List<string> Lines(string? output) =>
        (output ?? "").Split('\n').Select(l => l.TrimStart(Bom).Trim()).Where(l => l.Length > 0).ToList();

    private const char Bom = '\uFEFF';

    /// <summary>
    /// A version line: "grok " then the CLI's own version (an optional v, then x.y.z in ASCII digits, then any suffix
    /// without spaces) at the start of a line, followed by nothing or by a "(" or "[" after a space. Words after the
    /// version ("grok 3.0.0 is available") make it a notice, not a version line.
    /// </summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^grok \s*v?([0-9]+)\.[0-9]+\.[0-9]+\S*(?:\s*$|\s+[(\[])", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex GrokVersion();

    /// <summary>"grok " then an x.y.z version at the start of a line: a version line or a notice.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^grok \s*v?[0-9]+\.[0-9]+\.[0-9]+", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex GrokVersionOrNotice();

    /// <summary>The version line when there is one; otherwise the output without notices, whose version is not the CLI's own.</summary>
    protected override string VersionSource(string stdout) => VersionLine(stdout) is { } line && GrokVersion().IsMatch(line)
        ? line
        : string.Join("\n", Lines(stdout).Where(l => !GrokVersionOrNotice().IsMatch(l)));

    protected override DetectedCli WithVersionOutput(DetectionHost h, DetectedCli found, string? versionOutput)
    {
        var kind = KindOf(versionOutput);
        // An agent that cannot run on this system is refused whichever build is installed, a build it cannot name included.
        if (found.NotOnThisSystem) return Refused(found, kind, InstallHelp(h.Os));
        if (kind is null) return found;
        if (kind == Runs) return found with { Variant = kind };
        return Refused(found, kind, kind == Unified
            ? $"The Grok CLI on this computer is {found.Version ?? "of unknown version"}, the unified CLI (grok 2.x). "
              + (h.Os == TargetOs.Windows
                  ? $"The 'Grok Build (xAI)' agent needs Grok 1.0.x, the version that works on Windows. To install it, in PowerShell: {WindowsInstall}"
                  : "The 'Grok' agent needs Grok 1.0.x. "
                    + "The 'Grok (unified)' agent is the agent for Grok 2.x and works only if this computer already has a Grok (xAI) sign-in.")
            : $"grok {found.Version ?? "1.0.x"} is installed; Grok (unified) needs Grok 2.x. "
              + "Set the team or member to the 'Grok' agent, which runs 1.0.x.");
    }

    /// <summary>The installed CLI is not one this agent runs: the reason, and no sign-in command.</summary>
    private static DetectedCli Refused(DetectedCli found, string? kind, string why) => found with
    {
        Variant = kind, WrongAgent = why, Problems = [.. found.Problems, why],
        SignIn = found.SignIn is { } s ? s with { SignInCommand = null } : null,
    };

    /// <summary>The 1.0.x release the Windows install command asks for: one that runs in the Windows sandbox.</summary>
    public const string WindowsVersion = "1.0.112";

    /// <summary>
    /// xAI's documented PowerShell command for a chosen version. Without a version its installer gives the latest stable
    /// release, which need not be 1.0.x. Single quotes: the install window drops a double quote.
    /// </summary>
    public const string WindowsInstall = "$env:GROK_VERSION='" + WindowsVersion + "'; irm https://x.ai/cli/install.ps1 | iex";

    /// <summary>The unified agent's sign-in command: grok by name when its folder is on the PATH, else its full path quoted.</summary>
    protected override DetectedCli WithLauncher(DetectionHost h, DetectedCli found, bool onPath) =>
        GrokSignIn.SignInAvailable && Runs == Unified && found.SignIn is { } s && found.LauncherPath is { } launcher
            ? found with { SignIn = s with { SignInCommand = GrokSignIn.Command(h.Os, onPath ? null : launcher) } }
            : found;

    protected override IReadOnlyList<string> VersionArguments => ["--no-auto-update", "--version"];

    protected override IEnumerable<string?> KnownLaunchers(DetectionHost h)
    {
        yield return h.FromVar("GROK_BIN_DIR", h.Exe("grok"));
        yield return h.Combine(h.Home, ".grok", "bin", h.Exe("grok"));
    }

    public override CliSignIn? SignIn(DetectionHost h) => Runs == Unified ? SignInCatalog.GrokUnified(h) : SignInCatalog.Grok(h);

    public override IReadOnlyList<string> ConfigFolders(DetectionHost h)
    {
        var list = new List<string> { h.Combine(h.Home, ".grok") };
        if (h.FromVar("GROK_HOME") is { } custom && !list.Any(c => h.Paths.Same(c, custom))) list.Add(custom);
        return list;
    }

    protected override InstallLayout? NativeLayout(DetectionHost h, ResolvedProgram p)
    {
        var grokDir = h.Combine(h.Home, ".grok");
        var downloads = h.Combine(grokDir, "downloads");
        if (h.Paths.Same(h.Parent(p.Executable) ?? "", downloads)) return new InstallLayout("native", [downloads]);

        var bin = h.FromVar("GROK_BIN_DIR") ?? h.Combine(grokDir, "bin");
        var dir = h.Parent(p.Executable) ?? "";
        // The whole bin folder: grok.exe, and on Windows the unified CLI's agent-host.exe beside it (2.x is that binary).
        if (h.Paths.Same(dir, bin) || h.Paths.Same(dir, h.Combine(grokDir, "bin")))
        {
            var folders = new List<string> { dir };
            if (h.Os == TargetOs.Windows && h.FromVar("LOCALAPPDATA", "grok", "git") is { } git && h.Fs.DirectoryExists(git)) folders.Add(git);
            return new InstallLayout("native", folders);
        }
        return null;
    }

    protected override string? NotThisCli(DetectionHost h, ResolvedProgram p) =>
        h.Segments(p.Executable).Any(s => s.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
            ? $"The 'grok' at {p.Launcher} is the community grok-cli from npm, not xAI's Grok Build CLI. The app does not run it."
            : null;

    protected override string? CheckVersionOutput(string stdout) =>
        VersionLine(stdout) is { } line && line.StartsWith("grok ", StringComparison.OrdinalIgnoreCase)
            ? null
            : "Its --version output does not look like xAI's Grok Build CLI ('grok <version> ...').";

    public override string InstallHelp(TargetOs os) => os == TargetOs.Windows
        ? $"Install xAI's Grok Build CLI yourself, then sign in once in your own terminal. In PowerShell: {WindowsInstall} . "
          + $"This agent needs Grok 1.0.x, the version that works on Windows. Open a new terminal, {GrokSignIn.LoginWords}, then reopen this dialog. Official page: https://x.ai/cli"
        : "Install xAI's Grok Build CLI yourself, then sign in once in your own terminal: curl -fsSL https://x.ai/cli/install.sh | bash . "
          + $"This agent needs Grok 1.0.x. Open a new terminal, {GrokSignIn.LoginWords}, then reopen this dialog. Official page: https://x.ai/cli "
          + "(not the community 'grok-cli' npm package).";
}

/// <summary>
/// The "Grok (unified)" agent's CLI: xAI's grok 2.x, found exactly as <see cref="GrokDetector"/> finds grok (same command,
/// install folders, config folders and sign-in file). Its runs use the person's own xAI/Grok session, held by the gateway.
/// On Windows it runs nothing: grok 2.x cannot start in the Windows sandbox, so every installed grok is refused there.
/// </summary>
public sealed class GrokUnifiedDetector : GrokDetector
{
    public override string CliId => AgentClis.GrokUnified;

    protected override string Runs => Unified;

    /// <summary>Why this agent cannot run on Windows, whatever grok is installed there, or none.</summary>
    public const string NotOnWindows =
        "Grok 2.x cannot run in the Windows sandbox yet, so Grok (unified) does not work on Windows. "
        + "A computer with Grok 1.0.x uses the 'Grok Build (xAI)' agent.";

    protected override bool NotOnThisSystem(TargetOs os) => os == TargetOs.Windows;

    public override string InstallHelp(TargetOs os) => os == TargetOs.Windows
        ? NotOnWindows
        : "Install xAI's Grok CLI 2.x (the unified CLI) yourself. Yawble uses only a Grok (xAI) session; a Cursor sign-in is not used. "
          + $"{GrokSignIn.Middle} Then reopen this dialog. Official page: https://x.ai/cli";
}