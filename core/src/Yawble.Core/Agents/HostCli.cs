namespace Yawble.Core.Agents;

/// <summary>Small helpers over <see cref="ICliDetector"/> for the host-side users of a CLI (the Grok keeper, the
/// Settings host panes): they run the person's own CLI, unsandboxed, as they always did.</summary>
public static class HostCli
{
    /// <summary>The detected CLI's real program, or null when it is not installed. Detects that CLI
    /// only, at each call (no cache): the other CLIs are not probed.</summary>
    public static string? Path(ICliDetector clis, string cliId)
    {
        var one = Task.Run(() => clis.DetectOneAsync(cliId, CancellationToken.None)).GetAwaiter().GetResult();
        return one is { Found: true, ExecutablePath: { } p } ? p : null;
    }

    /// <summary>Why the installed CLI is not the build this agent runs (<see cref="DetectedCli.WrongAgent"/>), or null when it
    /// is, or when none is installed. Detects that CLI only, at each call.</summary>
    public static string? WrongAgent(ICliDetector clis, string cliId) =>
        Task.Run(() => clis.DetectOneAsync(cliId, CancellationToken.None)).GetAwaiter().GetResult()?.WrongAgent;
}
