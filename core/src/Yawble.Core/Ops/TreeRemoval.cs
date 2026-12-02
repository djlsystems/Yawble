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
/// <item>a plain file is deleted without changing its attributes or mode (a hard link shares them with a file outside the
/// tree): on Windows a read-only one (git's objects) through a handle that ignores ReadOnly; a link's attributes are never
/// changed either;</item>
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
                    RemoveFile(entry, attributes, left);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                left.Add($"{entry}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Deletes one file by name, as the tree removal deletes each file: a link itself (never followed), a read-only file
    /// without ever changing its attributes (see <see cref="RemoveFile"/>). Throws an IOException naming what was left.
    /// </summary>
    public static void DeleteFile(string path)
    {
        var full = Path.GetFullPath(path);
        if (PathLinks.IsLink(full))
        {
            RemoveLink(full);
            return;
        }
        var left = new List<string>();
        RemoveFile(full, File.GetAttributes(full), left);
        if (left.Count > 0) throw new IOException(string.Join("; ", left));
    }

    /// <summary>
    /// Removes a plain file's name. Attributes and modes belong to the FILE, shared by every name it has: a hard link inside
    /// the tree is a plain file here, and clearing its ReadOnly (POSIX: adding u+w) would change the file outside too. So:
    /// <list type="bullet">
    /// <item>outside Windows nothing is ever changed: unlink needs write on the folder, not the file;</item>
    /// <item>a file that is not read-only: File.Delete;</item>
    /// <item>a read-only file on Windows: deleted through a handle with FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE,
    /// its attribute never touched, whatever its link count (checking the count first is a race);</item>
    /// <item>only where that is unsupported (FAT, old Windows): with one name its ReadOnly is cleared and it is deleted;
    /// with more it is left as it is and reported, and the folder holding it stays.</item>
    /// </list>
    /// </summary>
    private static void RemoveFile(string path, FileAttributes attributes, List<string> left)
    {
        var ops = Files.Value ?? FileOps.Real;
        if (!ops.Windows || (attributes & FileAttributes.ReadOnly) == 0)
        {
            ops.DeleteFile(path);
            return;
        }
        var result = ops.DisposeIgnoringReadOnly(path);
        if (result.Deleted) return;
        if (result.LinkCount == 1)
        {
            ops.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            ops.DeleteFile(path);
            return;
        }
        left.Add($"{path}: is read-only and has {result.LinkCount} names (hard links), and this file system cannot delete it without clearing the read-only attribute every name shares: left as it is");
    }

    /// <summary>What <see cref="FileOps.DisposeIgnoringReadOnly"/> did: deleted, or unsupported and the file's link count read on the same handle.</summary>
    internal readonly record struct DisposeResult(bool Deleted, int LinkCount);

    /// <summary>The file calls a removal makes; tests swap them (a fake POSIX, the unsupported fallback, a link count) through <see cref="Files"/>.</summary>
    internal sealed class FileOps
    {
        public required bool Windows { get; init; }
        public required Action<string> DeleteFile { get; init; }
        public required Action<string, FileAttributes> SetAttributes { get; init; }
        public required Func<string, DisposeResult> DisposeIgnoringReadOnly { get; init; }

        public static readonly FileOps Real = new()
        {
            Windows = OperatingSystem.IsWindows(),
            DeleteFile = File.Delete,
            SetAttributes = File.SetAttributes,
            DisposeIgnoringReadOnly = WindowsDelete.IgnoringReadOnly,
        };
    }

    /// <summary>Tests only: the file calls in this async context.</summary>
    internal static readonly AsyncLocal<FileOps?> Files = new();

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
