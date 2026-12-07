using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// <see cref="TreeRemoval"/> never follows a link. Links are faked with <see cref="PathLinks.SeenAsLink"/> and
/// <see cref="PathLinks.SeenWithReparseTag"/> (the sandbox cannot make real ones): a folder link holding files stands for
/// what is behind a real one. Bypass inputs: a link right inside, nested deep, one whose reparse tag cannot be read, a
/// junction's and a symbolic link's tag, a cloud placeholder's tag (a plain folder: entered and removed), the root a link,
/// a read-only plain file, a hidden and system file. Everything under TestTemp.
/// </summary>
public sealed class TreeRemovalTests : IDisposable
{
    private const uint JunctionTag = 0xA0000003;
    private const uint SymlinkTag = 0xA000000C;
    private const uint CloudTag = 0x9000601A;

    private readonly string _root = Directory.CreateTempSubdirectory("tree-removal-").FullName; // under TestTemp.Root
    private readonly List<string> _listed = [];

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        PathLinks.SeenWithReparseTag.Value = null;
        TreeRemoval.Listing.Value = null;
        foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    private string Tree()
    {
        var t = Path.Combine(_root, "tree");
        Directory.CreateDirectory(Path.Combine(t, ".git", "objects", "ab"));
        var obj = Path.Combine(t, ".git", "objects", "ab", "cdef");
        File.WriteAllText(obj, "git object");
        File.SetAttributes(obj, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(t, "hidden.txt"), "h");
        File.SetAttributes(Path.Combine(t, "hidden.txt"), FileAttributes.Hidden | FileAttributes.System);
        return t;
    }

    private static string Behind(string link)
    {
        Directory.CreateDirectory(Path.Combine(link, "sub"));
        var keep = Path.Combine(link, "keep.txt");
        File.WriteAllText(keep, "behind");
        File.SetAttributes(keep, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(link, "sub", "free.txt"), "behind too");
        return keep;
    }

    private void Watch() => TreeRemoval.Listing.Value = d => _listed.Add(Path.GetFullPath(d));

    private void AssertNotEntered(string link) =>
        Assert.DoesNotContain(_listed, d => d.Equals(link, StringComparison.OrdinalIgnoreCase) || d.StartsWith(link + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));

    private static void AssertBehindIntact(string keep)
    {
        Assert.Equal("behind", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute behind the link was cleared");
        Assert.Equal("behind too", File.ReadAllText(Path.Combine(Path.GetDirectoryName(keep)!, "sub", "free.txt")));
    }

    [Fact]
    public void APlainTree_WithReadOnlyGitObjectsAndHiddenFiles_Goes()
    {
        var t = Tree();
        var left = new List<string>();
        TreeRemoval.Remove(t, left);
        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
    }

    [Fact]
    public void Empty_KeepsTheFolder()
    {
        var t = Tree();
        var left = new List<string>();
        TreeRemoval.Empty(t, left);
        Assert.Empty(left);
        Assert.True(Directory.Exists(t));
        Assert.Empty(Directory.EnumerateFileSystemEntries(t));
    }

    [Theory]
    [InlineData("seen")]
    [InlineData("junctionTag")]
    [InlineData("symlinkTag")]
    [InlineData("unreadableTag")]
    public void ALinkNestedDeep_IsNeverEntered_WhatIsBehindStays_TheRestGoes(string how)
    {
        var t = Tree();
        var link = Path.Combine(t, "a", "b", "c", "vendor");
        var keep = Behind(link);
        switch (how)
        {
            case "seen": PathLinks.SeenAsLink.Value = p => p.Equals(link, StringComparison.OrdinalIgnoreCase); break;
            default:
                PathLinks.SeenWithReparseTag.Value = p => !p.Equals(link, StringComparison.OrdinalIgnoreCase) ? null
                    : how == "junctionTag" ? JunctionTag : how == "symlinkTag" ? SymlinkTag : throw new IOException("tag unreadable");
                break;
        }
        Watch();
        var left = new List<string>();

        TreeRemoval.Remove(t, left);

        AssertBehindIntact(keep);
        AssertNotEntered(link);
        Assert.Contains(_listed, d => d.Equals(Path.Combine(t, "a", "b", "c"), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(left, l => l.Contains("vendor", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(t, ".git")));
        Assert.False(File.Exists(Path.Combine(t, "hidden.txt")));
        Assert.Throws<IOException>(() => TreeRemoval.Delete(t)); // the throwing form names what is left
    }

    [Fact]
    public void ACloudPlaceholderFolder_IsAPlainFolder_EnteredAndRemoved()
    {
        var t = Tree();
        var cloud = Path.Combine(t, "OneDrive");
        Directory.CreateDirectory(cloud);
        File.WriteAllText(Path.Combine(cloud, "doc.txt"), "d");
        PathLinks.SeenWithReparseTag.Value = p => p.Equals(cloud, StringComparison.OrdinalIgnoreCase) ? CloudTag : null;
        var left = new List<string>();
        TreeRemoval.Remove(t, left);
        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
    }

    [Fact]
    public void AnEmptyFolderLink_AndAFileLink_AreRemovedThemselves()
    {
        var t = Tree();
        var dirLink = Path.Combine(t, "a", "emptylink");
        Directory.CreateDirectory(dirLink);
        var fileLink = Path.Combine(t, "a", "tool.cmd");
        File.WriteAllText(fileLink, "x");
        PathLinks.SeenAsLink.Value = p => p.Equals(dirLink, StringComparison.OrdinalIgnoreCase) || p.Equals(fileLink, StringComparison.OrdinalIgnoreCase);
        Watch();
        var left = new List<string>();
        TreeRemoval.Remove(t, left);
        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
        AssertNotEntered(dirLink);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheRootALink_IsNeitherEnteredNorRemoved(bool keepFolder)
    {
        var t = Path.Combine(_root, "linkroot");
        var keep = Behind(t);
        PathLinks.SeenAsLink.Value = p => Path.TrimEndingDirectorySeparator(p).Equals(t, StringComparison.OrdinalIgnoreCase);
        Watch();
        var left = new List<string>();

        if (keepFolder) TreeRemoval.Empty(t, left); else TreeRemoval.Remove(t, left);

        AssertBehindIntact(keep);
        Assert.Empty(_listed);
        Assert.Contains(left, l => l.Contains("is a link", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- outside Windows: links by lstat, read-only folders

    /// <summary>
    /// Outside Windows a link is unlinked; a plain folder counted as a link (an empty folder put in its place, a stand-in)
    /// is refused by unlink, so it goes with the non-recursive rmdir. lstat gives a symbolic link ReparsePoint, with
    /// Directory too when it points at a folder: it is still unlinked, never rmdir'd or entered.
    /// </summary>
    [Theory]
    [InlineData(FileAttributes.Directory, true)]
    [InlineData(FileAttributes.Directory | FileAttributes.ReadOnly | FileAttributes.Hidden, true)]
    [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint, false)]
    [InlineData(FileAttributes.ReparsePoint, false)]
    [InlineData(FileAttributes.Normal, false)]
    [InlineData(FileAttributes.ReadOnly, false)]
    public void OffWindows_ALinkIsUnlinked_APlainFolderCountedAsOneGoesWithRmdir(FileAttributes attributes, bool asFolder) =>
        Assert.Equal(asFolder, TreeRemoval.PosixDeletesAsFolder(attributes));

    /// <summary>The owner's rwx are added to a folder lacking any of them, every other bit kept; a folder with them is left alone.</summary>
    [Theory]
    [InlineData("555", "755")]
    [InlineData("000", "700")]
    [InlineData("1555", "1755")]
    [InlineData("2575", "2775")]
    [InlineData("300", "700")]
    [InlineData("600", "700")]
    [InlineData("700", null)]
    [InlineData("755", null)]
    [InlineData("1777", null)]
    public void OffWindows_AFolderWithoutTheOwnersReadWriteSearch_IsGivenThem(string mode, string? opened)
    {
        static UnixFileMode Octal(string s) => (UnixFileMode)Convert.ToInt32(s, 8);
        Assert.Equal(opened is null ? null : Octal(opened), TreeRemoval.OpenedFolderMode(Octal(mode)));
    }

    /// <summary>
    /// A fake POSIX: unlink refuses a name in a folder without the owner's write bit, as the kernel does. Read-only folders
    /// (one nested in another, and the root itself) are opened before their entries go, so every file goes; a link's
    /// folder is never opened (nor listed) and what is behind it stays; no file's mode or attribute is changed.
    /// </summary>
    [Fact]
    public void OffWindows_ReadOnlyFolders_AreOpenedFirst_TheirEntriesGo_ALinksFolderIsNeverOpened()
    {
        var t = Tree();
        var ro = Path.Combine(t, "a", "ro-dir");
        var inner = Path.Combine(ro, "deeper-ro");
        Directory.CreateDirectory(inner);
        File.WriteAllText(Path.Combine(ro, "inner.txt"), "i");
        File.WriteAllText(Path.Combine(inner, "deep.txt"), "d");
        var link = Path.Combine(t, "vendor");
        var keep = Behind(link);
        PathLinks.SeenAsLink.Value = p => p.Equals(link, StringComparison.OrdinalIgnoreCase);
        Watch();
        var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { t, ro, inner, link };
        var opened = new List<(string Path, UnixFileMode Mode)>();
        var refused = new List<string>();
        var setAttributes = new List<string>();
        const UnixFileMode readOnlyFolder = (UnixFileMode)0b101_101_101; // 0555
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = false,
            DeleteFile = p =>
            {
                if (locked.Contains(Path.GetDirectoryName(p)!))
                {
                    refused.Add(p);
                    throw new UnauthorizedAccessException($"Access to the path '{p}' is denied.");
                }
                File.SetAttributes(p, FileAttributes.Normal); // unlink ignores the file's own mode (test machinery)
                File.Delete(p);
            },
            SetAttributes = (p, _) => setAttributes.Add(p),
            DisposeIgnoringReadOnly = p => throw new InvalidOperationException("the Windows handle delete outside Windows: " + p),
            GetFolderMode = p => locked.Contains(p) ? readOnlyFolder : (UnixFileMode)0b111_101_101,
            SetFolderMode = (p, m) => { opened.Add((p, m)); locked.Remove(p); },
        };
        try
        {
            var left = new List<string>();
            TreeRemoval.Remove(t, left);

            Assert.Empty(refused);
            Assert.Empty(setAttributes);
            Assert.False(File.Exists(Path.Combine(ro, "inner.txt")), "a file in a read-only folder was left");
            Assert.False(File.Exists(Path.Combine(inner, "deep.txt")), "a file in a nested read-only folder was left");
            Assert.False(Directory.Exists(ro));
            Assert.Equal(new[] { t, ro, inner }.Order(StringComparer.OrdinalIgnoreCase), opened.Select(o => o.Path).Order(StringComparer.OrdinalIgnoreCase));
            Assert.All(opened, o => Assert.Equal((UnixFileMode)0b111_101_101, o.Mode)); // 0755: only the owner's write added
            Assert.DoesNotContain(opened, o => o.Path.StartsWith(link, StringComparison.OrdinalIgnoreCase));
            AssertNotEntered(link);
            AssertBehindIntact(keep);
            Assert.Contains(left, l => l.Contains("vendor", StringComparison.Ordinal));
        }
        finally { TreeRemoval.Files.Value = null; }
    }

    /// <summary>A folder whose mode cannot be changed (another owner): its files are reported as left, the walk goes on, nothing throws.</summary>
    [Fact]
    public void OffWindows_AFolderThatCannotBeOpened_ItsFilesAreReported_TheRestGoes()
    {
        var t = Tree();
        var ro = Path.Combine(t, "theirs");
        Directory.CreateDirectory(ro);
        File.WriteAllText(Path.Combine(ro, "f.txt"), "f");
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = false,
            DeleteFile = p =>
            {
                if (Path.GetDirectoryName(p)!.Equals(ro, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException($"Access to the path '{p}' is denied.");
                File.SetAttributes(p, FileAttributes.Normal);
                File.Delete(p);
            },
            SetAttributes = (_, _) => Assert.Fail("a file's mode was changed"),
            DisposeIgnoringReadOnly = p => throw new InvalidOperationException(p),
            GetFolderMode = p => p.Equals(ro, StringComparison.OrdinalIgnoreCase) ? (UnixFileMode)0b101_101_101 : (UnixFileMode)0b111_101_101,
            SetFolderMode = (p, _) => throw new UnauthorizedAccessException($"Access to the path '{p}' is denied."),
        };
        try
        {
            var left = new List<string>();
            TreeRemoval.Remove(t, left);

            Assert.Contains(left, l => l.Contains(Path.Combine(ro, "f.txt"), StringComparison.OrdinalIgnoreCase));
            Assert.False(Directory.Exists(Path.Combine(t, ".git")));
            Assert.False(File.Exists(Path.Combine(t, "hidden.txt")));
            Assert.True(Directory.Exists(t));
        }
        finally { TreeRemoval.Files.Value = null; }
    }

    [Fact]
    public void AMissingFolder_IsNothingToDo()
    {
        var left = new List<string>();
        TreeRemoval.Remove(Path.Combine(_root, "nothing"), left);
        Assert.Empty(left);
    }
}
