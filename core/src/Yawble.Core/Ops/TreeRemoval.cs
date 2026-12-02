namespace Yawble.Core.Ops;

/// <summary>
/// Removes a folder tree without ever following a link. A clone, a member's working copy or a team's folder can hold a
/// symbolic link or junction (a repository can carry one, an agent can make one) pointing anywhere on the computer: the
/// removal must never list, change or delete anything behind it. So the tree is walked entry by entry, each entry looked
/// at with <see cref="PathLinks.IsLink(string)"/> before it is entered, and removed bottom-up:
/// <list type="bullet">
/// <item>a link anywhere in the tree (a file or folder symbolic link, a junction, one whose kind or reparse tag cannot be
/// read) is removed itself and never entered: on Windows a folder link with a non-recursive delete, as
/// <see cref="HostWrites"/> removes one;</item>
/// <item>a plain file has its ReadOnly attribute cleared (git's objects are read-only) and is deleted; a link's
/// attributes are never changed;</item>
/// <item>a link at the root asked for is neither entered nor removed: it is reported as left.</item>
/// </list>
/// Never <c>Directory.Delete(recursive: true)</c>, which on Windows unmounts a junction through the path behind it and
/// stops at a read-only file. What cannot be removed is reported and the rest goes on.
/// </summary>
public static class TreeRemoval
{
    /// <summary>Tests only: called with each folder whose entries are listed. It flows with the async context.</summary>
    internal static readonly AsyncLocal<Action<string>?> Listing = new();

    private static readonly EnumerationOptions Entries = new()
    {
        RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0, ReturnSpecialDirectories = false,
    };

    /// <summary>Removes <paramref name="folder"/> and everything in it; what could not be removed is added to <paramref name="left"/>.</summary>
    public static void Remove(string folder, List<string> left) => Remove(folder, keepFolder: false, left);

    /// <summary>Removes everything inside <paramref name="folder"/>, keeping the folder; what could not be removed is added to <paramref name="left"/>.</summary>
    public static void Empty(string folder, List<string> left) => Remove(folder, keepFolder: true, left);

    /// <summary>As <see cref="Remove(string, List{string})"/>, throwing an IOException naming what was left.</summary>
    public static void Delete(string folder)
    {
        var left = new List<string>();
        Remove(folder, left);
        if (left.Count > 0) throw new IOException(string.Join("; ", left));
    }

    private static void Remove(string folder, bool keepFolder, List<string> left)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (PathLinks.IsLink(root))
        {
            left.Add($"{root}: is a link, which is not followed: left as it is");
            return;
        }
        if (!Directory.Exists(root)) return;
        RemoveInside(root, left);
        if (keepFolder) return;
        try { Directory.Delete(root); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add($"{root}: {e.Message}"); }
    }

    /// <summary>Removes the entries of <paramref name="dir"/> (a plain folder, already checked), deepest first.</summary>
    private static void RemoveInside(string dir, List<string> left)
    {
        Listing.Value?.Invoke(dir);
        List<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(dir, "*", Entries).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            left.Add($"{dir}: {e.Message}");
            return;
        }
        foreach (var entry in entries)
        {
            try
            {
                if (PathLinks.IsLink(entry))
                {
                    RemoveLink(entry);
                    continue;
                }
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    RemoveInside(entry, left);
                    Directory.Delete(entry);
                }
                else
                {
                    if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
                    File.Delete(entry);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                left.Add($"{entry}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Removes a link itself, never what it points at. A folder link on Windows goes with a non-recursive delete
    /// (RemoveDirectory removes the link); a file link, and any link elsewhere, with File.Delete. A link whose attributes
    /// cannot be read is tried as a file first, then as a folder; neither follows it.
    /// </summary>
    private static void RemoveLink(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(path); }
            catch (Exception) when (OperatingSystem.IsWindows()) { Directory.Delete(path); }
            return;
        }
        if (OperatingSystem.IsWindows() && (attributes & FileAttributes.Directory) != 0) Directory.Delete(path);
        else File.Delete(path);
    }
}
