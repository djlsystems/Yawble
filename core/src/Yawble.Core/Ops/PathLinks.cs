using System.Runtime.InteropServices;

namespace Yawble.Core.Ops;

/// <summary>
/// Whether a path inside a folder passes through a link. A symbolic link or junction placed in a shared folder (agents
/// write the team's documents) could point anywhere, so a path confined to a folder by its text alone is not confined:
/// every component that exists, from just below the folder down to the leaf, must be a plain file or folder.
/// A reparse point is a link unless its reparse tag is one known to mean a plain file or folder (cloud files such as
/// OneDrive Files On-Demand, deduplicated files, compressed system files); a tag that cannot be read counts as a link.
/// </summary>
internal static partial class PathLinks
{
    /// <summary>
    /// The first component of <paramref name="relative"/> under <paramref name="root"/> (the root itself is not checked) that
    /// exists and is a link or junction, as a full path; null when there is none. Components that do not exist yet are fine.
    /// </summary>
    public static string? FirstLink(string root, string relative)
    {
        var at = root;
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            at = Path.Combine(at, part);
            if (IsLink(at)) return at;
        }
        return null;
    }

    /// <summary>
    /// Tests only: paths to count as links where the file system refuses to make one (an agent's sandbox refuses junctions and
    /// symbolic links). It flows with the async context, so it reaches only the test that sets it.
    /// </summary>
    internal static readonly AsyncLocal<Func<string, bool>?> SeenAsLink = new();

    /// <summary>
    /// Tests only: paths to see as reparse points with a given tag, where the file system cannot make one. A non-null
    /// return makes the path a reparse point with that tag; a throw makes it a reparse point whose tag cannot be read;
    /// null leaves the path to the real file system. It flows with the async context, so it reaches only the test that sets it.
    /// </summary>
    internal static readonly AsyncLocal<Func<string, uint?>?> SeenWithReparseTag = new();

    /// <summary>Whether the file or folder at <paramref name="path"/> is itself a link or junction (a dangling one too).</summary>
    public static bool IsLink(string path) => IsLink(path, path);

    /// <summary>
    /// As <see cref="IsLink(string)"/>, the file system asked with <paramref name="native"/> (the same name in a form the
    /// caller built, such as a <c>\\?\</c> path that keeps a trailing dot or space) and the test seams with <paramref name="path"/>.
    /// </summary>
    internal static bool IsLink(string path, string native)
    {
        if (SeenAsLink.Value?.Invoke(path) == true) return true;
        if (SeenTag(path) is { } seen) return seen;
        path = native;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Something is there that cannot be read. Windows: the folder's listing still says what it is, and when even
            // that fails it counts as a link. Elsewhere: a link only when it says it is one.
            if (!OperatingSystem.IsWindows()) return LinkTarget(path) is not null;
            return FindData(path) is not { } found
                || ((found.Attributes & FileAttributes.ReparsePoint) != 0 && CountsAsLink(found.Attributes, found.Tag));
        }
        return (attributes & FileAttributes.ReparsePoint) != 0 && CountsAsLink(attributes, ReparseTag(path));
    }

    /// <summary>
    /// Whether an entry a folder walk meets is a link or junction. Its attributes come free with the walk; only a reparse
    /// point costs an extra call, to read its reparse tag (from the folder's listing, never by opening it).
    /// </summary>
    public static bool IsLink(ref System.IO.Enumeration.FileSystemEntry entry)
    {
        var full = entry.ToFullPath();
        if (SeenAsLink.Value?.Invoke(full) == true) return true;
        if (SeenTag(full) is { } seen) return seen;
        return (entry.Attributes & FileAttributes.ReparsePoint) != 0 && CountsAsLink(entry.Attributes, ReparseTag(full));
    }

    /// <summary>
    /// A reparse point is a link unless its tag is known to mean a plain file or folder: a cloud file or folder (the
    /// IO_REPARSE_TAG_CLOUD family, OneDrive Files On-Demand among them), a deduplicated file (DEDUP) or a compressed
    /// system file (WOF). Every other tag is a link (symbolic links, junctions and mount points, and any tag not known
    /// here), and so is a tag that could not be read (null). Without the ReparsePoint attribute nothing is a link.
    /// </summary>
    internal static bool CountsAsLink(FileAttributes attributes, uint? reparseTag) =>
        (attributes & FileAttributes.ReparsePoint) != 0 && (reparseTag is not { } tag || !IsPlainTag(tag));

    private const uint CloudTagMask = 0xFFFF0FFF;
    private const uint CloudTag = 0x9000001A;
    private const uint DedupTag = 0x80000013;
    private const uint WofTag = 0x80000017;

    private static bool IsPlainTag(uint tag) => (tag & CloudTagMask) == CloudTag || tag == DedupTag || tag == WofTag;

    /// <summary>The test seam's answer for <paramref name="path"/>: whether it is a link, or null when the seam leaves it alone.</summary>
    private static bool? SeenTag(string path)
    {
        if (SeenWithReparseTag.Value is not { } seam) return null;
        uint? tag;
        try { tag = seam(path); }
        catch (Exception) { return true; }
        return tag is null ? null : CountsAsLink(FileAttributes.ReparsePoint, tag);
    }

    /// <summary>
    /// The reparse tag of a path the file system says is a reparse point, or null when it cannot be read. Outside Windows
    /// the ReparsePoint attribute means a symbolic link, so there is no tag to read and null makes it a link.
    /// </summary>
    private static uint? ReparseTag(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        return FindData(path) is { } found && (found.Attributes & FileAttributes.ReparsePoint) != 0 ? found.Tag : null;
    }

    /// <summary>
    /// The attributes and reparse tag of <paramref name="path"/> from its folder's listing (FindFirstFileW), which never
    /// opens the file: opening a cloud file would download it. Null when it cannot be read.
    /// </summary>
    private static unsafe (FileAttributes Attributes, uint Tag)? FindData(string path)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (full.Length == 0 || full.Contains('*') || full.Contains('?')) return null;
        if (full.Length >= 248 && !full.StartsWith(@"\\?\", StringComparison.Ordinal))
            full = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        Win32FindData data;
        var handle = FindFirstFileW(full, &data);
        if (handle == InvalidHandle) return null;
        FindClose(handle);
        return ((FileAttributes)data.FileAttributes, data.Reserved0);
    }

    private static readonly nint InvalidHandle = -1;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct Win32FindData
    {
        public uint FileAttributes;
        // Three FILETIMEs: pairs of 32-bit halves, 4-byte aligned (a ulong would pad the layout).
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint Reserved0;
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial nint FindFirstFileW(string fileName, Win32FindData* findData);

    [LibraryImport("kernel32.dll", EntryPoint = "FindClose")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);

    private static string? LinkTarget(string path)
    {
        try { return new FileInfo(path).LinkTarget; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
