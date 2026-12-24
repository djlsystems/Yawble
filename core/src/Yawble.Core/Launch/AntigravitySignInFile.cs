using System.Text.RegularExpressions;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>
/// Removes a leftover copy of the person's Google sign-in for Antigravity from a member's home
/// (<see cref="AgentPresets.AntigravityTokenFile"/>). Nothing writes one. It is removed from every member folder on disk when
/// the core starts (<see cref="RemoveAll"/>), before any run can start, and again from a member's home before each run of that
/// member, whatever its CLI; a run that would find it is not started.
/// <para>The member's home is agent-writable, so the removal goes through <see cref="Ops.HostWrites"/>: a link at the
/// token file is removed itself (what it points at stays), and nothing is deleted when .gemini or
/// .gemini\antigravity-cli is a link or junction. Nothing else in .gemini is touched.</para>
/// </summary>
public static partial class AntigravitySignInFile
{
    /// <summary>
    /// Removes the copy. Null when nothing is left at the token file's path (also when nothing was there, or when it is
    /// a folder, which holds no sign-in at that name); otherwise the plain reason it is still there.
    /// </summary>
    public static string? Remove(RunLayout layout) => Remove(layout.Workspace, AgentPresets.AntigravityTokenFile(layout), out _);

    /// <summary>
    /// Removes the copy from every home a run can have had under <paramref name="appRoot"/>:
    /// teams/&lt;team&gt;/members/&lt;member&gt;/home. Every sandboxed run has such a home, the Concierge's, the agent test's
    /// and a script's included. The folders on disk are walked, so a member or team that is no longer in the database is
    /// covered. A folder that is a link is not looked through. What cannot be removed is logged and does not stop the others;
    /// the launcher tries it again before that member's next run. Never throws for a file or folder it cannot handle.
    /// </summary>
    public static void RemoveAll(string appRoot, Action<string>? log = null)
    {
        var teams = Path.Combine(appRoot, "teams");
        var removed = 0;
        foreach (var team in Folders(teams, log))
        {
            var members = Path.Combine(team, "members");
            if (!Directory.Exists(members) || Skipped(members, log)) continue;
            foreach (var member in Folders(members, log))
            {
                try
                {
                    // Rooted at the teams folder: a link anywhere below it refuses the delete.
                    var file = Path.Combine([member, "home", .. AgentPresets.AntigravityTokenParts]);
                    if (Remove(teams, file, out var found) is { } left) log?.Invoke(left);
                    else if (found) removed++;
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    log?.Invoke($"'{member}' could not be looked through for Antigravity's copy of your Google sign-in ({e.Message})");
                }
            }
        }
        if (removed > 0) log?.Invoke($"removed Antigravity's leftover copy of your Google sign-in from {removed} member folder(s)");
    }

    /// <summary>The folders directly in <paramref name="parent"/> that are not links; none when it is missing or cannot be read (logged).</summary>
    private static List<string> Folders(string parent, Action<string>? log)
    {
        try
        {
            return Directory.Exists(parent) ? [.. Directory.GetDirectories(parent).Where(d => !Skipped(d, log))] : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"'{parent}' could not be looked through for Antigravity's copy of your Google sign-in ({e.Message})");
            return [];
        }
    }

    private static bool Skipped(string folder, Action<string>? log)
    {
        if (!Ops.PathLinks.IsLink(folder)) return false;
        log?.Invoke($"'{folder}' is a link, so it was not looked through for Antigravity's copy of your Google sign-in");
        return true;
    }

    /// <param name="root">The folder no agent can replace; a link below it refuses the removal.</param>
    /// <param name="found">Whether a copy was there.</param>
    private static string? Remove(string root, string file, out bool found)
    {
        found = false;
        try
        {
            foreach (var path in Unfinished(root, file).Prepend(file))
            {
                if (!Ops.HostWrites.Exists(root, path)) continue;
                found = true;
                try
                {
                    Ops.HostWrites.Delete(root, path);
                }
                catch (UnauthorizedAccessException) when (IsReadOnlyFile(path))
                {
                    // A read-only copy (the agent may have marked it so): it is still ours to remove.
                    File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                    Ops.HostWrites.Delete(root, path);
                }
                if (Ops.HostWrites.Exists(root, path)) return Reason(path, "it is still there after the delete");
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Reason(file, ex.Message);
        }
    }

    /// <summary>
    /// Unfinished copies beside <paramref name="file"/>: the temporary files of <see cref="Ops.HostWrites.WriteAllBytes"/>
    /// (the file's name, ".yawble-" and 12 hex digits) that were never renamed to it. They hold the sign-in too.
    /// </summary>
    private static List<string> Unfinished(string root, string file)
    {
        // Refuses a link on the way, so the folder listed is the member's own.
        Ops.HostWrites.Exists(root, file);
        var folder = Path.GetDirectoryName(file)!;
        if (!Directory.Exists(folder)) return [];
        var name = Path.GetFileName(file);
        return [.. Directory.GetFiles(folder, name + ".yawble-*").Where(f => UnfinishedSuffix().IsMatch(Path.GetFileName(f)[name.Length..]))];
    }

    [GeneratedRegex(@"\A\.yawble-[0-9a-f]{12}\z")]
    private static partial Regex UnfinishedSuffix();

    private static string Reason(string file, string why) =>
        $"Antigravity's copy of your Google sign-in at '{file}' could not be removed from the member's home ({why})";

    /// <summary>A plain file (not a link) marked read-only.</summary>
    private static bool IsReadOnlyFile(string file) =>
        !Ops.PathLinks.IsLink(file) && File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReadOnly) != 0;
}
