namespace Yawble.Core.Ops;

/// <summary>
/// Removes a folder tree without ever following a link. A clone, a member's working copy or a team's folder can hold a
/// symbolic link or junction (a repository can carry one, an agent can make one) pointing anywhere on the computer: the
/// removal must never list, change or delete anything behind it. So the tree is walked entry by entry, each entry looked
/// at with <see cref="PathLinks.IsLink(string)"/> before it is entered, and removed bottom-up:
/// <list type="bullet">
/// <item>a link anywhere in the tree (a file or folder symbolic link, a junction, one whose kind or reparse tag cannot be
/// read) is removed itself and never entered: on Windows a folder link with a non-recursive delete, as
/// <see cref="HostWrites"/> removes one, and a read-only link through the handle delete that opens the link itself;</item>
/// <item>a plain file is deleted without changing its attributes or mode (a hard link shares them with a file outside the
/// tree): on Windows a read-only one (git's objects) through a handle that ignores ReadOnly; a link's attributes are never
/// changed either;</item>
/// <item>outside Windows a plain folder of the tree without its owner's read, write and search bits is given them before
/// its entries are listed (removing a name needs write on the folder holding it); a folder has no second name, so this
/// changes nothing outside the tree;</item>
/// <item>a link at the root asked for is neither entered nor removed: it is reported as left;</item>
/// <item>on Windows every call of the walk is made with the \\?\ form of the path it listed, never normalised: a name
/// ending in a dot or a space is removed by its own name, never its neighbour without the dot or the folder above.</item>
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
        // A \\?\ folder (TeamDocuments gives "notes." so) is walked by its plain form, never normalised (see N).
        var root = Path.TrimEndingDirectorySeparator(WindowsDelete.Given(folder));
        if (PathLinks.IsLink(root, N(root)))
        {
            left.Add($"{root}: is a link, which is not followed: left as it is");
            return;
        }
        if (!Directory.Exists(N(root))) return;
        RemoveInside(root, left);
        if (keepFolder) return;
        try { Directory.Delete(N(root)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Refuse(left, root, e); }
    }

    /// <summary>What an <see cref="Attempt"/> left: the same lines <see cref="Remove(string, List{string})"/> reports, and why.</summary>
    public sealed record Attempted(IReadOnlyList<string> Left, bool AccessDenied, bool InUse)
    {
        public bool Complete => Left.Count == 0;
    }

    private sealed class Tally { public bool Denied, InUse; }

    private static readonly AsyncLocal<Tally?> Tallied = new();

    /// <summary>
    /// Removes one entry (a folder with everything in it, or a file or link by its own name) as the other calls do, and tells
    /// which kind of refusal left something: the file system said access denied, or said it is in use (any other I/O error).
    /// Never throws for what it cannot remove.
    /// </summary>
    public static Attempted Attempt(string path, bool isDirectory)
    {
        var left = new List<string>();
        var tally = new Tally();
        Tallied.Value = tally;
        try
        {
            if (isDirectory) Remove(path, left);
            else
            {
                var full = WindowsDelete.Given(path);
                try
                {
                    if (PathLinks.IsLink(full, N(full))) RemoveLink(full, left);
                    else RemoveFile(full, File.GetAttributes(N(full)), left);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Refuse(left, full, e); }
            }
        }
        finally { Tallied.Value = null; }
        return new Attempted(left, tally.Denied, tally.InUse);
    }

    /// <summary>Reports an entry the file system refused, and counts the kind of refusal for <see cref="Attempt"/>.</summary>
    private static void Refuse(List<string> left, string entry, Exception e)
    {
        left.Add($"{entry}: {e.Message}");
        if (Tallied.Value is { } tally)
        {
            if (e is UnauthorizedAccessException) tally.Denied = true;
            else tally.InUse = true;
        }
    }

    /// <summary>
    /// The form every file system call of the walk is made with: on Windows the walked path with \\?\ (\\?\UNC\ for a UNC
    /// path) put in front and nothing normalised, so a name ending in a dot or a space ("ro.", "sp ", ".. ") is that name
    /// and never its neighbour without the dot ("ro") or the folder above. Messages, <see cref="Listing"/>, the link seams
    /// and <see cref="Files"/> get the walked (plain) path; <see cref="FileOps.Real"/> makes this form itself.
    /// </summary>
    private static string N(string path) => WindowsDelete.Extended(path);

    /// <summary>Removes the entries of <paramref name="dir"/> (a plain folder, already checked), deepest first.</summary>
    private static void RemoveInside(string dir, List<string> left)
    {
        Listing.Value?.Invoke(dir);
        var ops = Files.Value ?? FileOps.Real;
        if (!ops.Windows) OpenFolder(ops, dir);
        List<string> entries;
        try { entries = Directory.EnumerateFileSystemEntries(N(dir), "*", Entries).Select(Walked).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Refuse(left, dir, e);
            return;
        }
        foreach (var entry in entries)
        {
            try
            {
                if (PathLinks.IsLink(entry, N(entry)))
                {
                    RemoveLink(entry, left);
                    continue;
                }
                var attributes = File.GetAttributes(N(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    RemoveInside(entry, left);
                    Directory.Delete(N(entry));
                }
                else
                {
                    RemoveListedFile(entry, attributes, left);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Refuse(left, entry, e);
            }
        }

        // The listing was made with the \\?\ form: its entries are given back in the walked form (the prefix taken off).
        string Walked(string entry) => OperatingSystem.IsWindows() ? WindowsDelete.Plain(entry) : entry;
    }

    /// <summary>
    /// Deletes one file by name, as the tree removal deletes each file: a link itself (never followed; a read-only one
    /// through the handle delete), a read-only file without ever changing its attributes (see <see cref="RemoveFile"/>).
    /// Throws an IOException naming what was left.
    /// </summary>
    public static void DeleteFile(string path)
    {
        var full = WindowsDelete.Given(path);
        var left = new List<string>();
        if (PathLinks.IsLink(full, N(full))) RemoveLink(full, left);
        else RemoveFile(full, File.GetAttributes(N(full)), left);
        if (left.Count > 0) throw new IOException(string.Join("; ", left));
    }

    /// <summary>
    /// One plain file of the walk, removed as <see cref="RemoveFile"/> removes it; a refusal of its own calls is reported in
    /// <paramref name="left"/> as "{entry}: {message}" (what the walk reports for any entry) and the walk goes on with the
    /// next name, so a refused "ro" never stops "ro." and is never retried by another name. Tests call it with fake
    /// <see cref="Files"/> for a UNC name the sandbox cannot reach.
    /// </summary>
    internal static void RemoveListedFile(string entry, FileAttributes attributes, List<string> left)
    {
        try { RemoveFile(entry, attributes, left); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Refuse(left, entry, e); }
    }

    /// <summary>
    /// One link of the walk, removed as <see cref="RemoveLink"/> removes it (the link itself, never its target); a refusal is
    /// reported in <paramref name="left"/> as "{entry}: {message}", as the walk reports it. Tests call it with fake
    /// <see cref="Files"/> for a UNC link the sandbox cannot reach.
    /// </summary>
    internal static void RemoveListedLink(string entry, List<string> left)
    {
        try { RemoveLink(entry, left); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Refuse(left, entry, e); }
    }

    /// <summary>
    /// Removes a plain file's name. Attributes and modes belong to the FILE, shared by every name it has: a hard link inside
    /// the tree is a plain file here, and clearing its ReadOnly (POSIX: adding u+w) would change the file outside too. So:
    /// <list type="bullet">
    /// <item>outside Windows the file's mode is never changed: unlink needs write on the folder (see <see cref="OpenFolder"/>), not the file;</item>
    /// <item>a file that is not read-only: File.Delete;</item>
    /// <item>a read-only file on Windows: deleted through a handle with FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE,
    /// its attribute never touched, whatever its link count (checking the count first is a race);</item>
    /// <item>only where that is unsupported (FAT, old Windows, and a share reached over SMB: the redirector does not take
    /// FileDispositionInfoEx, and no other handle route deletes a read-only file there): with one name its
    /// ReadOnly is cleared on that one name and it is deleted by that name (both calls with its \\?\ or \\?\UNC\ form);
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

        // The link calls of RemoveLink (the handle delete above is shared). A fake that leaves one out gets the real call,
        // so a fake made for files (its DeleteFile recorder) sees no link call, as before.

        /// <summary>A link's attributes, read on the link itself.</summary>
        public Func<string, FileAttributes> GetAttributes { get; init; } = p => File.GetAttributes(N(p));

        /// <summary>A file link's delete (and the first try for a link whose attributes cannot be read).</summary>
        public Action<string> DeleteLink { get; init; } = p => File.Delete(N(p));

        /// <summary>A folder link's non-recursive delete (RemoveDirectory removes the link, never what is behind it).</summary>
        public Action<string> DeleteDirectory { get; init; } = p => Directory.Delete(N(p));

        /// <summary>Outside Windows, a plain folder's mode (null on Windows, where a folder's ReadOnly never keeps its entries).</summary>
        public Func<string, UnixFileMode?> GetFolderMode { get; init; } = RealFolderMode;

        /// <summary>Outside Windows, sets a plain folder's mode (nothing on Windows).</summary>
        public Action<string, UnixFileMode> SetFolderMode { get; init; } = RealSetFolderMode;

        /// <summary>The real calls, each made with the \\?\ form of the walked path (see <see cref="N"/>).</summary>
        public static readonly FileOps Real = new()
        {
            Windows = OperatingSystem.IsWindows(),
            DeleteFile = p => File.Delete(N(p)),
            SetAttributes = (p, a) => File.SetAttributes(N(p), a),
            DisposeIgnoringReadOnly = p => WindowsDelete.IgnoringReadOnly(N(p)),
            GetAttributes = p => File.GetAttributes(N(p)),
            DeleteLink = p => File.Delete(N(p)),
            DeleteDirectory = p => Directory.Delete(N(p)),
        };
    }

    /// <summary>Tests only: the file calls in this async context.</summary>
    internal static readonly AsyncLocal<FileOps?> Files = new();

    /// <summary>
    /// Removes a link itself, never what it points at, and never changes its attributes. A folder link on Windows goes
    /// with a non-recursive delete (RemoveDirectory removes the link); a file link, and any link elsewhere, with
    /// File.Delete. On Windows a read-only link (a file symbolic link, a junction or folder link), and one that refuses the
    /// plain delete with access denied, goes through the handle delete (<see cref="FileOps.DisposeIgnoringReadOnly"/>:
    /// opened with FILE_FLAG_OPEN_REPARSE_POINT, so the link and never its target); where the file system cannot do that
    /// (87/50/1) the link is left as it is and reported. A link whose attributes cannot be read is tried as a file first,
    /// then as a folder; neither follows it.
    /// </summary>
    private static void RemoveLink(string path, List<string> left)
    {
        // Every call on the link goes through FileOps' link members with the walked path (Real makes the \\?\ or \\?\UNC\
        // form): tests fake a read-only link over a UNC root the sandbox cannot reach. The platform is the OS, as before.
        var ops = Files.Value ?? FileOps.Real;
        FileAttributes attributes;
        try { attributes = ops.GetAttributes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try { ops.DeleteLink(path); }
            catch (Exception) when (OperatingSystem.IsWindows()) { ops.DeleteDirectory(path); }
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            if (PosixDeletesAsFolder(attributes)) ops.DeleteDirectory(path);
            else ops.DeleteLink(path);
            return;
        }
        if ((attributes & FileAttributes.ReadOnly) == 0)
        {
            try
            {
                if ((attributes & FileAttributes.Directory) != 0) ops.DeleteDirectory(path);
                else ops.DeleteLink(path);
                return;
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException e) when ((e.HResult & 0xFFFF) == 5) { }
        }
        if (ops.DisposeIgnoringReadOnly(path).Deleted) return;
        left.Add($"{path}: is a read-only link, and this file system cannot delete it without clearing its read-only attribute: left as it is");
    }

    /// <summary>
    /// Outside Windows, whether an entry counted as a link goes with the non-recursive folder delete (rmdir) rather than
    /// unlink. Its attributes are read on the entry itself (lstat): a symbolic link carries ReparsePoint, whether it points at
    /// a folder, a file or nothing, and is unlinked, never followed. A plain folder (no ReparsePoint; one put in the link's
    /// place after it was looked at, or a folder a caller counts as a link) is refused by unlink, so it goes with rmdir,
    /// which removes only an empty folder and follows nothing; one that holds entries stays and is reported.
    /// </summary>
    internal static bool PosixDeletesAsFolder(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    /// <summary>The owner's read, write and search bits: what listing a folder and removing its entries need outside Windows.</summary>
    private const UnixFileMode OwnerOpen = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// The mode a plain folder of the walk is given outside Windows so its entries can be listed and removed: its own mode
    /// with the owner's read, write and search bits added; null when it has them already (nothing is changed). A folder
    /// made read-only (git, a tool, <c>File.SetAttributes(ReadOnly)</c>, which drops every write bit) otherwise keeps
    /// every entry: unlink and rmdir need write and search on the folder that holds the name, never on the file.
    /// </summary>
    internal static UnixFileMode? OpenedFolderMode(UnixFileMode mode) => (mode & OwnerOpen) == OwnerOpen ? null : mode | OwnerOpen;

    /// <summary>
    /// Outside Windows, gives a plain folder of the walk (already checked not to be a link) the owner's read, write and
    /// search bits when it lacks them. Only a folder's mode is changed: a folder has one name (no hard links), so nothing
    /// outside the tree shares it; a file's mode is never changed. A refusal (another owner) is left to the listing and
    /// the deletes, which report what stays.
    /// </summary>
    private static void OpenFolder(FileOps ops, string dir)
    {
        try
        {
            if (ops.GetFolderMode(dir) is { } mode && OpenedFolderMode(mode) is { } opened) ops.SetFolderMode(dir, opened);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static UnixFileMode? RealFolderMode(string path)
    {
        if (OperatingSystem.IsWindows()) return null;
        return File.GetUnixFileMode(N(path));
    }

    private static void RealSetFolderMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsWindows()) return;
        File.SetUnixFileMode(N(path), mode);
    }
}
