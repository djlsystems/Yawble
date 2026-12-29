using System.Text.RegularExpressions;
using Yawble.Core.Policy;

namespace Yawble.Core.Agents;

/// <summary>Where a program lives and what read-only folders it needs, as one install layout rule decided it.</summary>
public sealed record InstallLayout(string Kind, IReadOnlyList<string> Folders, IReadOnlyList<string>? Problems = null);

/// <summary>
/// One supported CLI. A third CLI is one new subclass added to <see cref="CliDetectorRegistry.Default"/>: its command
/// name, its known install locations, its own native layout rule, its config folders and its install help. Finding
/// the launcher, following it to the program, the shared layouts (npm, Homebrew, WinGet) and the version probe are here.
/// </summary>
public abstract partial class AgentCliDetector
{
    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);

    public abstract string CliId { get; }

    /// <summary>The command the person types.</summary>
    protected abstract string Command { get; }

    /// <summary>Where the official installers put the launcher, tried after PATH (one that no PATH has gets a problem).</summary>
    protected abstract IEnumerable<string?> KnownLaunchers(DetectionHost h);

    /// <summary>The CLI's own config and credential folders/files. Reported (never opened) so the launcher keeps them blocked.</summary>
    public abstract IReadOnlyList<string> ConfigFolders(DetectionHost h);

    public abstract string InstallHelp(TargetOs os);

    /// <summary>The CLI's own sign-in on the host, from file presence only; null when it has none.</summary>
    public virtual CliSignIn? SignIn(DetectionHost h) => null;

    /// <summary>The CLI's own installer layout (Claude's versions folder, Grok's downloads folder); null when it is not one.</summary>
    protected abstract InstallLayout? NativeLayout(DetectionHost h, ResolvedProgram program);

    /// <summary>Variables for the version probe: at least the CLI's own switch that turns its auto-update off.</summary>
    protected abstract IReadOnlyDictionary<string, string> VersionEnvironment { get; }

    protected virtual IReadOnlyList<string> VersionArguments => ["--version"];

    /// <summary>A program that answers to the command but is not this CLI (the community grok-cli); the reason, or null.</summary>
    protected virtual string? NotThisCli(DetectionHost h, ResolvedProgram program) => null;

    /// <summary>A problem with output that does not look like this CLI's own "--version".</summary>
    protected virtual string? CheckVersionOutput(string stdout) => null;

    /// <summary>The part of the --version output the version number is read from (the first x.y.z in it): all of it by default.</summary>
    protected virtual string VersionSource(string stdout) => stdout;

    /// <summary>Extra problems for a layout that works but should be changed (Claude's old ~/.claude/local install).</summary>
    protected virtual IEnumerable<string> LayoutWarnings(DetectionHost h, ResolvedProgram program) => [];

    /// <summary>Whether a launcher found only at a known place, off the person's PATH, gets the problem that says so.</summary>
    protected virtual bool WarnsWhenOffPath(DetectionHost h, string launcher) => true;

    /// <summary>
    /// What a Node.js CLI is granted of its runtime: the folder of the real node program (after links): /usr/local/bin,
    /// ~/.nvm/versions/node/&lt;v&gt;/bin, C:\Program Files\nodejs, ... Node needs nothing else beside it.
    /// </summary>
    protected virtual string? NodeGrant(DetectionHost h, string node) => h.Parent(node);

    /// <summary>
    /// Whether <paramref name="folder"/>, a folder <see cref="NativeLayout"/> named, holds this CLI only. One that other
    /// programs share is granted only for a copy found without the login shell; any other copy there gets its program file.
    /// </summary>
    protected virtual bool OwnsFolder(DetectionHost h, string folder) => true;

    /// <summary>
    /// Looks on the login shell's PATH (macOS and Linux), then on the core's, then at the known places. The usual copy is
    /// the first that exists on the core's PATH or at a known place: it is taken as it is when its turn comes. Any copy the
    /// terminal has before it is taken only when it works, so it never displaces one that does; with no usual copy, the
    /// first of them is reported with its problems. When the login shell cannot be read only the usual copy counts.
    /// </summary>
    public async Task<DetectedCli> DetectAsync(DetectionHost h, CancellationToken ct)
    {
        var config = ConfigFolders(h);
        var terminal = await h.LoginShellPathAsync(ct);
        var problems = new List<string>();
        var (usual, usualOnPath) = FindUsual(h, terminal, problems);

        DetectedCli? broken = null;
        var alsoWrong = new List<string>();
        var seen = new List<string>();
        foreach (var path in h.FindAll(terminal ?? [], Command))
        {
            var program = h.Resolve(path, terminal);
            if (usual is not null && h.Paths.Same(program.Executable, usual.Executable))
            {
                (usual, usualOnPath) = (program, true);
                break;
            }
            if (seen.Any(s => h.Paths.Same(s, program.Executable))) continue;
            seen.Add(program.Executable);
            if (NotThisCli(h, program) is { } other)
            {
                alsoWrong.Add(other);
                continue;
            }
            if (!program.Exists)
            {
                alsoWrong.AddRange(program.Problems);
                continue;
            }
            var (cli, works) = await DescribeAsync(h, program, usual: false, onPath: true, [], config, ct);
            if (works) return cli;
            broken ??= cli;
        }

        if (usual is not null)
        {
            // A desktop launch's short PATH must not report ~/.local/bin as missing: on macOS/Linux the terminal's decides.
            if (!usualOnPath && WarnsWhenOffPath(h, usual.Launcher) && !(h.Parent(usual.Launcher) is { } folder && await h.OnPersonsPathAsync(folder, ct)))
                problems.Add($"Found at {usual.Launcher}, but its folder is not on your PATH. The app runs it from there; your own terminal will not find '{Command}' until you add {h.Parent(usual.Launcher)} to PATH.");
            return (await DescribeAsync(h, usual, usual: true, usualOnPath, problems, config, ct)).Cli;
        }
        problems.AddRange(alsoWrong.Where(p => !problems.Contains(p)));
        if (broken is not null) return broken with { Problems = [.. problems, .. broken.Problems] };
        return new DetectedCli(CliId, false, null, null, null, "other", [], config, problems, InstallHelp(h.Os)) { SignIn = SignIn(h), NotOnThisSystem = NotOnThisSystem(h.Os) };
    }

    /// <summary>
    /// The copy found without the login shell: the first that exists on the core's PATH or at a known place. Why the ones
    /// before it were passed over goes to <paramref name="problems"/>.
    /// </summary>
    private (ResolvedProgram? Program, bool OnPath) FindUsual(DetectionHost h, IReadOnlyList<string>? terminal, List<string> problems)
    {
        var candidates = new List<(string Path, bool OnPath)>();
        if (h.FindOnPath(Command) is { } onPath) candidates.Add((onPath, true));
        foreach (var known in KnownLaunchers(h))
        {
            if (known is null || candidates.Any(c => h.Paths.Same(c.Path, known))) continue;
            if (h.Fs.FileExists(known) || h.Fs.LinkTarget(known) is not null) candidates.Add((known, false));
        }
        foreach (var (path, isOnPath) in candidates)
        {
            var program = h.Resolve(path, terminal);
            if (NotThisCli(h, program) is { } other) problems.Add(other);
            else if (!program.Exists) problems.AddRange(program.Problems);
            else return (program, isOnPath);
        }
        return (null, false);
    }

    /// <summary>
    /// The CLI at <paramref name="program"/> with its grants and version, and whether all of it works. A script is tried on
    /// each Node.js in turn, up to the usual one, which is taken as it is; when none works, the first is reported.
    /// </summary>
    private async Task<(DetectedCli Cli, bool Works)> DescribeAsync(DetectionHost h, ResolvedProgram program, bool usual, bool onPath,
        IReadOnlyList<string> problems, IReadOnlyList<string> config, CancellationToken ct)
    {
        (DetectedCli Cli, bool Works)? first = null;
        foreach (var node in program.Nodes)
        {
            var tried = await DescribeOnAsync(h, program, node, usual, onPath, problems, config, ct);
            if (tried.Works || node.Fallback) return tried;
            first ??= tried;
        }
        return first ?? await DescribeOnAsync(h, program, null, usual, onPath, problems, config, ct);
    }

    private async Task<(DetectedCli Cli, bool Works)> DescribeOnAsync(DetectionHost h, ResolvedProgram program, NodeCandidate? node, bool usual, bool onPath,
        IReadOnlyList<string> earlier, IReadOnlyList<string> config, CancellationToken ct)
    {
        program = program with { NodeExecutable = node?.Path };
        List<string> problems = [.. earlier, .. program.Problems];
        var shared = SharedLayout(h, program);
        var native = shared is null ? NativeLayout(h, program) : null;
        var layout = shared ?? native ?? OtherLayout(h, program);
        problems.AddRange(layout.Problems ?? []);
        problems.AddRange(LayoutWarnings(h, program));
        var folders = new List<string>();
        var granted = true;
        void Grant(string path, bool programFile)
        {
            // A single file is refused where its folder would be: a program directly in the home folder.
            if ((Unsafe(h, path, config) ?? (programFile && h.Parent(path) is { } parent ? Unsafe(h, parent, config) : null)) is { } why)
            {
                problems.Add(why);
                granted = false;
            }
            else if (!folders.Any(f => h.Paths.Same(f, path))) folders.Add(path);
        }

        DetectedCli Found(string? version) => new(CliId, true, program.Launcher, program.Executable, version, layout.Kind, folders, config, problems, InstallHelp(h.Os))
        {
            SignIn = SignIn(h),
            NotOnThisSystem = NotOnThisSystem(h.Os),
            NodeExecutable = program.NodeExecutable,
        };

        if (!usual && h.IsVersionManager(program.Executable))
        {
            problems.Add($"{program.Launcher} is started by {h.FileName(program.Executable)}, a version manager: the app could not follow it to the program.");
            return (WithLauncher(h, Found(null), onPath), false);
        }

        // asdf's shim ends in exec asdf exec "claude": followed as a wrapper, it leads back to itself.
        if (!usual && program.Kind == ProgramKind.Unknown && program.Problems.Count == 0)
            problems.Add($"{program.Executable} is a script whose program could not be followed");

        foreach (var folder in layout.Folders)
        {
            var whole = usual || shared is not null || (native is not null && OwnsFolder(h, folder));
            var path = whole ? folder : program.Executable;
            Grant(path, !usual && h.Paths.Same(path, program.Executable));
        }
        if (program.Kind == ProgramKind.NodeScript && node is not null && NodeGrant(h, node.Path) is { } nodeGrant)
        {
            var path = node.Fallback || HoldsOneNodeVersion(h, nodeGrant) ? nodeGrant : node.Path;
            Grant(path, !node.Fallback && h.Paths.Same(path, node.Path));
        }

        var (version, output) = await ProbeVersionAsync(h, program.Launcher, program, problems, ct);
        var cli = WithVersionOutput(h, WithLauncher(h, Found(version), onPath), output);
        var works = granted && folders.Count > 0 && program.Kind != ProgramKind.Unknown && version is not null
            && CheckVersionOutput(output ?? "") is null && cli.WrongAgent is null;
        return (cli, works);
    }

    /// <summary>The bin folder of one installed Node.js version: ~/.nvm/versions/node/v22.11.0/bin, .../Cellar/node/22.11.0_1/bin.</summary>
    private static bool HoldsOneNodeVersion(DetectionHost h, string folder) =>
        h.FileName(folder) == "bin" && h.Parent(folder) is { } version && VersionFolder().IsMatch(h.FileName(version));

    [GeneratedRegex(@"^v?[0-9]+\.[0-9]+\.[0-9]+(?:_[0-9]+)?$")]
    private static partial Regex VersionFolder();

    /// <summary>A found CLI, completed from where its launcher is (on the PATH or not). Unchanged by default.</summary>
    protected virtual DetectedCli WithLauncher(DetectionHost h, DetectedCli found, bool onPath) => found;

    /// <summary>
    /// A found CLI, completed from what its --version printed (null when the probe failed): which build it is, and whether
    /// this agent can run it. Unchanged by default.
    /// </summary>
    protected virtual DetectedCli WithVersionOutput(DetectionHost h, DetectedCli found, string? versionOutput) => found;

    /// <summary>This agent cannot run on that operating system, installed or not (<see cref="DetectedCli.NotOnThisSystem"/>).</summary>
    protected virtual bool NotOnThisSystem(TargetOs os) => false;

    /// <summary>
    /// A read-only grant must never be the home folder, anything above it, a filesystem root, or a config folder (or
    /// a folder holding one): the app would hand the CLI the person's files or credentials.
    /// </summary>
    private static string? Unsafe(DetectionHost h, string folder, IReadOnlyList<string> config)
    {
        if (h.RootOf(folder) is { } root && h.Paths.Same(folder, root)) return $"Not granted: {folder} is a whole drive.";
        // The folder comes from the followed-link executable, so compare against the home and config folders with their
        // links followed too (a symlinked home would otherwise pass a folder that holds it).
        if (h.IsWithin(h.Home, folder) || h.IsWithin(h.Canonical(h.Home), folder)) return $"Not granted: {folder} would expose your whole home folder. Reinstall the CLI with its official installer.";
        foreach (var c in config)
            if (h.IsWithin(c, folder) || h.IsWithin(h.Canonical(c), folder)) return $"Not granted: {folder} holds the CLI's config/credential folder {c}.";
        return null;
    }

    // -------------------------------------------------------------- shared layouts

    /// <summary>npm, Homebrew and WinGet: the same rule whichever CLI it is.</summary>
    private static InstallLayout? SharedLayout(DetectionHost h, ResolvedProgram p)
    {
        var segs = h.Segments(p.Executable);
        var root = h.RootOf(p.Executable)!;

        // npm (any prefix: /usr/local/lib, /opt/homebrew/lib, ~/.npm-global/lib, ~/.nvm/versions/node/<v>/lib,
        // %APPDATA%\npm, ~/.claude/local): the OUTERMOST package under node_modules. E.g.
        // <prefix>/bin/claude -> ../lib/node_modules/@anthropic-ai/claude-code/bin/claude.exe, a native ELF
        // (claude-code 2.x's postinstall hard-links the platform package's binary over the bin stub). Older
        // claude-code (<= 1.x / 2.0) is cli.js run by node: then the node runtime folder is added too.
        for (var i = 0; i < segs.Count - 1; i++)
        {
            if (!segs[i].Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
            var take = segs[i + 1].StartsWith('@') && i + 2 < segs.Count ? i + 3 : i + 2;
            return new InstallLayout("npm", [h.Combine(root, [.. segs.Take(take)])]);
        }

        // Homebrew: <prefix>/Cellar/<formula>/<version>/... (formula) or <prefix>/Caskroom/<cask>/<version>/...
        // (cask: `brew install --cask claude-code`), behind <prefix>/bin links; prefix /opt/homebrew (Apple silicon),
        // /usr/local (Intel), /home/linuxbrew/.linuxbrew (Linuxbrew). Only that one version folder.
        for (var i = 0; i < segs.Count - 2; i++)
        {
            if (segs[i] is not ("Cellar" or "Caskroom")) continue;
            return new InstallLayout("homebrew", [h.Combine(root, [.. segs.Take(i + 3)])]);
        }

        // WinGet portable packages: %LOCALAPPDATA%\Microsoft\WinGet\Packages\<Id>_<source>\ (user scope) or
        // %ProgramFiles%\WinGet\Packages\<Id>_<source>\ (machine scope), behind a symlink in ...\WinGet\Links\.
        // `winget install Anthropic.ClaudeCode` installs this way.
        if (h.Os == TargetOs.Windows)
        {
            for (var i = 0; i < segs.Count - 2; i++)
            {
                if (!segs[i].Equals("WinGet", StringComparison.OrdinalIgnoreCase) || !segs[i + 1].Equals("Packages", StringComparison.OrdinalIgnoreCase)) continue;
                return new InstallLayout("winget", [h.Combine(root, [.. segs.Take(i + 3)])]);
            }
        }
        return null;
    }

    /// <summary>Anything else (a distro package, a hand-copied binary): only the folder that holds the program.</summary>
    private static InstallLayout OtherLayout(DetectionHost h, ResolvedProgram p) =>
        new("other", h.Parent(p.Executable) is { } dir ? [dir] : []);

    // -------------------------------------------------------------- version

    private async Task<(string? Version, string? Output)> ProbeVersionAsync(DetectionHost h, string launcher, ResolvedProgram p, List<string> problems, CancellationToken ct)
    {
        CliProbeCommand command;
        if (p.Kind == ProgramKind.NodeScript)
        {
            if (p.NodeExecutable is null) return (null, null); // already a problem: no Node.js
            command = new CliProbeCommand(p.NodeExecutable, [p.Executable, .. VersionArguments], VersionEnvironment, VersionTimeout);
        }
        else if (p.Kind == ProgramKind.Native)
        {
            command = new CliProbeCommand(p.Executable, VersionArguments, VersionEnvironment, VersionTimeout);
        }
        else if (h.Os == TargetOs.Windows && (launcher.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || launcher.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            command = new CliProbeCommand("cmd.exe", ["/d", "/c", launcher, .. VersionArguments], VersionEnvironment, VersionTimeout);
        }
        else
        {
            command = new CliProbeCommand(launcher, VersionArguments, VersionEnvironment, VersionTimeout);
        }

        var result = await h.Runner.RunAsync(command, ct);
        var shown = $"'{Command} {string.Join(' ', VersionArguments)}'";
        if (result.StartError is not null)
        {
            problems.Add($"{shown} could not start: {result.StartError}");
            return (null, null);
        }
        if (result.TimedOut)
        {
            problems.Add($"{shown} did not answer within {VersionTimeout.TotalSeconds:0} s");
            return (null, null);
        }
        if (result.ExitCode != 0)
        {
            var why = FirstLine(result.Stderr) ?? FirstLine(result.Stdout);
            problems.Add($"{shown} failed with exit code {result.ExitCode}" + (why is null ? "" : $": {why}"));
            return (null, null);
        }
        if (CheckVersionOutput(result.Stdout) is { } notIt) problems.Add(notIt);
        var match = VersionNumber().Match(VersionSource(result.Stdout));
        if (!match.Success)
        {
            problems.Add($"{shown} printed no version number");
            return (null, result.Stdout);
        }
        return (match.Value, result.Stdout);
    }

    private static string? FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } l ? (l.Length > 200 ? l[..200] + "…" : l) : null;

    [GeneratedRegex(@"\d+\.\d+\.\d+(?:[-+.][0-9A-Za-z.-]+)?")]
    private static partial Regex VersionNumber();
}
