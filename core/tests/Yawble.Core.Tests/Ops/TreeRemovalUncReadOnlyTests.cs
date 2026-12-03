using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// A read-only "ro." over a UNC root is removed by its own name. Over SMB the handle delete with
/// FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE is unsupported (87/50/1) and no attribute-free route exists, so a file
/// with one name has ReadOnly cleared on that name and is deleted by that name; with more names it is left. Fakes only (the
/// sandbox refuses UNC): every call is recorded in the form <see cref="TreeRemoval.FileOps.Real"/> would make it
/// (<see cref="WindowsDelete.Extended"/>). Bypass inputs, up front: \\server\share\x., \\?\UNC\server\share\x.,
/// \\.\UNC\server\share\x., a trailing space "ro ", "ro.." beside "ro.", "ro" refused beside "ro.", "ro." refused beside
/// "ro"; the local forms (C:\, \\?\C:\, \\.\C:\) are pinned unchanged.
/// </summary>
public sealed class TreeRemovalUncReadOnlyTests : IDisposable
{
    private const string Share = @"\\server\share\d";
    private const string Ext = @"\\?\UNC\server\share\d";
    private readonly List<string> _calls = [];

    public void Dispose() => TreeRemoval.Files.Value = null;

    private static void Windows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("the \\\\?\\UNC\\ form and the handle delete are Windows rules");
    }

    /// <summary>Fake calls: each records "{call} {the \\?\ form}"; <paramref name="dispose"/> decides the handle delete.</summary>
    private void Fake(Func<string, TreeRemoval.DisposeResult> dispose, Func<string, Exception?>? deleteRefusal = null) =>
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DisposeIgnoringReadOnly = p => { _calls.Add("dispose " + WindowsDelete.Extended(p)); return dispose(p); },
            SetAttributes = (p, a) => _calls.Add($"attributes {WindowsDelete.Extended(p)} {a}"),
            DeleteFile = p =>
            {
                _calls.Add("delete " + WindowsDelete.Extended(p));
                if (deleteRefusal?.Invoke(p) is { } e) throw e;
            },
        };

    private static List<string> RemoveListed(params string[] walked)
    {
        var left = new List<string>();
        foreach (var w in walked) TreeRemoval.RemoveListedFile(w, FileAttributes.ReadOnly | FileAttributes.Archive, left);
        return left;
    }

    // ---------------------------------------------------------------- the open and the flags

    [Theory]
    [InlineData(@"\\server\share\d\ro.", @"\\?\UNC\server\share\d\ro.")]
    [InlineData(@"\\?\UNC\server\share\d\ro.", @"\\?\UNC\server\share\d\ro.")]
    [InlineData(@"\\.\UNC\server\share\d\ro.", @"\\?\UNC\server\share\d\ro.")]
    [InlineData(@"\\.\unc\server\share\d\ro.", @"\\?\UNC\server\share\d\ro.")]
    [InlineData(@"\\server\share\d\ro ", @"\\?\UNC\server\share\d\ro ")]
    [InlineData(@"\\server\share\d\ro..", @"\\?\UNC\server\share\d\ro..")]
    [InlineData(@"\\server\share\d\x.", @"\\?\UNC\server\share\d\x.")]
    [InlineData(@"\\server\share\d\ro", @"\\?\UNC\server\share\d\ro")]
    public void HandleOpen_AUncName_IsOpenedByItsOwnName_WithTheDeleteFlags(string path, string expected)
    {
        Windows();
        var open = WindowsDelete.HandleOpen(path);
        Assert.Equal(expected, open.Path);
        Assert.Equal(0x00010000u | 0x0080u | 0x0100u, open.Access);   // DELETE | FILE_READ_ATTRIBUTES | FILE_WRITE_ATTRIBUTES
        Assert.Equal(0x1u | 0x2u | 0x4u, open.Share);                  // FILE_SHARE_READ | WRITE | DELETE
        Assert.Equal(3u, open.Creation);                               // OPEN_EXISTING
        Assert.Equal(0x00200000u | 0x02000000u, open.Flags);           // OPEN_REPARSE_POINT | BACKUP_SEMANTICS
    }

    [Theory]
    [InlineData(@"C:\a\ro.", @"\\?\C:\a\ro.")]
    [InlineData(@"\\?\C:\a\ro.", @"\\?\C:\a\ro.")]
    [InlineData(@"\\.\C:\a\ro.", @"\\.\C:\a\ro.")]
    [InlineData(@"\\.\pipe\x", @"\\.\pipe\x")]
    [InlineData(@"\\.\UNC\server\share\a\..\b", @"\\.\UNC\server\share\a\..\b")]
    public void HandleOpen_ALocalOrDevicePath_IsAsBefore(string path, string expected)
    {
        Windows();
        Assert.Equal(expected, WindowsDelete.HandleOpen(path).Path);
    }

    [Fact]
    public void DisposeFlags_AreDeletePosixIgnoreReadOnly()
    {
        Assert.Equal(0x1u | 0x2u | 0x10u, WindowsDelete.DisposeFlags);
    }

    [Theory]
    [InlineData(87, true)]
    [InlineData(50, true)]
    [InlineData(1, true)]
    [InlineData(5, false)]
    [InlineData(32, false)]
    [InlineData(2, false)]
    [InlineData(0, false)]
    public void Unsupported_OnlyTheNotSupportedErrors_LeadToTheFallback(int error, bool unsupported)
    {
        Assert.Equal(unsupported, WindowsDelete.Unsupported(error));
    }

    // ---------------------------------------------------------------- the fallback order over UNC

    [Fact]
    public void AUncReadOnlyFile_HandleDeleteUnsupported_OneName_ClearsOnThatNameThenDeletesIt()
    {
        Windows();
        Fake(_ => new(false, 1));
        var left = RemoveListed(Share + @"\ro.");
        Assert.Empty(left);
        Assert.Equal(
        [
            $@"dispose {Ext}\ro.",
            $@"attributes {Ext}\ro. Archive",
            $@"delete {Ext}\ro.",
        ], _calls);
    }

    [Fact]
    public void AUncReadOnlyFile_HandleDeleteWorks_NoAttributeCall()
    {
        Windows();
        Fake(_ => new(true, 0));
        Assert.Empty(RemoveListed(Share + @"\ro."));
        Assert.Equal([$@"dispose {Ext}\ro."], _calls);
    }

    [Fact]
    public void AUncReadOnlyFile_HandleDeleteUnsupported_TwoNames_IsLeftUntouched()
    {
        Windows();
        Fake(_ => new(false, 2));
        var left = RemoveListed(Share + @"\ro.");
        Assert.Equal([$@"dispose {Ext}\ro."], _calls);
        var only = Assert.Single(left);
        Assert.StartsWith(Share + @"\ro.: is read-only and has 2 names", only, StringComparison.Ordinal);
    }

    [Fact]
    public void AUncFileNotReadOnly_IsDeletedByItsOwnName()
    {
        Windows();
        Fake(_ => throw new InvalidOperationException("no handle delete for a plain file"));
        var left = new List<string>();
        TreeRemoval.RemoveListedFile(Share + @"\ro.", FileAttributes.Archive, left);
        Assert.Empty(left);
        Assert.Equal([$@"delete {Ext}\ro."], _calls);
    }

    // ---------------------------------------------------------------- a refusal stays with its own name

    [Fact]
    public void RoRefused_IsLeftWithItsError_RoDotStillGoes()
    {
        Windows();
        Fake(p => p.EndsWith(@"\ro", StringComparison.Ordinal) ? throw new IOException("cannot delete: in use (error 32)") : new(false, 1));
        var left = RemoveListed(Share + @"\ro", Share + @"\ro.");
        Assert.Equal([Share + @"\ro: cannot delete: in use (error 32)"], left);
        Assert.Equal(
        [
            $@"dispose {Ext}\ro",
            $@"dispose {Ext}\ro.",
            $@"attributes {Ext}\ro. Archive",
            $@"delete {Ext}\ro.",
        ], _calls);
    }

    [Theory]
    [InlineData("dispose")]
    [InlineData("delete")]
    public void RoDotRefused_IsLeft_RoIsNeverTouched(string where)
    {
        Windows();
        Fake(
            p => where == "dispose" ? throw new IOException("cannot delete: in use (error 32)") : new(false, 1),
            p => where == "delete" ? new UnauthorizedAccessException($"Access to the path '{WindowsDelete.Extended(p)}' is denied.") : null);
        var left = RemoveListed(Share + @"\ro.");
        var only = Assert.Single(left);
        Assert.StartsWith(Share + @"\ro.: ", only, StringComparison.Ordinal);
        Assert.All(_calls, c => Assert.EndsWith(@"\d\ro.", c.Replace(" Archive", ""), StringComparison.Ordinal));
        Assert.DoesNotContain(_calls, c => c.EndsWith(@"\ro", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- bypass names and root forms

    [Theory]
    [InlineData(@"\\server\share\d", "x.")]
    [InlineData(@"\\?\UNC\server\share\d", "x.")]
    [InlineData(@"\\.\UNC\server\share\d", "x.")]
    [InlineData(@"\\server\share\d", "ro ")]
    [InlineData(@"\\?\UNC\server\share\d", "ro ")]
    [InlineData(@"\\.\UNC\server\share\d", "ro ")]
    [InlineData(@"\\server\share\d", "ro..")]
    [InlineData(@"\\.\UNC\server\share\d", "ro..")]
    [InlineData(@"\\server\share\d", "ro.")]
    [InlineData(@"\\.\UNC\server\share\d", "ro.")]
    public void EachRootForm_EachBypassName_EveryCallIsItsOwnUncName(string root, string name)
    {
        Windows();
        // The walk lists N(root) and gives each entry back in its plain form (Plain), then calls with N(entry).
        var listed = WindowsDelete.Extended(root) + @"\" + name;
        var walked = WindowsDelete.Plain(listed);
        Assert.Equal($@"{Share}\{name}", walked);
        Fake(_ => new(false, 1));
        Assert.Empty(RemoveListed(walked));
        Assert.Equal(
        [
            $@"dispose {Ext}\{name}",
            $@"attributes {Ext}\{name} Archive",
            $@"delete {Ext}\{name}",
        ], _calls);
    }

    [Fact]
    public void RoDotDot_BesideRoDot_EachGoesByItsOwnName()
    {
        Windows();
        Fake(_ => new(false, 1));
        Assert.Empty(RemoveListed(Share + @"\ro..", Share + @"\ro."));
        Assert.Equal(
        [
            $@"dispose {Ext}\ro..",
            $@"attributes {Ext}\ro.. Archive",
            $@"delete {Ext}\ro..",
            $@"dispose {Ext}\ro.",
            $@"attributes {Ext}\ro. Archive",
            $@"delete {Ext}\ro.",
        ], _calls);
    }

    // ---------------------------------------------------------------- a read-only link over a UNC root (RemoveLink through FileOps)

    private const FileAttributes FileLink = FileAttributes.ReadOnly | FileAttributes.ReparsePoint | FileAttributes.Archive;
    private const FileAttributes FolderLink = FileAttributes.ReadOnly | FileAttributes.ReparsePoint | FileAttributes.Directory;

    /// <summary>
    /// Fake link calls: every RemoveLink call recorded as "{call} {the \\?\ form}"; <paramref name="get"/> gives the link's
    /// attributes (or throws), the others throw what the test says.
    /// </summary>
    private void FakeLink(
        Func<string, FileAttributes> get,
        Func<string, TreeRemoval.DisposeResult> dispose,
        Func<string, Exception?>? deleteRefusal = null,
        Func<string, Exception?>? rmdirRefusal = null) =>
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            GetAttributes = p => { _calls.Add("get " + WindowsDelete.Extended(p)); return get(p); },
            DisposeIgnoringReadOnly = p => { _calls.Add("dispose " + WindowsDelete.Extended(p)); return dispose(p); },
            SetAttributes = (p, a) => _calls.Add($"attributes {WindowsDelete.Extended(p)} {a}"),
            DeleteFile = p => _calls.Add("file-delete " + WindowsDelete.Extended(p)),
            DeleteLink = p =>
            {
                _calls.Add("delete " + WindowsDelete.Extended(p));
                if (deleteRefusal?.Invoke(p) is { } e) throw e;
            },
            DeleteDirectory = p =>
            {
                _calls.Add("rmdir " + WindowsDelete.Extended(p));
                if (rmdirRefusal?.Invoke(p) is { } e) throw e;
            },
        };

    /// <summary>A real read-only target under TestTemp (a file with bytes, or a folder holding one): the link's target.</summary>
    private sealed class Target : IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("tree-removal-unc-link-").FullName;
        public readonly string Path;
        public readonly string File;

        public Target(bool folder)
        {
            Path = System.IO.Path.Combine(_root, folder ? "target-dir" : "target.txt");
            File = folder ? System.IO.Path.Combine(Path, "inside.txt") : Path;
            if (folder) Directory.CreateDirectory(Path);
            System.IO.File.WriteAllText(File, "target bytes");
            System.IO.File.SetAttributes(File, FileAttributes.ReadOnly);
            if (folder) System.IO.File.SetAttributes(Path, FileAttributes.Directory | FileAttributes.ReadOnly);
        }

        public void AssertUntouched(IEnumerable<string> calls)
        {
            Assert.Equal("target bytes", System.IO.File.ReadAllText(File));
            Assert.Equal(FileAttributes.ReadOnly, System.IO.File.GetAttributes(File));
            if (File != Path) Assert.True((System.IO.File.GetAttributes(Path) & FileAttributes.ReadOnly) != 0, "the target folder kept ReadOnly");
            var name = System.IO.Path.GetFileName(Path);
            Assert.DoesNotContain(calls, c => c.Contains(_root, StringComparison.OrdinalIgnoreCase) || c.Contains(name, StringComparison.OrdinalIgnoreCase));
        }

        public void Dispose()
        {
            try
            {
                foreach (var e in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories))
                    System.IO.File.SetAttributes(e, System.IO.File.GetAttributes(e) & ~FileAttributes.ReadOnly);
                Directory.Delete(_root, recursive: true);
            }
            catch (Exception) { }
        }
    }

    [Theory]
    [InlineData(@"\\server\share\d", false, "ln")]
    [InlineData(@"\\server\share\d", true, "ln")]
    [InlineData(@"\\?\UNC\server\share\d", false, "ln")]
    [InlineData(@"\\?\UNC\server\share\d", true, "ln")]
    [InlineData(@"\\.\UNC\server\share\d", false, "ln")]
    [InlineData(@"\\.\UNC\server\share\d", true, "ln")]
    [InlineData(@"\\server\share\d", false, "ro.")]
    [InlineData(@"\\.\UNC\server\share\d", true, "ro.")]
    [InlineData(@"\\?\UNC\server\share\d", false, "ro ")]
    [InlineData(@"\\.\UNC\server\share\d", true, "ro..")]
    public void AUncReadOnlyLink_IsRemovedItself_ByItsOwnName_TheTargetNeverTouched(string root, bool folder, string name)
    {
        Windows();
        using var target = new Target(folder);
        var walked = WindowsDelete.Plain(WindowsDelete.Extended(root) + @"\" + name);
        Assert.Equal($@"{Share}\{name}", walked);
        FakeLink(_ => folder ? FolderLink : FileLink, _ => new(true, 0));
        var left = new List<string>();

        TreeRemoval.RemoveListedLink(walked, left);

        Assert.Empty(left);
        // Read on the link, then the handle delete (opened with OPEN_REPARSE_POINT: the link, never its target); no
        // attribute change, no plain delete of a read-only link.
        Assert.Equal([$@"get {Ext}\{name}", $@"dispose {Ext}\{name}"], _calls);
        target.AssertUntouched(_calls);
    }

    [Theory]
    [InlineData("ln", false, "unsupported")]
    [InlineData("ln", true, "unsupported")]
    [InlineData("ln", false, "refused")]
    [InlineData("ln", true, "refused")]
    [InlineData("ro.", false, "unsupported")]
    [InlineData("ro.", true, "refused")]
    [InlineData("ro ", false, "refused")]
    [InlineData("ro..", true, "unsupported")]
    public void AUncReadOnlyLink_Refused_IsLeftAndReported_TheNeighboursUntouched(string name, bool folder, string how)
    {
        Windows();
        using var target = new Target(folder);
        FakeLink(
            _ => folder ? FolderLink : FileLink,
            _ => how == "refused" ? throw new IOException("cannot delete: in use (error 32)") : new(false, 1));
        var left = new List<string>();

        TreeRemoval.RemoveListedLink($@"{Share}\{name}", left);

        var only = Assert.Single(left);
        Assert.Equal(
            how == "refused"
                ? $@"{Share}\{name}: cannot delete: in use (error 32)"
                : $@"{Share}\{name}: is a read-only link, and this file system cannot delete it without clearing its read-only attribute: left as it is",
            only);
        // Every call is the link's own \\?\UNC\ name, exactly: never "ro", "ro.", "ro " or "ro.." beside it, never retried by another name.
        Assert.Equal([$@"get {Ext}\{name}", $@"dispose {Ext}\{name}"], _calls);
        target.AssertUntouched(_calls);
    }

    [Theory]
    [InlineData(@"\\server\share\d")]
    [InlineData(@"\\?\UNC\server\share\d")]
    [InlineData(@"\\.\UNC\server\share\d")]
    public void AUncLink_NotReadOnly_PlainDeleteDenied_GoesByTheHandleDelete_ItsOwnName(string root)
    {
        Windows();
        var walked = WindowsDelete.Plain(WindowsDelete.Extended(root) + @"\ro.");
        FakeLink(
            _ => FileAttributes.ReparsePoint | FileAttributes.Directory,
            _ => new(true, 0),
            rmdirRefusal: _ => new UnauthorizedAccessException("denied"));
        var left = new List<string>();
        TreeRemoval.RemoveListedLink(walked, left);
        Assert.Empty(left);
        Assert.Equal([$@"get {Ext}\ro.", $@"rmdir {Ext}\ro.", $@"dispose {Ext}\ro."], _calls);
    }

    public static TheoryData<string, string[]> LocalLinkCalls => new()
    {
        // case: the calls RemoveLink makes for C:\a\ln (as before the seam: the same calls, in the \\?\C:\ form).
        { "read-only file link", [@"get \\?\C:\a\ln", @"dispose \\?\C:\a\ln"] },
        { "read-only folder link", [@"get \\?\C:\a\ln", @"dispose \\?\C:\a\ln"] },
        { "file link", [@"get \\?\C:\a\ln", @"delete \\?\C:\a\ln"] },
        { "folder link", [@"get \\?\C:\a\ln", @"rmdir \\?\C:\a\ln"] },
        { "file link, delete denied", [@"get \\?\C:\a\ln", @"delete \\?\C:\a\ln", @"dispose \\?\C:\a\ln"] },
        { "folder link, rmdir error 5", [@"get \\?\C:\a\ln", @"rmdir \\?\C:\a\ln", @"dispose \\?\C:\a\ln"] },
        { "attributes unreadable, a file", [@"get \\?\C:\a\ln", @"delete \\?\C:\a\ln"] },
        { "attributes unreadable, a folder", [@"get \\?\C:\a\ln", @"delete \\?\C:\a\ln", @"rmdir \\?\C:\a\ln"] },
    };

    [Theory]
    [MemberData(nameof(LocalLinkCalls))]
    public void ALocalLink_TheCallsAreAsBefore(string @case, string[] expected)
    {
        Windows();
        var readOnly = @case.StartsWith("read-only", StringComparison.Ordinal) ? FileAttributes.ReadOnly : 0;
        var folder = @case.Contains("folder", StringComparison.Ordinal) ? FileAttributes.Directory : 0;
        FakeLink(
            _ => @case.StartsWith("attributes unreadable", StringComparison.Ordinal)
                ? throw new IOException("cannot read")
                : FileAttributes.ReparsePoint | readOnly | folder,
            _ => new(true, 0),
            deleteRefusal: _ => @case switch
            {
                "file link, delete denied" => new UnauthorizedAccessException("denied"),
                "attributes unreadable, a folder" => new UnauthorizedAccessException("is a folder"),
                _ => null,
            },
            rmdirRefusal: _ => @case == "folder link, rmdir error 5" ? new IOException("denied", unchecked((int)0x80070005)) : null);
        var left = new List<string>();
        TreeRemoval.RemoveListedLink(@"C:\a\ln", left);
        Assert.Empty(left);
        Assert.Equal(expected, _calls);
    }

    [Fact]
    public void RealFileOps_LinkCalls_AreTheRealOnes()
    {
        var root = Directory.CreateTempSubdirectory("tree-removal-unc-real-").FullName;
        try
        {
            var file = Path.Combine(root, "f.txt");
            File.WriteAllText(file, "x");
            File.SetAttributes(file, FileAttributes.ReadOnly);
            Assert.Equal(File.GetAttributes(file), TreeRemoval.FileOps.Real.GetAttributes(file));
            var dir = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
            TreeRemoval.FileOps.Real.DeleteDirectory(dir);
            Assert.False(Directory.Exists(dir));
            File.SetAttributes(file, FileAttributes.Normal);
            TreeRemoval.FileOps.Real.DeleteLink(file);
            Assert.False(File.Exists(file));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
