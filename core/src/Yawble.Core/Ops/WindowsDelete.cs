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
        var open = HandleOpen(path);
        using var handle = CreateFile(open.Path, open.Access, open.Share, 0, open.Creation, open.Flags, 0);
        if (handle.IsInvalid) throw Failure(path, Marshal.GetLastPInvokeError());
        uint flags = DisposeFlags;
        if (SetFileInformationByHandle(handle, FileDispositionInfoEx, ref flags, sizeof(uint))) return new(true, 0);
        var error = Marshal.GetLastPInvokeError();
        if (!Unsupported(error)) throw Failure(path, error);
        if (!GetFileInformationByHandle(handle, out var info)) throw Failure(path, Marshal.GetLastPInvokeError());
        return new(false, (int)info.NumberOfLinks);
    }

    /// <summary>The CreateFileW call <see cref="IgnoringReadOnly"/> makes, apart from the handle (tests pin it).</summary>
    internal readonly record struct OpenCall(string Path, uint Access, uint Share, uint Creation, uint Flags);

    /// <summary>
    /// The open of <see cref="IgnoringReadOnly"/>: the name in its <see cref="Extended"/> form (\\?\UNC\server\share\... for a
    /// UNC path, never normalised), DELETE | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES, FILE_SHARE_READ | WRITE | DELETE,
    /// OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT (the link itself, never its target) | FILE_FLAG_BACKUP_SEMANTICS (a
    /// folder or a folder link opens too). FILE_WRITE_ATTRIBUTES is required by IGNORE_READONLY_ATTRIBUTE (without it the
    /// call fails with error 5); holding it changes nothing: no attribute is ever set through this handle.
    /// </summary>
    internal static OpenCall HandleOpen(string path) =>
        new(Native(path), Delete | ReadAttributes | WriteAttributes, ShareAll, OpenExisting, OpenReparsePoint | BackupSemantics);

    /// <summary>FILE_DISPOSITION_INFO_EX flags set on the handle: DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE.</summary>
    internal const uint DisposeFlags = DispositionDelete | DispositionPosix | DispositionIgnoreReadOnly;

    /// <summary>
    /// The errors that mean "this file system (or redirector) does not take FileDispositionInfoEx or one of its flags":
    /// 87 (ERROR_INVALID_PARAMETER: FAT, old Windows, and the SMB redirector, which does not pass the class over SMB2/3),
    /// 50 (ERROR_NOT_SUPPORTED), 1 (ERROR_INVALID_FUNCTION). Only these lead to the link-count fallback; any other error
    /// (5, 32, ...) is a refusal and is thrown.
    /// </summary>
    internal static bool Unsupported(int error) => error is ErrorInvalidParameter or ErrorNotSupported or ErrorInvalidFunction;

    /// <summary>
    /// The path as Windows takes it beyond MAX_PATH and WITHOUT normalising it: \\?\C:\... or \\?\UNC\server\share\... A
    /// \\?\ path is passed to the file system as it is, so a name ending in a dot or a space ("ro.", "sp ", ".. ") stays that
    /// name; a plain path loses the dot or space (Win32 normalisation), and "ro." reaches "ro", ".. " the parent folder.
    /// A path already fully qualified, with backslashes only and no "." or ".." segment (what a folder walk joins), is
    /// prefixed as it is; any other path is made full first (it is the caller's own, normalised as before). A \\.\UNC\
    /// path is a device path Win32 still normalises, so "\\.\UNC\srv\sh\ro." would reach "ro": when its UNC part
    /// is a walked path it is given in the \\?\UNC\ form instead; any other \\.\ path (\\.\C:\..., \\.\pipe\...) is
    /// returned as it is, as before. Off Windows the path is returned unchanged.
    /// </summary>
    internal static string Extended(string path)
    {
        if (!OperatingSystem.IsWindows()) return path;
        if (path.StartsWith(@"\\.\UNC\", StringComparison.OrdinalIgnoreCase) && @"\\" + path[8..] is var unc && AsWalked(unc))
            return @"\\?\UNC\" + path[8..];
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
