namespace Yawble.Core.Agents;

/// <summary>
/// One agent CLI as found on the host, right now. The user installs and updates their CLIs themselves; the app
/// runs the CLI from where it is installed, granting only <see cref="ReadOnlyFolders"/> read-only, and keeps
/// <see cref="ConfigFolders"/> blocked (HOME/cwd/writable stay the app's own team/member folders).
/// Contract shared with the launcher work: members may be added, never renamed or removed.
/// </summary>
public sealed record DetectedCli(
    string CliId,                           // "claude" | "grok"
    bool Found,
    string? LauncherPath,                   // what PATH (or a known location) gave us
    string? ExecutablePath,                 // real program after resolving shims/symlinks/.cmd wrappers
    string? Version,                        // what the CLI itself reports (--version), null if it failed
    string InstallKind,                     // "native" | "npm" | "homebrew" | "winget" | "other"
    IReadOnlyList<string> ReadOnlyFolders,  // EXACT folders (or single program files) the program needs to run. Nothing else from home.
    IReadOnlyList<string> ConfigFolders,    // the CLI's config/credential folders - reported so the launcher keeps them BLOCKED
    IReadOnlyList<string> Problems,         // plain-language things wrong
    string InstallHelp)                     // plain-language install instructions + official URL, shown when not found
{
    /// <summary>
    /// The CLI's own sign-in on the host: the exact files the sandbox is granted and whether the person is
    /// signed in, from presence only. Null for a CLI with no sign-in catalog entry.
    /// </summary>
    public CliSignIn? SignIn { get; init; }

    /// <summary>The Node.js that a JavaScript CLI was detected with, after links; null for a native program and when there is none.</summary>
    public string? NodeExecutable { get; init; }

    /// <summary>
    /// Which build of the CLI is installed when one command has two that the app runs as different agents (Grok:
    /// <see cref="GrokDetector.Legacy"/> for 1.0.x, <see cref="GrokDetector.Unified"/> for 2.x); null otherwise.
    /// </summary>
    public string? Variant { get; init; }

    /// <summary>
    /// Why this agent cannot run the CLI installed here (the other Grok agent is the one for it), in plain words; null
    /// when it can. A run of this agent stops with it before it starts; the Agents tile shows it.
    /// </summary>
    public string? WrongAgent { get; init; }

    /// <summary>
    /// This agent cannot run on this operating system, whether its CLI is installed or not (Grok (unified) on Windows).
    /// The reason is <see cref="WrongAgent"/> when the CLI is found and <see cref="InstallHelp"/> when it is not.
    /// </summary>
    public bool NotOnThisSystem { get; init; }

    /// <summary>Why the agent cannot run on this system; null when <see cref="NotOnThisSystem"/> is false.</summary>
    internal string? NotOnThisSystemReason => NotOnThisSystem ? WrongAgent ?? InstallHelp : null;
}

/// <summary>Finds every supported agent CLI on the host. Real time: no cache.</summary>
public interface ICliDetector
{
    Task<IReadOnlyList<DetectedCli>> DetectAllAsync(CancellationToken ct);

    /// <summary>One CLI only, fresh (a launch or a command-line description needs just its own). Null when it is not supported.</summary>
    async Task<DetectedCli?> DetectOneAsync(string cliId, CancellationToken ct) =>
        (await DetectAllAsync(ct)).FirstOrDefault(c => string.Equals(c.CliId, cliId, StringComparison.OrdinalIgnoreCase));
}
