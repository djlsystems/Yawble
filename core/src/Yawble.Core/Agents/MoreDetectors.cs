using Yawble.Core.Policy;

namespace Yawble.Core.Agents;

/// <summary>
/// OpenAI's Codex CLI. Layouts: the Windows installer (%LOCALAPPDATA%\Programs\OpenAI\Codex\bin\codex.exe, with
/// codex-code-mode-host.exe beside it), npm (@openai/codex, a native binary inside the
/// package), Homebrew. Config and sign-in: ~/.codex ($CODEX_HOME), blocked; the sign-in file is copied per run.
/// </summary>
public sealed class CodexDetector : AgentCliDetector
{
    public override string CliId => AgentClis.Codex;

    protected override string Command => "codex";

    protected override IReadOnlyDictionary<string, string> VersionEnvironment { get; } = new Dictionary<string, string>();

    protected override IEnumerable<string?> KnownLaunchers(DetectionHost h)
    {
        if (h.Os == TargetOs.Windows)
        {
            yield return h.FromVar("LOCALAPPDATA", "Programs", "OpenAI", "Codex", "bin", "codex.exe");
            yield return h.FromVar("APPDATA", "npm", "codex.cmd");
            yield break;
        }
        yield return h.Combine(h.Home, ".local", "bin", "codex");
        yield return h.Os == TargetOs.MacOS ? "/opt/homebrew/bin/codex" : "/home/linuxbrew/.linuxbrew/bin/codex";
        yield return "/usr/local/bin/codex";
    }

    public override CliSignIn? SignIn(DetectionHost h) => SignInCatalog.Codex(h);

    public override IReadOnlyList<string> ConfigFolders(DetectionHost h)
    {
        var list = new List<string> { h.Combine(h.Home, ".codex") };
        if (h.FromVar("CODEX_HOME") is { } custom && !list.Any(c => h.Paths.Same(c, custom))) list.Add(custom);
        return list;
    }

    protected override InstallLayout? NativeLayout(DetectionHost h, ResolvedProgram p)
    {
        var dir = h.Parent(p.Executable);
        var segs = h.Segments(p.Executable);
        // ...\Programs\OpenAI\Codex\bin\codex.exe: the bin folder holds everything the CLI runs.
        if (dir is not null && segs.Count >= 4 && segs[^2].Equals("bin", StringComparison.OrdinalIgnoreCase)
            && segs[^3].Equals("Codex", StringComparison.OrdinalIgnoreCase) && segs[^4].Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
            return new InstallLayout("native", [dir]);
        return null;
    }

    protected override string? CheckVersionOutput(string stdout) =>
        stdout.TrimStart().StartsWith("codex", StringComparison.OrdinalIgnoreCase) ? null : "Its --version output does not look like OpenAI's Codex CLI ('codex-cli <version>').";

    public override string InstallHelp(TargetOs os) =>
        "Install OpenAI's Codex CLI yourself (https://developers.openai.com/codex/cli, or with Node.js: npm install -g @openai/codex), "
        + "then sign in once in your own terminal: run 'codex' and choose Sign in with ChatGPT (or 'codex login'). Then reopen this dialog.";
}

/// <summary>
/// GitHub Copilot CLI. Layouts:
/// <list type="bullet">
/// <item>npm (@github/copilot, run by node: npm-loader.js), WinGet, Homebrew (cask copilot-cli): the shared rules, except
/// that off Windows node is granted as the single file, because /usr/local/bin may hold it.</item>
/// <item>Install script, macOS/Linux (curl -fsSL https://gh.io/copilot-install | bash): one native program put straight
/// into ~/.local/bin, or /usr/local/bin as root. Grant: that file, never the folder it shares with other programs. The
/// same for a program anywhere else.</item>
/// <item>The GitHub CLI's own copy, macOS/Linux (gh copilot downloads it when there is no copilot on PATH):
/// $XDG_DATA_HOME/gh/copilot/copilot, else ~/.local/share/gh/copilot/copilot. Grant: its folder, which holds nothing else.
/// It is run directly; gh is never started.</item>
/// </list>
/// Config: ~/.copilot, blocked. Sign-in: the OS credential store (<see cref="SignInCatalog.Copilot"/>).
/// </summary>
public sealed class CopilotDetector : AgentCliDetector
{
    public override string CliId => AgentClis.Copilot;

    protected override string Command => "copilot";

    protected override IReadOnlyDictionary<string, string> VersionEnvironment { get; } = new Dictionary<string, string>
    {
        ["COPILOT_AUTO_UPDATE"] = "false",
    };

    protected override IEnumerable<string?> KnownLaunchers(DetectionHost h)
    {
        if (h.Os == TargetOs.Windows)
        {
            yield return h.FromVar("APPDATA", "npm", "copilot.cmd");
            yield return h.FromVar("LOCALAPPDATA", "Microsoft", "WinGet", "Links", "copilot.exe");
            yield break;
        }
        yield return h.Os == TargetOs.MacOS ? "/opt/homebrew/bin/copilot" : "/home/linuxbrew/.linuxbrew/bin/copilot";
        yield return h.Combine(h.Home, ".local", "bin", "copilot");
        yield return "/usr/local/bin/copilot";
        // Last, as gh itself does: its copy counts only where there is no other install.
        yield return h.FromVar("XDG_DATA_HOME", "gh", "copilot", "copilot");
        yield return h.Combine(h.Home, ".local", "share", "gh", "copilot", "copilot");
    }

    /// <summary>Whether a macOS or Linux path is the copy the GitHub CLI downloaded for itself.</summary>
    internal static bool IsGhCopy(string path) => path.EndsWith("/gh/copilot/copilot", StringComparison.Ordinal);

    protected override bool WarnsWhenOffPath(DetectionHost h, string launcher) => !IsGhCopy(launcher);

    protected override IEnumerable<string> LayoutWarnings(DetectionHost h, ResolvedProgram p)
    {
        if (IsGhCopy(p.Launcher))
            yield return "This is the copy of GitHub Copilot that the GitHub CLI downloaded. Your own terminal starts it with 'gh copilot': use that where a message says to run 'copilot'.";
    }

    public override CliSignIn? SignIn(DetectionHost h) => SignInCatalog.Copilot(h);

    public override IReadOnlyList<string> ConfigFolders(DetectionHost h)
    {
        var list = new List<string> { h.Combine(h.Home, ".copilot") };
        if (h.FromVar("COPILOT_HOME") is { } custom && !list.Any(c => h.Paths.Same(c, custom))) list.Add(custom);
        return list;
    }

    protected override InstallLayout? NativeLayout(DetectionHost h, ResolvedProgram p)
    {
        if (h.Os == TargetOs.Windows || h.Parent(p.Executable) is not { } dir) return null;
        if (IsGhCopy(p.Executable)) return new InstallLayout("native", [dir]);
        var script = h.Paths.Same(dir, h.Canonical(h.Combine(h.Home, ".local", "bin"))) || h.Paths.Same(dir, h.Canonical("/usr/local/bin"));
        return new InstallLayout(script ? "native" : "other", [p.Executable]);
    }

    protected override string? NodeGrant(DetectionHost h, string node) => h.Os == TargetOs.Windows ? base.NodeGrant(h, node) : node;

    protected override string? CheckVersionOutput(string stdout) =>
        stdout.Contains("Copilot", StringComparison.OrdinalIgnoreCase) ? null : "Its --version output does not look like GitHub Copilot CLI.";

    /// <summary>GitHub's install script for macOS and Linux: it needs neither Homebrew, Node.js nor root.</summary>
    public const string PosixInstall = "curl -fsSL https://gh.io/copilot-install | bash";

    public override string InstallHelp(TargetOs os) => os == TargetOs.Windows
        ? "Install GitHub Copilot CLI yourself (with Node.js 22+: npm install -g @github/copilot; or winget install GitHub.Copilot), then "
          + "sign in once in your own terminal: run 'copilot' and type /login. Then reopen this dialog. Official page: https://github.com/features/copilot/cli"
        : $"Install GitHub Copilot CLI yourself, then sign in once in your own terminal: {PosixInstall} "
          + "(or: brew install --cask copilot-cli, or with Node.js 22+: npm install -g @github/copilot). "
          + "Open a new terminal, run 'copilot' and type /login, then reopen this dialog. Official page: https://github.com/features/copilot/cli";

    /// <summary>What Install answers on macOS and Linux, where the app opens no terminal for it.</summary>
    public const string PosixInstallRefusal =
        "The app opens a terminal for an install on Windows only. To install GitHub Copilot, run this in your own terminal: " + PosixInstall;

    /// <summary>What Update answers on macOS and Linux, where the app opens no terminal for it: the way that fits the install.</summary>
    public static string PosixUpdateRefusal(string executable, string installKind)
    {
        const string windowsOnly = "The app opens a terminal for an update on Windows only. ";
        const string run = windowsOnly + "To update GitHub Copilot, run this in your own terminal: ";
        if (IsGhCopy(executable))
            return windowsOnly + "The GitHub CLI downloaded this copy of GitHub Copilot and never updates it. To get the newest one, run this in your own terminal: "
                + "gh copilot --remove, then gh copilot";
        return installKind switch
        {
            "npm" => run + "npm install -g @github/copilot",
            "homebrew" => run + "brew upgrade --cask " + Cask(executable),
            // As root, so 'copilot update' could not replace it.
            "native" when executable.StartsWith("/usr/local/", StringComparison.Ordinal) => run + "curl -fsSL https://gh.io/copilot-install | sudo bash",
            "native" => run + "copilot update",
            _ => windowsOnly + "Update GitHub Copilot the way you installed it.",
        };
    }

    /// <summary>The cask of .../Caskroom/&lt;cask&gt;/...: copilot-cli, or its prerelease.</summary>
    private static string Cask(string executable) => executable.Contains("/Caskroom/copilot-cli@prerelease/", StringComparison.Ordinal) ? "copilot-cli@prerelease" : "copilot-cli";
}

/// <summary>
/// Yawble's own agent CLI (yawble-agent), a single static binary. Layouts, from its installers (install.ps1 / install.sh):
/// Windows %LOCALAPPDATA%\Programs\yawble-agent\yawble-agent.exe, macOS/Linux ~/.local/bin/yawble-agent. Config, sessions
/// and its own sign-in: ~/.yawble-agent ($YAWBLE_AGENT_HOME), blocked. "--version" prints "yawble-agent &lt;version&gt;"
/// (yyyy.mm.dd.N, or a "+dev.&lt;sha&gt;" build); its update check is off for the probe (YAWBLE_AGENT_NO_UPDATE=1).
/// </summary>
public sealed partial class YawbleAgentDetector : AgentCliDetector
{
    public override string CliId => AgentClis.YawbleAgent;

    protected override string Command => "yawble-agent";

    /// <summary>The variable that turns yawble-agent's update check off everywhere.</summary>
    public const string NoUpdateVariable = "YAWBLE_AGENT_NO_UPDATE";

    /// <summary>The variable that moves yawble-agent's data folder (default ~/.yawble-agent).</summary>
    public const string HomeVariable = "YAWBLE_AGENT_HOME";

    protected override IReadOnlyDictionary<string, string> VersionEnvironment { get; } = new Dictionary<string, string>
    {
        [NoUpdateVariable] = "1",
    };

    protected override IEnumerable<string?> KnownLaunchers(DetectionHost h)
    {
        if (h.Os == TargetOs.Windows)
        {
            yield return h.FromVar("LOCALAPPDATA", "Programs", "yawble-agent", "yawble-agent.exe");
            yield break;
        }
        yield return h.Combine(h.Home, ".local", "bin", "yawble-agent");
        yield return "/usr/local/bin/yawble-agent";
    }

    public override IReadOnlyList<string> ConfigFolders(DetectionHost h)
    {
        var list = new List<string> { h.Combine(h.Home, ".yawble-agent") };
        if (h.FromVar(HomeVariable) is { } custom && !list.Any(c => h.Paths.Same(c, custom))) list.Add(custom);
        return list;
    }

    protected override InstallLayout? NativeLayout(DetectionHost h, ResolvedProgram p) =>
        h.Parent(p.Executable) is { } dir ? new InstallLayout("native", [dir]) : null;

    /// <summary>~/.local/bin and the like hold other programs too.</summary>
    protected override bool OwnsFolder(DetectionHost h, string folder) => h.FileName(folder) == "yawble-agent";

    /// <summary>
    /// The line of a --version output that is yawble-agent's own version line, trimmed: "yawble-agent", then the version
    /// and nothing after it. A leading byte order mark is dropped; blank lines, WARNING:/[INFO] lines and notices
    /// ("yawble-agent 2026.12.09.1 is available", "Update available: ...") are skipped. Null when there is none.
    /// </summary>
    public static string? VersionLine(string? output) =>
        (output ?? "").Split('\n').Select(l => l.Trim().TrimStart('\uFEFF').Trim()).FirstOrDefault(l => OwnVersion().IsMatch(l));

    protected override string VersionSource(string stdout) => VersionLine(stdout) ?? "";

    protected override string? CheckVersionOutput(string stdout) =>
        VersionLine(stdout) is null ? "Its --version output does not look like Yawble Agent ('yawble-agent <version>')." : null;

    public override string InstallHelp(TargetOs os) => os == TargetOs.Windows
        ? "Install Yawble Agent yourself from https://cloud.yawble.ai/agent (in PowerShell: irm https://cloud.yawble.ai/agent/install.ps1 | iex), "
          + "then open a new terminal and run 'yawble-agent' once to set it up. Then reopen this dialog."
        : "Install Yawble Agent yourself from https://cloud.yawble.ai/agent (curl -fsSL https://cloud.yawble.ai/agent/install.sh | sh), "
          + "then open a new terminal and run 'yawble-agent' once to set it up. Then reopen this dialog.";

    /// <summary>"yawble-agent", then an optional v and an x.y.z[.n] version with any suffix, and nothing after it.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^yawble-agent\s+v?[0-9]+\.[0-9]+\.[0-9]+\S*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex OwnVersion();
}
