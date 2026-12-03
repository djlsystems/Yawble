using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Yawble.Core.Ops;

/// <summary>
/// Deletes a read-only file on Windows without changing its attributes: the attribute belongs to the file, shared with
/// every hard link to it, so clearing it to delete one name would clear it for a file outside the tree too.
/// </summary>
internal static partial class WindowsDelete
{
    private const uint Delete = 0x00010000, ReadAttributes = 0x0080, WriteAttributes = 0x0100;
    private const uint ShareAll = 0x1 | 0x2 | 0x4; // FILE_SHARE_READ | WRITE | DELETE
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const int FileDispositionInfoEx = 21;
    private const uint DispositionDelete = 0x1, DispositionPosix = 0x2, DispositionIgnoreReadOnly = 0x10;
    private const int ErrorInvalidFunction = 1, ErrorAccessDenied = 5, ErrorNotSupported = 50, ErrorInvalidParameter = 87;

    /// <summary>
    /// Opens the name itself (a link too: a read-only file symbolic link or junction goes this way, the link and never its target) with DELETE (and FILE_WRITE_ATTRIBUTES) access and sets FileDispositionInfoEx with DELETE |
    /// POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE. Where the file system does not support that, the file's link count is
    /// read on the same handle and returned with Deleted false; nothing is changed. Any other failure throws.
    /// </summary>
    public static TreeRemoval.DisposeResult IgnoringReadOnly(string path)
    {
        // FILE_WRITE_ATTRIBUTES is required by IGNORE_READONLY_ATTRIBUTE (without it the call fails with error 5); holding
        // it changes nothing: no attribute is ever set through this handle.
        using var handle = CreateFile(Native(path), Delete | ReadAttributes | WriteAttributes, ShareAll, 0, OpenExisting, OpenReparsePoint | BackupSemantics, 0);
        if (handle.IsInvalid) throw Failure(path, Marshal.GetLastPInvokeError());
        uint flags = DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, ref flags, sizeof(uint))) return new(true, 0);
        var error = Marshal.GetLastPInvokeError();
        if (error is not (ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidFunction)) throw Failure(path, error);
        if (!GetFileInformationByHandle(handle, out var info)) throw Failure(path, Marshal.GetLastPInvokeError());
        return new(false, (int)info.NumberOfLinks);
    }

    /// <summary>
    /// The path as Windows takes it beyond MAX_PATH and WITHOUT normalising it: \\?\C:\... or \\?\UNC\server\share\... A
    /// \\?\ path is passed to the file system as it is, so a name ending in a dot or a space ("ro.", "sp ", ".. ") stays that
    /// name; a plain path loses the dot or space (Win32 normalisation), and "ro." reaches "ro", ".. " the parent folder.
    /// A path already fully qualified, with backslashes only and no "." or ".." segment (what a folder walk joins), is
    /// prefixed as it is; any other path is made full first (it is the caller's own, normalised as before). Off Windows the
    /// path is returned unchanged.
    /// </summary>
    internal static string Extended(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)) return path;
        var full = AsWalked(path) ? path : Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>The plain form of an <see cref="Extended"/> path: \\?\UNC\server\... to \\server\..., \\?\C:\... to C:\...</summary>
    internal static string Plain(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    /// <summary>
    /// The full path a caller gives, in the walked (plain) form: a \\?\ path whose plain form <see cref="Extended"/> gives
    /// back unchanged (no "." or ".." name) is taken as it is, never normalised, so "notes." stays "notes."; any other path
    /// is made full as before.
    /// </summary>
    internal static string Given(string path)
    {
        if (OperatingSystem.IsWindows() && path.StartsWith(@"\\?\", StringComparison.Ordinal) && Plain(path) is var plain && AsWalked(plain))
            return plain;
        return Path.GetFullPath(path);
    }

    private static bool AsWalked(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Contains('/')) return false;
        var start = path.StartsWith(@"\\", StringComparison.Ordinal) ? 2 : 0;
        foreach (var segment in path[start..].Split('\\'))
            if (segment is "." or "..") return false;
        return true;
    }

    private static string Native(string path) => Extended(path);

    private static Exception Failure(string path, int error)
    {
        var message = $"cannot delete: {Marshal.GetPInvokeErrorMessage(error)} (error {error})";
        return error == ErrorAccessDenied ? new UnauthorizedAccessException(message) : new IOException(message);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        // FILETIMEs: two DWORDs each, 4-byte aligned.
        public uint CreationTimeLow, CreationTimeHigh;
        public uint LastAccessTimeLow, LastAccessTimeHigh;
        public uint LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh, FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh, FileIndexLow;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string fileName, uint access, uint share, nint securityAttributes, uint creation, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref uint info, uint size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);
}
