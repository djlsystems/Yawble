using System.Runtime.InteropServices;
using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// The verify of the link-safe tree removal: <see cref="TreeRemoval"/> never follows a link, and never changes what
/// a link (or a second name of the same file) reaches. Bypass inputs, up front:
/// <list type="bullet">
/// <item>a HARD link inside the tree to a read-only file outside it (a plain file to PathLinks, link count 2): the file
/// outside must keep its bytes AND its ReadOnly attribute (attributes belong to the file, not the name);</item>
/// <item>a link at the root given to Remove, Empty and Delete, written as is, with a trailing \ or /, doubled separators, a
/// trailing \. or /., forward slashes throughout, mixed case, and through sub\..: nothing listed, nothing behind changed,
/// Delete throws;</item>
/// <item>links nested 5 deep, several kinds in one tree (a folder link, an unreadable reparse tag, an empty "dangling"
/// one, a read-only file link), real junctions (nested deep, to the tree's own parent, to a stand-in for the app's repos
/// folder, dangling, at the root with and without a trailing separator) and a real file symbolic link to a read-only
/// file outside, where this machine can make them (skipped only when the file system refuses);</item>
/// <item>a link in an ancestor of the root (outside what the removal promises: what the code does is pinned, as a finding).</item>
/// </list>
/// Fakes are <see cref="PathLinks.SeenAsLink"/> and <see cref="PathLinks.SeenWithReparseTag"/>; everything is under TestTemp.
/// </summary>
public sealed class TreeRemovalVerifyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tree-removal-verify-").FullName; // under TestTemp.Root
    private readonly List<string> _listed = [];
    private readonly List<string> _realLinks = [];

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        PathLinks.SeenWithReparseTag.Value = null;
        TreeRemoval.Listing.Value = null;
        // Real links first, themselves (never followed), then the rest.
        foreach (var l in _realLinks)
        {
            try
            {
                if (Directory.Exists(l) || new DirectoryInfo(l).LinkTarget is not null && (File.GetAttributes(l) & FileAttributes.Directory) != 0) Directory.Delete(l);
                else if (File.Exists(l) || new FileInfo(l).LinkTarget is not null) File.Delete(l);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        foreach (var f in Directory.EnumerateFiles(_root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A tree as a clone leaves it: a .git with a read-only object, a hidden file, a source folder.</summary>
    private string Tree(string name = "clone")
    {
        var t = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(t, ".git", "objects", "ab"));
        var obj = Path.Combine(t, ".git", "objects", "ab", "cdef");
        File.WriteAllText(obj, "git object");
        File.SetAttributes(obj, FileAttributes.ReadOnly);
        Directory.CreateDirectory(Path.Combine(t, "src"));
        File.WriteAllText(Path.Combine(t, "src", "main.cs"), "code");
        return t;
    }

    /// <summary>A folder outside the tree with a read-only file and a subfolder: what a link would reach.</summary>
    private string Outside(string name = "outside")
    {
        var o = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(o, "sub"));
        File.WriteAllText(Path.Combine(o, "keep.txt"), "outside bytes");
        File.SetAttributes(Path.Combine(o, "keep.txt"), FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(o, "sub", "free.txt"), "outside too");
        return o;
    }

    private static void AssertOutsideIntact(string o)
    {
        var keep = Path.Combine(o, "keep.txt");
        Assert.True(File.Exists(keep), "a file behind the link was deleted: " + keep);
        Assert.Equal("outside bytes", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute of a file behind the link was cleared: " + keep);
        Assert.Equal("outside too", File.ReadAllText(Path.Combine(o, "sub", "free.txt")));
    }

    private void Watch() => TreeRemoval.Listing.Value = d => { lock (_listed) _listed.Add(Path.GetFullPath(d)); };

    private void AssertNotEntered(string link)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(link));
        lock (_listed)
            Assert.DoesNotContain(_listed, d => d.Equals(full, StringComparison.OrdinalIgnoreCase) || d.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ---- real links, skipped only where the file system refuses them

    private bool RealJunction(string link, string target)
    {
        // Windows: a junction first; where the file system refuses one (an agent's sandbox), a directory symbolic link,
        // which is a real link too (another reparse tag) and which .NET may make unprivileged (developer mode).
        var ok = OperatingSystem.IsWindows() && TestFiles.TryCreateJunction(link, target) || TrySymlinkDir(link, target);
        if (ok) _realLinks.Add(link);
        return ok;
    }

    private static bool TrySymlinkDir(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    [DllImport("libc", SetLastError = true, EntryPoint = "link")]
    private static extern int PosixLink(string existing, string link);

    /// <summary>Makes a hard link; on failure the OS error (Windows: 5 is ERROR_ACCESS_DENIED; POSIX: 1 EPERM, 13 EACCES).</summary>
    private static bool TryHardLink(string link, string existing, out int error)
    {
        error = 0;
        if (OperatingSystem.IsWindows() ? CreateHardLinkW(link, existing, 0) : PosixLink(existing, link) == 0) return true;
        error = Marshal.GetLastPInvokeError();
        return false;
    }

    private static bool IsRefusal(int error) => OperatingSystem.IsWindows() ? error == 5 : error is 1 or 13;

    // ---------------------------------------------------------------- 1. a hard link to a read-only file outside

    /// <summary>
    /// A hard link is a second name of the same file: no reparse point, so PathLinks says "plain file". The file's ReadOnly
    /// attribute (POSIX: its mode bits) is the FILE's, shared by both names: clearing it on the name inside the tree clears
    /// it on the file outside. Expected: the outside file keeps its bytes and stays read-only.
    /// </summary>
    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void AHardLinkInsideTheTree_ToAReadOnlyFileOutside_TheFileOutsideStaysReadOnly(string how)
    {
        var t = Tree();
        var o = Outside();
        var shared = Path.Combine(o, "keep.txt");
        var link = Path.Combine(t, "a", "b", "c", "hard.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!TryHardLink(link, shared, out var error))
        {
            if (IsRefusal(error)) Assert.Skip($"this file system refuses hard links here (error {error}); run on a real host");
            Assert.Fail($"making the hard link failed with error {error}, which is not a refusal");
        }
        Assert.Equal(2, TestFiles.LinkCount(shared));
        var left = new List<string>();

        switch (how)
        {
            case "remove": TreeRemoval.Remove(t, left); break;
            case "empty": TreeRemoval.Empty(t, left); break;
            default:
                try { TreeRemoval.Delete(t); } catch (IOException e) { left.Add(e.Message); }
                break;
        }

        AssertOutsideIntact(o);
    }

    // ---------------------------------------------------------------- 2. the root a link, every spelling

    public static TheoryData<string, string> RootSpellings()
    {
        var data = new TheoryData<string, string>();
        foreach (var how in new[] { "remove", "empty", "delete" })
            foreach (var spelling in new[] { "as is", "trailing backslash", "trailing slash", "doubled backslash", "trailing dot", "trailing slash dot", "forward slashes", "mixed case", "through sub dotdot" })
                data.Add(how, spelling);
        return data;
    }

    private static string Spell(string path, string spelling) => spelling switch
    {
        "as is" => path,
        "trailing backslash" => path + "\\",
        "trailing slash" => path + "/",
        "doubled backslash" => path + "\\\\",
        "trailing dot" => path + "\\.",
        "trailing slash dot" => path + "/.",
        "forward slashes" => path.Replace('\\', '/') + "/",
        "mixed case" => path[..^5] + path[^5..].ToUpperInvariant() + Path.DirectorySeparatorChar,
        "through sub dotdot" => Path.Combine(path, "sub") + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar,
        _ => throw new ArgumentOutOfRangeException(nameof(spelling)),
    };

    /// <summary>
    /// The fake answers "link" for the root's one plain spelling only (no trailing separator; case does not matter, as on
    /// NTFS): the code must bring every other spelling to it before asking, and never turn a link root into its
    /// target's contents.
    /// </summary>
    [Theory]
    [MemberData(nameof(RootSpellings))]
    public void TheRootALink_InEverySpelling_NothingBehindItIsListedOrChanged_DeleteThrows(string how, string spelling)
    {
        var root = Outside("linkroot"); // stands for the folder behind a link at the root
        PathLinks.SeenAsLink.Value = p => Same(p, root);
        Watch();
        var given = Spell(root, spelling);
        var left = new List<string>();
        // Outside Windows a backslash is a character of a name, not a separator: "linkroot\", "linkroot\\" and
        // "linkroot\." name another entry, which does not exist, so there is nothing to remove and nothing to report.
        var anotherName = !OperatingSystem.IsWindows() && BackslashSpelling(spelling);

        switch (how)
        {
            case "remove": TreeRemoval.Remove(given, left); break;
            case "empty": TreeRemoval.Empty(given, left); break;
            default:
                if (anotherName) { TreeRemoval.Delete(given); break; }
                var e = Assert.Throws<IOException>(() => TreeRemoval.Delete(given));
                Assert.Contains("is a link", e.Message, StringComparison.Ordinal);
                break;
        }

        AssertOutsideIntact(root);
        lock (_listed) Assert.Empty(_listed);
        if (anotherName) Assert.Empty(left);
        else if (how != "delete") Assert.Contains(left, l => l.Contains("is a link", StringComparison.Ordinal));
        Assert.True(Directory.Exists(root));
    }

    private static bool BackslashSpelling(string spelling) => spelling is "trailing backslash" or "doubled backslash" or "trailing dot";

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void TheRootAnUnreadableReparsePoint_IsALink_NothingBehindItChanged(string how)
    {
        var root = Outside("unreadableroot");
        PathLinks.SeenWithReparseTag.Value = p => Same(p, root) ? throw new IOException("tag unreadable") : null;
        Watch();
        var left = new List<string>();

        if (how == "delete") Assert.Throws<IOException>(() => TreeRemoval.Delete(root + Path.DirectorySeparatorChar));
        else if (how == "empty") TreeRemoval.Empty(root, left);
        else TreeRemoval.Remove(root, left);

        AssertOutsideIntact(root);
        lock (_listed) Assert.Empty(_listed);
    }

    // ---------------------------------------------------------------- 3. several links in one tree, deep and odd

    /// <summary>
    /// One tree, four links: a folder link 5 deep (a\b\c\d\vendor), a folder whose reparse tag cannot be read (x\y\z\cache),
    /// an empty folder link standing for a dangling one (dangling), a read-only file link (bin\tool.cmd), and one named for
    /// the clone's parent (up). None entered, none's content changed, the rest of the tree (with read-only git objects) goes.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeveralLinksDeepAndOdd_NoneEntered_NoneChanged_TheRestGoes(bool keepFolder)
    {
        var t = Tree();
        var deep = Path.Combine(t, "a", "b", "c", "d", "vendor");
        var unreadable = Path.Combine(t, "x", "y", "z", "cache");
        var dangling = Path.Combine(t, "dangling");
        var fileLink = Path.Combine(t, "bin", "tool.cmd");
        var up = Path.Combine(t, "src", "up");
        foreach (var l in new[] { deep, unreadable, up })
        {
            Directory.CreateDirectory(Path.Combine(l, "sub"));
            File.WriteAllText(Path.Combine(l, "keep.txt"), "outside bytes");
            File.SetAttributes(Path.Combine(l, "keep.txt"), FileAttributes.ReadOnly);
            File.WriteAllText(Path.Combine(l, "sub", "free.txt"), "outside too");
        }
        Directory.CreateDirectory(dangling);
        Directory.CreateDirectory(Path.GetDirectoryName(fileLink)!);
        File.WriteAllText(fileLink, "file behind");
        File.SetAttributes(fileLink, FileAttributes.ReadOnly);
        PathLinks.SeenAsLink.Value = p => Same(p, deep) || Same(p, dangling) || Same(p, fileLink) || Same(p, up);
        PathLinks.SeenWithReparseTag.Value = p => Same(p, unreadable) ? throw new IOException("tag unreadable") : null;
        Watch();
        var left = new List<string>();

        if (keepFolder) TreeRemoval.Empty(t, left); else TreeRemoval.Remove(t, left);

        foreach (var l in new[] { deep, unreadable, up })
        {
            AssertOutsideIntact(l);
            AssertNotEntered(l);
        }
        AssertNotEntered(dangling);
        Assert.False(Directory.Exists(dangling), "an empty (dangling) link was not removed itself");
        // A read-only file link: its attribute is never cleared, so on Windows the stand-in (a plain read-only file) stays.
        if (File.Exists(fileLink))
        {
            Assert.True(File.GetAttributes(fileLink).HasFlag(FileAttributes.ReadOnly), "a file link's attribute was cleared");
            Assert.Equal("file behind", File.ReadAllText(fileLink));
        }
        Assert.False(Directory.Exists(Path.Combine(t, ".git")), "the read-only git objects are left");
        Assert.False(File.Exists(Path.Combine(t, "src", "main.cs")));
        lock (_listed) Assert.Contains(_listed, d => Same(d, Path.Combine(t, "a", "b", "c", "d")));
        Assert.True(Directory.Exists(t)); // a link that holds files stays, so the folder does too (reported)
        Assert.Contains(left, l => l.Contains("vendor", StringComparison.Ordinal));
        Assert.Contains(left, l => l.Contains("cache", StringComparison.Ordinal));
    }

    /// <summary>
    /// Outside what the removal promises: the root's ancestors are not looked at (only the root and what is under it). A link in an ancestor
    /// of the path given is followed. Pinned here as found; the callers pass the app's own paths (team folder, member
    /// folders), so whether this matters depends on whether an agent can replace one of those folders with a link.
    /// </summary>
    [Fact]
    public void Finding_ALinkInAnAncestorOfTheRoot_IsNotLookedAt()
    {
        var linked = Outside("ancestor");
        var given = Path.Combine(linked, "sub");
        PathLinks.SeenAsLink.Value = p => Same(p, linked);
        Watch();
        var left = new List<string>();

        TreeRemoval.Remove(given, left);

        Assert.Empty(left);
        Assert.False(Directory.Exists(given), "the folder under an ancestor link was removed (followed)");
    }

    // ---------------------------------------------------------------- 3 (real). junctions and symbolic links

    [Fact]
    public void ARealJunctionNestedDeep_ToAFolderOutside_IsRemovedItself_WhatIsBehindStays()
    {
        var t = Tree();
        var o = Outside();
        var link = Path.Combine(t, "a", "b", "c", "d", "vendor");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!RealJunction(link, o)) Assert.Skip("this file system refuses junctions and directory symbolic links here; run on a real host");
        Watch();
        var left = new List<string>();

        TreeRemoval.Remove(t, left);

        AssertOutsideIntact(o);
        AssertNotEntered(link);
        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
    }

    [Theory]
    [InlineData("parent")]
    [InlineData("repos")]
    public void ARealJunction_ToTheClonesOwnParent_OrTheAppsReposFolder_IsRemovedItself_NothingThereChanges(string to)
    {
        var parent = Path.Combine(_root, "teams", "Alpha", "members", "Ada");
        var t = Path.Combine(parent, "repo");
        Directory.CreateDirectory(Path.Combine(t, ".git"));
        File.WriteAllText(Path.Combine(t, ".git", "HEAD"), "ref");
        File.SetAttributes(Path.Combine(t, ".git", "HEAD"), FileAttributes.ReadOnly);
        var sibling = Outside(Path.Combine("teams", "Alpha", "members", "Ada", "home"));
        var repos = Outside(Path.Combine("repos-of-the-app"));
        var link = Path.Combine(t, "src", "escape");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!RealJunction(link, to == "parent" ? parent : repos)) Assert.Skip("this file system refuses junctions and directory symbolic links here; run on a real host");
        Watch();
        var left = new List<string>();

        TreeRemoval.Remove(t, left);

        AssertOutsideIntact(sibling);
        AssertOutsideIntact(repos);
        AssertNotEntered(link);
        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
        Assert.True(Directory.Exists(parent));
    }

    [Fact]
    public void ARealDanglingJunction_IsRemovedItself()
    {
        var t = Tree();
        var gone = Path.Combine(_root, "gone");
        Directory.CreateDirectory(gone);
        var link = Path.Combine(t, "a", "dangling");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!RealJunction(link, gone)) Assert.Skip("this file system refuses junctions and directory symbolic links here; run on a real host");
        Directory.Delete(gone);
        var left = new List<string>();

        TreeRemoval.Remove(t, left);

        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
    }

    [Theory]
    [InlineData("remove", "")]
    [InlineData("remove", "\\")]
    [InlineData("remove", "/")]
    [InlineData("empty", "")]
    [InlineData("empty", "\\")]
    [InlineData("empty", "/")]
    [InlineData("delete", "")]
    [InlineData("delete", "\\")]
    [InlineData("delete", "/")]
    public void ARealJunctionAtTheRoot_NothingBehindItChanges_TheJunctionStays(string how, string suffix)
    {
        var o = Outside();
        var link = Path.Combine(_root, "rootlink");
        if (!RealJunction(link, o)) Assert.Skip("this file system refuses junctions and directory symbolic links here; run on a real host");
        Watch();
        var left = new List<string>();
        var given = link + suffix;
        // Outside Windows "rootlink\" is another (missing) name, not the link with a separator: Delete has nothing to do.
        var anotherName = !OperatingSystem.IsWindows() && suffix == "\\";

        if (how == "delete" && anotherName) TreeRemoval.Delete(given);
        else if (how == "delete") Assert.Throws<IOException>(() => TreeRemoval.Delete(given));
        else if (how == "empty") TreeRemoval.Empty(given, left);
        else TreeRemoval.Remove(given, left);

        AssertOutsideIntact(o);
        lock (_listed) Assert.Empty(_listed);
        Assert.True(PathLinks.IsLink(link), "the junction at the root was removed or replaced");
    }

    [Fact]
    public void ARealFileSymbolicLink_ToAReadOnlyFileOutside_IsRemovedItself_TheFileKeepsItsAttribute()
    {
        var t = Tree();
        var o = Outside();
        var link = Path.Combine(t, "bin", "tool.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { File.CreateSymbolicLink(link, Path.Combine(o, "keep.txt")); _realLinks.Add(link); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.Skip("this machine cannot make a file symbolic link here (Windows: developer mode or the privilege): " + e.Message); }
        var left = new List<string>();

        TreeRemoval.Remove(t, left);

        AssertOutsideIntact(o);
        Assert.False(File.Exists(link) || new FileInfo(link).LinkTarget is not null, "the file link was not removed");
        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
    }
}
