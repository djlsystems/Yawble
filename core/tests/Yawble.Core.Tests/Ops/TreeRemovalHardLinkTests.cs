using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// Removal never changes a file's attributes or mode, because a hard link inside the tree shares them with a
/// file outside it. Real hard links are refused in the sandbox (error 5), so <see cref="TreeRemoval.Files"/> is faked with
/// a model of shared attributes: a name registered as a hard link to a file outside passes any SetAttributes on to that
/// real outside file, as the shared inode would, and its link count is counted from the names. Modes:
/// <list type="bullet">
/// <item>"windows": the handle delete that ignores ReadOnly is supported;</item>
/// <item>"fallback": it is unsupported (FAT, old Windows): one name -> clear and delete; more -> left and reported;</item>
/// <item>"posix": not Windows: no attribute or mode call at all, every file still removed.</item>
/// </list>
/// Bypass inputs: a hard link 5 folders deep to a read-only file outside, for Remove, Empty, Delete, TeamDocuments.Delete
/// of the folder and of the file itself; two hard links to the same outside file in one tree; a read-only file whose only
/// name is inside; a not-read-only file (plain delete); a PathLinks.SeenAsLink fake link (removed itself, never entered).
/// Real-Windows checks of the handle delete run where the OS is Windows. Everything is under TestTemp.
/// </summary>
public sealed class TreeRemovalHardLinkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tree-removal-hardlink-").FullName; // under TestTemp.Root
    private readonly Dictionary<string, string> _hardLinks = new(StringComparer.OrdinalIgnoreCase); // name inside -> file outside
    private readonly List<string> _setAttributes = [];
    private readonly List<string> _disposed = [];
    private readonly List<string> _deleted = [];
    private readonly List<string> _listed = [];

    public void Dispose()
    {
        TreeRemoval.Files.Value = null;
        TreeRemoval.Listing.Value = null;
        PathLinks.SeenAsLink.Value = null;
        foreach (var f in Directory.EnumerateFiles(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    // ---------------------------------------------------------------- the fake

    /// <summary>What unlink does to a name: removes it, whatever the file's attributes, touching nothing else (test machinery, not the seam).</summary>
    private static void Unlink(string path)
    {
        File.SetAttributes(path, FileAttributes.Normal);
        File.Delete(path);
    }

    private int LinkCount(string path)
    {
        var outside = _hardLinks.GetValueOrDefault(path);
        if (outside is null) return 1;
        return 1 + _hardLinks.Count(kv => Same(kv.Value, outside) && File.Exists(kv.Key));
    }

    private void Fake(string mode) => TreeRemoval.Files.Value = new TreeRemoval.FileOps
    {
        Windows = mode != "posix",
        DeleteFile = p =>
        {
            _deleted.Add(p);
            // As Windows' DeleteFile: a read-only name is refused (POSIX unlink is not).
            if (mode != "posix" && File.GetAttributes(p).HasFlag(FileAttributes.ReadOnly)) throw new UnauthorizedAccessException($"Access to the path '{p}' is denied.");
            Unlink(p);
        },
        SetAttributes = (p, a) =>
        {
            _setAttributes.Add(p);
            if (mode == "posix") Assert.Fail("an attribute or mode was changed outside Windows: " + p);
            File.SetAttributes(p, a);
            if (_hardLinks.TryGetValue(p, out var outside)) File.SetAttributes(outside, a); // the attribute is the shared file's
        },
        DisposeIgnoringReadOnly = p =>
        {
            _disposed.Add(p);
            if (mode == "posix") Assert.Fail("the Windows handle delete was used outside Windows: " + p);
            if (mode == "fallback") return new TreeRemoval.DisposeResult(false, LinkCount(p));
            Unlink(p);
            return new TreeRemoval.DisposeResult(true, 0);
        },
    };

    // ---------------------------------------------------------------- helpers

    private static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static void ReadOnlyFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetAttributes(path, FileAttributes.ReadOnly);
    }

    /// <summary>A read-only file outside every tree: what a hard link reaches.</summary>
    private string Outside(string name = "keep.txt")
    {
        var keep = Path.Combine(_root, "outside", name);
        ReadOnlyFile(keep, "outside bytes");
        return keep;
    }

    /// <summary>A clone-like tree in <paramref name="t"/>: a read-only git object (one name), a plain source file.</summary>
    private static void Tree(string t)
    {
        ReadOnlyFile(Path.Combine(t, ".git", "objects", "ab", "cdef"), "git object");
        Directory.CreateDirectory(Path.Combine(t, "src"));
        File.WriteAllText(Path.Combine(t, "src", "main.cs"), "code");
    }

    /// <summary>A name inside the tree that is a (faked) hard link to <paramref name="outside"/>: same bytes, same ReadOnly.</summary>
    private string HardLink(string name, string outside)
    {
        ReadOnlyFile(name, File.ReadAllText(outside));
        _hardLinks[name] = outside;
        return name;
    }

    private static void AssertOutsideIntact(string keep)
    {
        Assert.True(File.Exists(keep), "the file outside was deleted: " + keep);
        Assert.Equal("outside bytes", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute (mode) of the file outside was changed: " + keep);
    }

    private static string FiveDeep(string t) => Path.Combine(t, "a", "b", "c", "d", "e", "hard.txt");

    /// <summary>Runs one of the removals; Delete and TeamDocuments.Delete throw, their message is what is left.</summary>
    private static List<string> Run(string how, string t, Func<string, string>? docsDelete = null)
    {
        var left = new List<string>();
        switch (how)
        {
            case "remove": TreeRemoval.Remove(t, left); break;
            case "empty": TreeRemoval.Empty(t, left); break;
            case "delete":
                try { TreeRemoval.Delete(t); } catch (IOException e) { left.Add(e.Message); }
                break;
            default:
                try { docsDelete!(t); } catch (IOException e) { left.Add(e.Message); }
                break;
        }
        return left;
    }

    public static TheoryData<string, string> HowAndMode()
    {
        var data = new TheoryData<string, string>();
        foreach (var how in new[] { "remove", "empty", "delete", "docs" })
            foreach (var mode in new[] { "windows", "fallback", "posix" })
                data.Add(how, mode);
        return data;
    }

    /// <summary>The tree to remove: a plain folder under _root, or for "docs" a folder in a team's documents.</summary>
    private (string Tree, Func<string, string>? DocsDelete, IDisposable? Db) Place(string how)
    {
        if (how != "docs") return (Path.Combine(_root, "clone"), null, null);
        var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        var t = Path.Combine(docs.Root("Alpha"), "specs");
        return (t, p => { docs.Delete("Alpha", Path.GetRelativePath(docs.Root("Alpha"), p)); return p; }, db);
    }

    // ---------------------------------------------------------------- 1. a hard link 5 deep to a read-only file outside

    [Theory]
    [MemberData(nameof(HowAndMode))]
    public void AHardLinkFiveDeep_ToAReadOnlyFileOutside_TheFileOutsideKeepsItsAttributeAndBytes(string how, string mode)
    {
        var (t, docsDelete, db) = Place(how);
        using var _ = db;
        Tree(t);
        var keep = Outside();
        var link = HardLink(FiveDeep(t), keep);
        Fake(mode);

        var left = Run(how, t, docsDelete);

        AssertOutsideIntact(keep);
        Assert.DoesNotContain(_setAttributes, p => Same(p, link));
        Assert.False(File.Exists(Path.Combine(t, ".git", "objects", "ab", "cdef")), "a read-only file with one name was not removed");
        Assert.False(File.Exists(Path.Combine(t, "src", "main.cs")));
        if (mode == "fallback")
        {
            // Two names: left as it is, reported, and the folders holding it stay.
            Assert.True(File.Exists(link), "the hard link's name was removed through its shared attribute");
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReadOnly));
            Assert.Contains(left, l => l.Contains(link, StringComparison.OrdinalIgnoreCase) && l.Contains("hard links", StringComparison.Ordinal));
            Assert.True(Directory.Exists(Path.GetDirectoryName(link)));
            Assert.True(Same(Assert.Single(_setAttributes), Path.Combine(t, ".git", "objects", "ab", "cdef"))); // only the one-name object
        }
        else
        {
            Assert.False(File.Exists(link), "the name inside the tree was not removed");
            Assert.Empty(left);
            Assert.Empty(_setAttributes);
            if (how == "empty") Assert.Empty(Directory.EnumerateFileSystemEntries(t));
            else Assert.False(Directory.Exists(t));
        }
        if (mode == "posix") Assert.Empty(_disposed);
        else Assert.Contains(_disposed, p => Same(p, link));
    }

    /// <summary>TeamDocuments.Delete of the hard-linked file itself (not its folder).</summary>
    [Theory]
    [InlineData("windows")]
    [InlineData("fallback")]
    [InlineData("posix")]
    public void TeamDocumentsDelete_OfAHardLinkedFileItself_TheFileOutsideKeepsItsAttribute(string mode)
    {
        using var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        var keep = Outside();
        var link = HardLink(Path.Combine(docs.Root("Alpha"), "specs", "hard.txt"), keep);
        Fake(mode);

        if (mode == "fallback")
        {
            var e = Assert.Throws<IOException>(() => docs.Delete("Alpha", "specs/hard.txt"));
            Assert.Contains("hard links", e.Message, StringComparison.Ordinal);
            Assert.True(File.Exists(link));
        }
        else
        {
            docs.Delete("Alpha", "specs/hard.txt");
            Assert.False(File.Exists(link));
        }
        AssertOutsideIntact(keep);
        Assert.Empty(_setAttributes);
    }

    // ---------------------------------------------------------------- 2. two hard links to one outside file

    [Theory]
    [InlineData("windows")]
    [InlineData("fallback")]
    [InlineData("posix")]
    public void TwoHardLinksToTheSameOutsideFile_InOneTree_NeitherChangesIt(string mode)
    {
        var t = Path.Combine(_root, "clone");
        Tree(t);
        var keep = Outside();
        var top = HardLink(Path.Combine(t, "first.txt"), keep);
        var deep = HardLink(FiveDeep(t), keep);
        Fake(mode);

        var left = Run("remove", t);

        AssertOutsideIntact(keep);
        Assert.DoesNotContain(_setAttributes, p => Same(p, top) || Same(p, deep));
        if (mode == "fallback")
        {
            Assert.True(File.Exists(top) && File.Exists(deep));
            Assert.Contains(left, l => l.Contains(top, StringComparison.OrdinalIgnoreCase) && l.Contains("3 names", StringComparison.Ordinal));
            Assert.Contains(left, l => l.Contains(deep, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            Assert.Empty(left);
            Assert.False(Directory.Exists(t));
        }
    }

    // ---------------------------------------------------------------- 3. a read-only file whose only name is inside

    [Theory]
    [InlineData("windows")]
    [InlineData("fallback")]
    [InlineData("posix")]
    public void AReadOnlyFileWhoseOnlyNameIsInside_IsStillRemoved(string mode)
    {
        var t = Path.Combine(_root, "clone");
        var only = Path.Combine(t, "only.txt");
        ReadOnlyFile(only, "mine");
        Fake(mode);

        var left = Run("remove", t);

        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
        switch (mode)
        {
            case "windows": Assert.Equal([only], _disposed); Assert.Empty(_setAttributes); break;
            case "fallback": Assert.Equal([only], _disposed); Assert.Equal([only], _setAttributes); Assert.Equal([only], _deleted); break;
            default: Assert.Empty(_disposed); Assert.Empty(_setAttributes); Assert.Equal([only], _deleted); break;
        }
    }

    // ---------------------------------------------------------------- 4. the fallback by link count

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void TheFallback_ClearsAndDeletesWithOneName_LeavesAndReportsWithTwo(int links)
    {
        var t = Path.Combine(_root, "clone");
        var file = Path.Combine(t, "sub", "f.txt");
        ReadOnlyFile(file, "x");
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p => { _deleted.Add(p); Unlink(p); },
            SetAttributes = (p, a) => { _setAttributes.Add(p); File.SetAttributes(p, a); },
            DisposeIgnoringReadOnly = p => { _disposed.Add(p); return new TreeRemoval.DisposeResult(false, links); },
        };

        var left = Run("remove", t);

        Assert.Equal([file], _disposed);
        if (links == 1)
        {
            Assert.Empty(left);
            Assert.Equal([file], _setAttributes);
            Assert.False(Directory.Exists(t));
        }
        else
        {
            Assert.Empty(_setAttributes);
            Assert.Empty(_deleted);
            Assert.True(File.Exists(file));
            Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
            Assert.Contains(left, l => l.Contains(file, StringComparison.OrdinalIgnoreCase) && l.Contains("2 names", StringComparison.Ordinal));
            Assert.True(Directory.Exists(Path.Combine(t, "sub")), "the folder holding the left file was removed");
        }
    }

    // ---------------------------------------------------------------- 5. off Windows, and a file that is not read-only

    [Fact]
    public void OffWindows_NoAttributeOrModeCallForAnyFile_ReadOnlyFilesStillRemoved()
    {
        var t = Path.Combine(_root, "clone");
        Tree(t);
        ReadOnlyFile(Path.Combine(t, "a", "b", "ro.txt"), "ro");
        File.WriteAllText(Path.Combine(t, "hidden.txt"), "h");
        File.SetAttributes(Path.Combine(t, "hidden.txt"), FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly);
        Fake("posix");

        foreach (var how in new[] { "empty", "remove" })
        {
            var left = Run(how, t);
            Assert.Empty(left);
            if (how == "empty") Tree(t);
        }

        Assert.False(Directory.Exists(t));
        Assert.Empty(_setAttributes);
        Assert.Empty(_disposed);
        Assert.Equal(6, _deleted.Count); // 4 files, then the refill's 2 (it has no ro.txt or hidden.txt)
    }

    [Fact]
    public void OnWindows_AFileThatIsNotReadOnly_IsAPlainDelete()
    {
        var t = Path.Combine(_root, "clone");
        Directory.CreateDirectory(t);
        var plain = Path.Combine(t, "plain.txt");
        File.WriteAllText(plain, "p");
        Fake("windows");

        Assert.Empty(Run("remove", t));
        Assert.Equal([plain], _deleted);
        Assert.Empty(_disposed);
        Assert.Empty(_setAttributes);
    }

    // ---------------------------------------------------------------- 6. fake links: removed themselves, never entered

    [Theory]
    [InlineData("windows")]
    [InlineData("fallback")]
    [InlineData("posix")]
    public void ASeenAsLinkFakeLink_IsRemovedItself_NeverEntered(string mode)
    {
        var t = Path.Combine(_root, "clone");
        Tree(t);
        var empty = Path.Combine(t, "a", "emptylink");
        Directory.CreateDirectory(empty);
        var full = Path.Combine(t, "b", "vendor");
        var keep = Path.Combine(full, "keep.txt");
        ReadOnlyFile(keep, "outside bytes");
        PathLinks.SeenAsLink.Value = p => Same(p, empty) || Same(p, full);
        TreeRemoval.Listing.Value = d => _listed.Add(Path.GetFullPath(d));
        Fake(mode);

        var left = Run("remove", t);

        Assert.False(Directory.Exists(empty), "a link was not removed itself");
        Assert.DoesNotContain(_listed, d => Same(d, empty) || Same(d, full));
        AssertOutsideIntact(keep); // behind a link: not listed, not deleted, attribute kept
        Assert.Contains(left, l => l.Contains("vendor", StringComparison.Ordinal));
        Assert.DoesNotContain(_setAttributes, p => Same(p, keep));
        Assert.DoesNotContain(_disposed, p => Same(p, keep));
        Assert.DoesNotContain(_deleted, p => Same(p, keep));
    }

    // ---------------------------------------------------------------- 7. the real Windows handle delete

    [Fact]
    public void Real_OnWindows_AReadOnlyFileIsDeleted_WithoutItsAttributeChanged()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("the handle delete is Windows only");
        var t = Path.Combine(_root, "clone");
        Tree(t);
        var deep = Path.Combine(t, "a", "b", "c", "d", "e", "ro.txt");
        ReadOnlyFile(deep, "ro");
        var calls = new List<string>();
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = File.Delete,
            SetAttributes = (p, _) => calls.Add(p),
            DisposeIgnoringReadOnly = p => WindowsDeleteCall(p),
        };

        var left = Run("remove", t);

        Assert.Empty(left);
        Assert.Empty(calls); // the real call is supported on NTFS: no fallback, no attribute change
        Assert.False(Directory.Exists(t));
    }

    private static TreeRemoval.DisposeResult WindowsDeleteCall(string path) => TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(path);

    [Fact]
    public void Real_TeamDocumentsDelete_OfAReadOnlyFileAndFolder_Goes()
    {
        using var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        var root = docs.Root("Alpha");
        ReadOnlyFile(Path.Combine(root, "ro.txt"), "ro");
        ReadOnlyFile(Path.Combine(root, "specs", "deep", "ro.md"), "ro");

        docs.Delete("Alpha", "ro.txt");
        docs.Delete("Alpha", "specs");

        Assert.False(File.Exists(Path.Combine(root, "ro.txt")));
        Assert.False(Directory.Exists(Path.Combine(root, "specs")));
    }
}
