using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>
/// yawble-agent's Yawble Cloud sign-in file in a run's YAWBLE_AGENT_HOME (<see cref="AgentPresets.YawbleAgentCloudTokenFile"/>).
/// While it exists the CLI runs its loop in Yawble Cloud and turns every MCP server off, the bus included; a run's model
/// calls go through the gateway instead. The app never writes one, and removes one before each Yawble Agent run (an agent
/// may have signed in from inside an earlier run). The home is agent-writable, so the removal goes through
/// <see cref="Ops.HostWrites"/>: a link there is removed itself (what it points at stays), and nothing is deleted through a
/// linked folder.
/// </summary>
public static class YawbleAgentCloudToken
{
    /// <summary>Null when nothing is left at the file's path; otherwise the plain reason it is still there.</summary>
    public static string? Remove(RunLayout layout)
    {
        var file = AgentPresets.YawbleAgentCloudTokenFile(layout);
        try
        {
            if (!Ops.HostWrites.Exists(layout.Workspace, file)) return null;
            try
            {
                Ops.HostWrites.Delete(layout.Workspace, file);
            }
            catch (UnauthorizedAccessException) when (!Ops.PathLinks.IsLink(file) && File.Exists(file)
                                                      && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
                Ops.HostWrites.Delete(layout.Workspace, file);
            }
            return Ops.HostWrites.Exists(layout.Workspace, file) ? Reason(file, "it is still there after the delete") : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Reason(file, ex.Message);
        }
    }

    private static string Reason(string file, string why) =>
        $"a Yawble Cloud sign-in at '{file}' in the member's Yawble Agent folder could not be removed ({why}); with it the agent would run without its tools";
}
