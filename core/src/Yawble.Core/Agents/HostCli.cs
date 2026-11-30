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
}
