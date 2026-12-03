namespace Yawble.Core.Ops;

/// <summary>A host write, read or delete under an agent-writable folder that is not done, and why.</summary>
public sealed class HostWriteRefusedException(string message) : IOException(message);

/// <summary>
/// The core's own file work inside a folder an agent can write (a member's home, clone or temp folder, a team's
/// documents). The core runs as the person, outside every sandbox, so a link an agent leaves there must never decide
/// where the core writes: a symbolic link or junction could point at any of the person's own files.
/// <list type="bullet">
/// <item>Every folder on the path below the root must be a plain folder; a link or junction there refuses the call
///   (<see cref="HostWriteRefusedException"/>). The root itself is the caller's: a folder no agent can replace.</item>
/// <item>A file is written to a new temp file beside the target (made only if no such name exists, so nothing is
///   opened through a link), then renamed over the target. The file that is there stays whole until the rename, and a
///   failed write leaves it as it is. A rename replaces a name, so a hard link to another file is not written through.</item>
/// <item>A link at the target itself is never followed: a write replaces the link, a delete removes the link, a read
///   refuses it.</item>
/// </list>
/// The checks and the rename are separate calls, so a process that swaps a folder for a link between them is not
/// stopped; the folders are checked again just before the rename to keep that moment short.
/// </summary>
internal static class HostWrites
{
    private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static StringComparison PathComparison =>
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// Makes <paramref name="dir"/> and its missing parents below <paramref name="root"/> (owner-only on Unix), one
    /// folder at a time, refusing when one of them is a link.
    /// </summary>
    public static void CreateDirectory(string root, string dir)
    {
        var at = Full(root);
        foreach (var part in Parts(root, dir))
        {
            at = Path.Combine(at, part);
            if (PathLinks.IsLink(at, N(at))) throw Link(at);
            if (Directory.Exists(N(at))) continue;
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(N(at));
            else Directory.CreateDirectory(at, OwnerOnlyFolder);
        }
    }

    /// <summary>
    /// The full path of <paramref name="path"/>: a \\?\ path (Windows) is taken as it is, never normalised, and given in its
    /// plain form (so "notes." stays "notes.", never "notes"); any other path is made full as before.
    /// </summary>
    private static string Full(string path) => WindowsDelete.Given(path);

    /// <summary>
    /// The form a file system call is made with: on Windows a path with a name ending in a dot or a space goes as \\?\ (which
    /// keeps that name; a plain path would lose the dot or space and reach its neighbour); every other path as it is.
    /// </summary>
    private static string N(string path) =>
        OperatingSystem.IsWindows() && path.Split('\\').Any(s => s.Length > 0 && (s[^1] is '.' or ' ')) ? WindowsDelete.Extended(path) : path;

    public static void WriteAllText(string root, string file, string text) =>
        WriteAllBytes(root, file, new System.Text.UTF8Encoding(false).GetBytes(text));

    /// <summary>Writes <paramref name="file"/> (owner-only on Unix), making its folder: temp file, then rename.</summary>
    public static void WriteAllBytes(string root, string file, byte[] bytes)
    {
        var target = Full(file);
        var dir = Path.GetDirectoryName(target) ?? throw new HostWriteRefusedException($"'{file}' has no folder");
        CreateDirectory(root, dir);
        var isLink = PathLinks.IsLink(target, N(target));
        if (!isLink && Directory.Exists(N(target))) throw new HostWriteRefusedException($"'{target}' is a folder, so no file is written there");
        var temp = target + ".yawble-" + Guid.NewGuid().ToString("N")[..12];
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnlyFile;
            using (var stream = new FileStream(N(temp), options))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            BeforeRename.Value?.Invoke(target);
            // A second look with the temp file in place: a folder swapped for a link since the first one refuses the write.
            if (FirstLinkedFolder(root, dir) is { } linked) throw Link(linked);
            if (PathLinks.IsLink(target, N(target))) RemoveLink(target);
            File.Move(N(temp), N(target), overwrite: true);
        }
        catch
        {
            try { File.Delete(N(temp)); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Copies <paramref name="source"/> (a file of the person's own) to <paramref name="file"/>, as <see cref="WriteAllBytes"/> writes.</summary>
    public static void Copy(string root, string source, string file) => WriteAllBytes(root, file, File.ReadAllBytes(source));

    /// <summary>
    /// The bytes of <paramref name="file"/>; null when nothing is there. Refused when a folder on the path or the file
    /// itself is a link, when it is not a file, and when it is larger than <paramref name="maxBytes"/>.
    /// </summary>
    public static byte[]? Read(string root, string file, long maxBytes)
    {
        var target = Full(file);
        var dir = Path.GetDirectoryName(target) ?? throw new HostWriteRefusedException($"'{file}' has no folder");
        if (FirstLinkedFolder(root, dir) is { } linked) throw Link(linked);
        if (PathLinks.IsLink(target, N(target))) throw Link(target);
        if (Directory.Exists(N(target))) throw new HostWriteRefusedException($"'{target}' is a folder, not a file");
        if (!File.Exists(N(target))) return null;
        using var stream = new FileStream(N(target), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        // The name is looked at again once the file is open: the file read is the one that was checked.
        if (PathLinks.IsLink(target, N(target))) throw Link(target);
        if (stream.Length > maxBytes) throw new HostWriteRefusedException($"'{target}' is larger than {maxBytes} bytes");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>
    /// Whether something is at <paramref name="file"/>: a file, or a link (a dangling one too). Refused when a folder
    /// on the path is a link.
    /// </summary>
    public static bool Exists(string root, string file)
    {
        var target = Full(file);
        if (FirstLinkedFolder(root, Path.GetDirectoryName(target)!) is { } linked) throw Link(linked);
        return PathLinks.IsLink(target, N(target)) || File.Exists(N(target));
    }

    /// <summary>
    /// Deletes the file at <paramref name="file"/>; a link there is removed itself, and what it points at stays.
    /// Refused when a folder on the path is a link.
    /// </summary>
    public static void Delete(string root, string file)
    {
        var target = Full(file);
        if (FirstLinkedFolder(root, Path.GetDirectoryName(target)!) is { } linked) throw Link(linked);
        if (PathLinks.IsLink(target, N(target))) RemoveLink(target);
        else File.Delete(N(target));
    }

    /// <summary>Tests only: runs after the temp file is written and before the rename, with the target's path.</summary>
    internal static readonly AsyncLocal<Action<string>?> BeforeRename = new();

    private static HostWriteRefusedException Link(string path) =>
        new($"'{path}' is a link, which is not followed: nothing is written, read or deleted through it");

    /// <summary>The first folder from just below <paramref name="root"/> down to <paramref name="dir"/> that is a link; null when none is.</summary>
    private static string? FirstLinkedFolder(string root, string dir)
    {
        var at = Full(root);
        foreach (var part in Parts(root, dir))
        {
            at = Path.Combine(at, part);
            if (PathLinks.IsLink(at, N(at))) return at;
        }
        return null;
    }

    /// <summary>The folder names from <paramref name="root"/> down to <paramref name="path"/>; refused when the path is not inside the root.</summary>
    private static string[] Parts(string root, string path)
    {
        var top = Path.TrimEndingDirectorySeparator(Full(root));
        var full = Path.TrimEndingDirectorySeparator(Full(path));
        if (string.Equals(top, full, PathComparison)) return [];
        if (!full.StartsWith(top + Path.DirectorySeparatorChar, PathComparison))
            throw new HostWriteRefusedException($"'{path}' is not inside '{root}'");
        return full[(top.Length + 1)..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Removes a link itself. Windows deletes a folder link (a junction, a folder's symbolic link) as a folder.</summary>
    private static void RemoveLink(string path)
    {
        if (OperatingSystem.IsWindows() && (File.GetAttributes(N(path)) & FileAttributes.Directory) != 0) Directory.Delete(N(path));
        else File.Delete(N(path));
    }
}
