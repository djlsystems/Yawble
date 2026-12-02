using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// The tree removal makes every Windows call with the \\?\ form of the path it listed (never normalised), and
/// removes a read-only link itself through the handle delete, never clearing an attribute. Bypass inputs, up front:
/// <list type="bullet">
/// <item>names ending in "." and " " (files and folders), "ro." with and without a "ro" neighbour, a read-only one of each;</item>
/// <item>names of only dots and spaces (".. ", "... ", ". ") never reach the folder above the tree;</item>
/// <item>a path over 260 characters with a trailing-dot name; the root given with a trailing / or \;</item>
/// <item>the \\?\ form: a drive path, a UNC path (\\?\UNC\), one already in \\?\ or \\.\ form, a relative one, one with
/// "." / ".." segments or forward slashes (made full first), and its plain form back;</item>
/// <item>a real read-only file symbolic link (in the tree, and given to DeleteFile) and a read-only folder symbolic link
/// in the tree: the link goes, the read-only target keeps its attribute and bytes, no attribute call; the handle delete
/// unsupported for a read-only link: left and reported, no attribute call.</item>
/// </list>
/// Everything is under TestTemp.
/// </summary>
public sealed class TreeRemovalNamesAndLinksTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tree-removal-names-").FullName;
    private readonly List<string> _setAttributes = [];
    private readonly List<string> _calls = [];
    private readonly List<string> _links = [];

    public void Dispose()
    {
        TreeRemoval.Files.Value = null;
        TreeRemoval.Listing.Value = null;
        foreach (var l in _links)
            try { if (Directory.Exists(l)) Directory.Delete(l); else if (File.Exists(l)) { File.SetAttributes(l, FileAttributes.Normal); File.Delete(l); } } catch (Exception) { }
        var raw = Raw(_root);
        if (!Directory.Exists(raw)) return;
        foreach (var e in Directory.EnumerateFileSystemEntries(raw, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            try { File.SetAttributes(e, File.GetAttributes(e) & ~FileAttributes.ReadOnly); } catch (Exception) { }
        try { Directory.Delete(raw, recursive: true); } catch (Exception) { }
    }

    private static string Raw(string path) => OperatingSystem.IsWindows() ? @"\\?\" + path : path;

    private static void Windows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("trailing dots and spaces, and the \\\\?\\ form, are Windows path rules");
    }

    /// <summary>The real calls, recorded; an attribute call fails the test.</summary>
    private void Recorded(bool handleSupported = true) => TreeRemoval.Files.Value = new TreeRemoval.FileOps
    {
        Windows = TreeRemoval.FileOps.Real.Windows,
        DeleteFile = p => { lock (_calls) _calls.Add(p); TreeRemoval.FileOps.Real.DeleteFile(p); },
        SetAttributes = (p, a) => { lock (_setAttributes) _setAttributes.Add(p); },
        DisposeIgnoringReadOnly = p =>
        {
            lock (_calls) _calls.Add(p);
            return handleSupported ? TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p) : new TreeRemoval.DisposeResult(false, 1);
        },
    };

    private static void Make(string path, string text, bool readOnly)
    {
        File.WriteAllText(Raw(path), text);
        if (readOnly) File.SetAttributes(Raw(path), FileAttributes.ReadOnly);
    }

    private static List<string> Run(string how, string t)
    {
        var left = new List<string>();
        switch (how)
        {
            case "remove": TreeRemoval.Remove(t, left); break;
            case "empty": TreeRemoval.Empty(t, left); break;
            default:
                try { TreeRemoval.Delete(t); } catch (IOException e) { left.Add(e.Message); }
                break;
        }
        return left;
    }

    // ---------------------------------------------------------------- the \\?\ form

    [Theory]
    [InlineData(@"C:\a\ro.", @"\\?\C:\a\ro.")]
    [InlineData(@"C:\a\sp ", @"\\?\C:\a\sp ")]
    [InlineData(@"C:\a\.. ", @"\\?\C:\a\.. ")]
    [InlineData(@"C:\a\... \b", @"\\?\C:\a\... \b")]
    [InlineData(@"\\server\share\a\ro.", @"\\?\UNC\server\share\a\ro.")]
    [InlineData(@"\\?\C:\a\ro.", @"\\?\C:\a\ro.")]
    [InlineData(@"\\?\UNC\server\share\ro.", @"\\?\UNC\server\share\ro.")]
    [InlineData(@"\\.\C:\a", @"\\.\C:\a")]
    [InlineData(@"C:\a\..\b", @"\\?\C:\b")]
    [InlineData(@"C:\a\.\b", @"\\?\C:\a\b")]
    [InlineData(@"C:/a/b", @"\\?\C:\a\b")]
    [InlineData(@"\\server\share\a\..\b", @"\\?\UNC\server\share\b")]
    public void Extended_KeepsAWalkedPathAsItIs_MakesAnyOtherFull(string path, string expected)
    {
        Windows();
        Assert.Equal(expected, WindowsDelete.Extended(path));
    }

    [Fact]
    public void Extended_ARelativePath_IsMadeFull()
    {
        Windows();
        Assert.Equal(@"\\?\" + Path.GetFullPath("x"), WindowsDelete.Extended("x"));
    }

    [Theory]
    [InlineData(@"\\?\C:\a\ro.", @"C:\a\ro.")]
    [InlineData(@"\\?\UNC\server\share\ro.", @"\\server\share\ro.")]
    [InlineData(@"C:\a", @"C:\a")]
    public void Plain_TakesThePrefixOff(string path, string expected) => Assert.Equal(expected, WindowsDelete.Plain(path));

    [Fact]
    public void Extended_OffWindows_IsThePathUnchanged()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("off Windows only");
        Assert.Equal("/a/ro.", WindowsDelete.Extended("/a/ro."));
    }

    // ---------------------------------------------------------------- names ending in a dot or a space

    [Theory]
    [InlineData("remove", false)]
    [InlineData("remove", true)]
    [InlineData("empty", false)]
    [InlineData("empty", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    public void NamesEndingInADotOrASpace_FilesAndFolders_AreRemovedByTheirOwnNames(string how, bool readOnly)
    {
        Windows();
        var t = Path.Combine(_root, "clone");
        Directory.CreateDirectory(Path.Combine(t, "sub"));
        foreach (var name in new[] { "ro.", "sp ", "two..", "mixed. ", @"sub\deep." })
            Make(Path.Combine(t, name), name, readOnly);
        Directory.CreateDirectory(Raw(Path.Combine(t, "dir.")));
        Make(Path.Combine(t, "dir.", "in."), "in", readOnly);
        Directory.CreateDirectory(Raw(Path.Combine(t, "dsp ")));
        Make(Path.Combine(t, "dsp ", "in "), "in", readOnly);
        Recorded();

        var left = Run(how, t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.Empty(_setAttributes);
        if (how == "empty") Assert.Empty(Directory.EnumerateFileSystemEntries(Raw(t)));
        else Assert.False(Directory.Exists(Raw(t)));
        if (readOnly) Assert.Contains(_calls, p => p.EndsWith(@"\ro.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DotAndSpaceNames_BesideTheirNeighbours_EachGoesByItsOwnCall(bool dotReadOnly, bool neighbourReadOnly)
    {
        Windows();
        var t = Path.Combine(_root, "clone");
        Directory.CreateDirectory(t);
        Make(Path.Combine(t, "ro."), "dot", dotReadOnly);
        Make(Path.Combine(t, "ro"), "plain", neighbourReadOnly);
        Make(Path.Combine(t, "sp "), "space", dotReadOnly);
        Make(Path.Combine(t, "sp"), "plain", neighbourReadOnly);
        Recorded();

        var left = Run("remove", t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Directory.Exists(Raw(t)));
        foreach (var name in new[] { "ro.", "ro", "sp ", "sp" })
            Assert.Single(_calls, p => p.EndsWith(@"\" + name, StringComparison.Ordinal));
        Assert.Empty(_setAttributes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheDottedName_ItsCallFailing_TheNeighbourStays(bool readOnly)
    {
        Windows();
        var t = Path.Combine(_root, "clone");
        Directory.CreateDirectory(t);
        Make(Path.Combine(t, "ro."), "dot", readOnly);
        Make(Path.Combine(t, "ro"), "plain", readOnly);
        static bool Dotted(string p) => p.EndsWith(@"\ro.", StringComparison.Ordinal);
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p => { if (Dotted(p)) throw new IOException("kept by the test"); TreeRemoval.FileOps.Real.DeleteFile(p); },
            SetAttributes = (p, _) => _setAttributes.Add(p),
            DisposeIgnoringReadOnly = p => Dotted(p) ? throw new IOException("kept by the test (error 32)") : TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p),
        };

        var left = Run("remove", t);

        Assert.True(File.Exists(Raw(Path.Combine(t, "ro."))));
        Assert.Equal("dot", File.ReadAllText(Raw(Path.Combine(t, "ro."))));
        Assert.False(File.Exists(Path.Combine(t, "ro")));
        Assert.Contains(left, l => l.Contains(Path.Combine(t, "ro."), StringComparison.Ordinal) && l.Contains("kept by the test"));
        Assert.Empty(_setAttributes);
    }

    [Theory]
    [InlineData(".. ", true, false)]
    [InlineData(".. ", false, false)]
    [InlineData(".. ", false, true)]
    [InlineData("... ", true, false)]
    [InlineData("... ", false, true)]
    [InlineData(". ", true, false)]
    [InlineData(". ", false, true)]
    [InlineData(" ", true, false)]
    public void NamesOfOnlyDotsAndSpaces_NeverReachBesideTheTree(string name, bool folder, bool readOnly)
    {
        Windows();
        var parent = Path.Combine(_root, "parent");
        var t = Path.Combine(parent, "clone");
        Directory.CreateDirectory(t);
        File.WriteAllText(Path.Combine(parent, "beside.txt"), "beside");
        Make(Path.Combine(parent, "beside-ro.txt"), "beside", readOnly: true);
        var odd = Path.Combine(t, name);
        try
        {
            if (folder)
            {
                Directory.CreateDirectory(Raw(odd));
                Make(Path.Combine(odd, "inner.txt"), "inner", readOnly);
            }
            else Make(odd, "odd", readOnly);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Assert.Skip($"this file system refuses the name '{name}': {e.Message}");
        }
        var listed = new List<string>();
        TreeRemoval.Listing.Value = d => listed.Add(d);
        Recorded();

        var left = Run("remove", t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Directory.Exists(Raw(t)));
        Assert.Equal("beside", File.ReadAllText(Path.Combine(parent, "beside.txt")));
        Assert.Equal("beside", File.ReadAllText(Path.Combine(parent, "beside-ro.txt")));
        Assert.True(File.GetAttributes(Path.Combine(parent, "beside-ro.txt")).HasFlag(FileAttributes.ReadOnly));
        Assert.All(listed, d => Assert.StartsWith(t, d, StringComparison.OrdinalIgnoreCase));
        Assert.All(_calls, p => Assert.StartsWith(t + @"\", p, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(_setAttributes);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("delete")]
    public void OverTwoHundredSixtyCharacters_DottedAndReadOnlyNames_AreRemoved(string how)
    {
        Windows();
        var t = Path.Combine(_root, "clone");
        var dir = t;
        while (dir.Length < 300) dir = Path.Combine(dir, new string('d', 40) + ".");
        Directory.CreateDirectory(Raw(dir));
        var file = Path.Combine(dir, new string('f', 30) + ".");
        Assert.True(file.Length > 260);
        Make(file, "long", readOnly: true);
        Make(Path.Combine(dir, "plain "), "long", readOnly: false);
        Recorded();

        var left = Run(how, t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Directory.Exists(Raw(t)));
        Assert.Contains(_calls, p => p.Length > 260 && p.EndsWith(".", StringComparison.Ordinal));
        Assert.Empty(_setAttributes);
    }

    [Theory]
    [InlineData("remove", "\\")]
    [InlineData("remove", "/")]
    [InlineData("empty", "\\")]
    [InlineData("empty", "/")]
    [InlineData("delete", "\\")]
    [InlineData("delete", "/")]
    public void TheRootWithATrailingSeparator_DottedNamesGo(string how, string suffix)
    {
        Windows();
        var t = Path.Combine(_root, "clone");
        Directory.CreateDirectory(t);
        Make(Path.Combine(t, "ro."), "dot", readOnly: true);
        Make(Path.Combine(t, "ro"), "plain", readOnly: true);
        Make(Path.Combine(t, "sp "), "space", readOnly: false);
        Recorded();

        var left = Run(how, t + suffix);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        if (how == "empty") Assert.Empty(Directory.EnumerateFileSystemEntries(t));
        else Assert.False(Directory.Exists(t));
        Assert.Empty(_setAttributes);
    }

    // ---------------------------------------------------------------- read-only links

    private string TargetOutside()
    {
        var keep = Path.Combine(_root, "outside", "keep.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(keep)!);
        Make(keep, "outside bytes", readOnly: true);
        return keep;
    }

    private static void AssertIntact(string keep)
    {
        Assert.True(File.Exists(keep), "the target was deleted");
        Assert.Equal("outside bytes", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the target's read-only attribute was changed");
    }

    private void FileLink(string link, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { File.CreateSymbolicLink(link, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this machine cannot make a file symbolic link here: " + e.Message);
        }
        _links.Add(link);
        if (OperatingSystem.IsWindows()) File.SetAttributes(link, File.GetAttributes(link) | FileAttributes.ReadOnly);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void AReadOnlyFileSymbolicLinkInTheTree_GoesItself_TheTargetKeepsReadOnlyAndBytes(string how)
    {
        var keep = TargetOutside();
        var t = Path.Combine(_root, "clone");
        var link = Path.Combine(t, "a", "b", "s.txt");
        FileLink(link, keep);
        var dotted = Path.Combine(t, "s.");
        if (OperatingSystem.IsWindows())
        {
            try { File.CreateSymbolicLink(Raw(dotted), keep); _links.Add(Raw(dotted)); File.SetAttributes(Raw(dotted), File.GetAttributes(Raw(dotted)) | FileAttributes.ReadOnly); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { dotted = ""; }
        }
        Recorded();

        var left = Run(how, t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Path.Exists(link));
        if (dotted.Length > 0) Assert.False(Path.Exists(Raw(dotted)));
        AssertIntact(keep);
        Assert.Empty(_setAttributes);
    }

    [Fact]
    public void AReadOnlyFolderSymbolicLinkInTheTree_GoesItself_WhatIsBehindStays()
    {
        var keep = TargetOutside();
        var behind = Path.GetDirectoryName(keep)!;
        var t = Path.Combine(_root, "clone");
        var link = Path.Combine(t, "a", "d");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { Directory.CreateSymbolicLink(link, behind); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this machine cannot make a folder symbolic link here: " + e.Message);
        }
        _links.Add(link);
        if (OperatingSystem.IsWindows()) File.SetAttributes(link, File.GetAttributes(link) | FileAttributes.ReadOnly);
        Recorded();

        var left = Run("remove", t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Path.Exists(link));
        Assert.True(Directory.Exists(behind));
        AssertIntact(keep);
        Assert.Empty(_setAttributes);
    }

    [Fact]
    public void DeleteFile_OfAReadOnlyFileSymbolicLink_RemovesTheLink_TheTargetKeepsReadOnlyAndBytes()
    {
        var keep = TargetOutside();
        var link = Path.Combine(_root, "clone", "s.txt");
        FileLink(link, keep);
        Recorded();

        TreeRemoval.DeleteFile(link);

        Assert.False(Path.Exists(link));
        AssertIntact(keep);
        Assert.Empty(_setAttributes);
    }

    [Fact]
    public void AReadOnlyLink_TheHandleDeleteUnsupported_IsLeftAndReported_NoAttributeCall()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("the handle delete is Windows only");
        var keep = TargetOutside();
        var t = Path.Combine(_root, "clone");
        var link = Path.Combine(t, "s.txt");
        FileLink(link, keep);
        Recorded(handleSupported: false);

        var left = Run("remove", t);

        Assert.True(Path.Exists(link), "the link went without the handle delete");
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReadOnly), "the link's read-only attribute was changed");
        Assert.Contains(left, l => l.Contains(link, StringComparison.OrdinalIgnoreCase) && l.Contains("read-only link"));
        AssertIntact(keep);
        Assert.Empty(_setAttributes);
        Assert.Contains(_calls, p => p.Equals(link, StringComparison.OrdinalIgnoreCase));

        var thrown = Assert.Throws<IOException>(() => TreeRemoval.DeleteFile(link));
        Assert.Contains("read-only link", thrown.Message);
        Assert.True(Path.Exists(link));
        Assert.Empty(_setAttributes);
    }

    [Fact]
    public void ANotReadOnlyFileLink_GoesWithAPlainDelete_NoHandleCall()
    {
        var keep = TargetOutside();
        var t = Path.Combine(_root, "clone");
        var link = Path.Combine(t, "s.txt");
        Directory.CreateDirectory(t);
        try { File.CreateSymbolicLink(link, keep); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.Skip("no symbolic links here: " + e.Message); }
        _links.Add(link);
        Recorded();

        var left = Run("remove", t);

        Assert.Empty(left);
        Assert.False(Path.Exists(link));
        AssertIntact(keep);
        Assert.Empty(_calls);
    }
}
