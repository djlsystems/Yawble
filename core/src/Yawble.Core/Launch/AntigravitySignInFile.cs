using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>
/// The copy of the person's Google sign-in the launcher writes for an Antigravity run
/// (<see cref="AgentPresets.AntigravityTokenFile"/>, in the member's own home). It never outlives the run: the launcher
/// removes it when every Antigravity run ends, and before any other CLI's run of a member starts (a crash or an app
/// closed mid-run leaves it), so a member whose agent changed never finds it.
/// <para>The member's home is agent-writable, so the removal goes through <see cref="Ops.HostWrites"/>: a link at the
/// token file is removed itself (what it points at stays), and nothing is deleted when .gemini or
/// .gemini\antigravity-cli is a link or junction. Nothing else in .gemini is touched.</para>
/// </summary>
public static class AntigravitySignInFile
{
    /// <summary>
    /// Removes the copy. Null when nothing is left at the token file's path (also when nothing was there, or when it is
    /// a folder, which holds no sign-in at that name); otherwise the plain reason it is still there.
    /// </summary>
    public static string? Remove(RunLayout layout)
    {
        var file = AgentPresets.AntigravityTokenFile(layout);
        try
        {
            if (!Ops.HostWrites.Exists(layout.Workspace, file)) return null;
            try
            {
                Ops.HostWrites.Delete(layout.Workspace, file);
            }
            catch (UnauthorizedAccessException) when (IsReadOnlyFile(file))
            {
                // A read-only copy (the agent may have marked it so): it is still ours to remove.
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
        $"Antigravity's copy of your Google sign-in at '{file}' could not be removed from the member's home ({why})";

    /// <summary>A plain file (not a link) marked read-only.</summary>
    private static bool IsReadOnlyFile(string file) =>
        !Ops.PathLinks.IsLink(file) && File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0;
}
