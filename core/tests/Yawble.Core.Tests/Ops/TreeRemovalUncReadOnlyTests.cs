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
}
