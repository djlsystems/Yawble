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

    [Fact]
    public void AMissingFolder_IsNothingToDo()
    {
        var left = new List<string>();
        TreeRemoval.Remove(Path.Combine(_root, "nothing"), left);
        Assert.Empty(left);
    }
}
