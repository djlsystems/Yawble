using Yawble.Core.Ops;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// The verify of the tree removal's \\?\ calls and read-only links (every Windows call of the tree removal with the \\?\ form of the walked path; a
/// read-only link removed itself through the handle delete). Bypass inputs, up front:
/// <list type="bullet">
/// <item>1. real read-only file symbolic links "s", "s." and "s " beside a real read-only file of the plain name: each link
/// goes, the plain file and the target keep ReadOnly and bytes, no attribute call;</item>
/// <item>2. a real read-only folder symbolic link and a real read-only junction (one named "j."), for Remove, Empty and
/// Delete: the link goes, nothing behind it is listed, changed or removed;</item>
/// <item>3. a read-only link whose handle delete fails with 5 or 32: reported, never a clearing fallback, the link keeps
/// ReadOnly; DeleteFile of it throws what every caller catches;</item>
/// <item>4. a link that is not read-only to a read-only target (file link, folder link, junction): plain delete, no handle
/// call, the target unchanged;</item>
/// <item>5. "ro."/"ro", "sp "/"sp", "a.."/"a", "x. "/"x" as files and folders and mixed kinds, all read-only mixes: one
/// call per file on its own name; a refused call on one name never removes the other;</item>
/// <item>6. folders "... ", ". ", " ", ".. " holding a read-only link: nothing beside or above the tree;</item>
/// <item>7. over 260 characters with dotted folders and a read-only link; the root given as \\?\, \\.\, with forward
/// slashes, with a trailing separator; a real UNC root (\\localhost\C$) where reachable;</item>
/// <item>8. Extended: ".", "..", relative, drive-relative, mixed separators, a ".." segment last, are made full first.</item>
/// </list>
/// Everything is under TestTemp.
/// </summary>
public sealed class TreeRemovalNamesAndLinksVerifyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tree-removal-989-").FullName;
    private readonly List<string> _setAttributes = [];
    private readonly List<string> _deleted = [];
    private readonly List<string> _disposed = [];
    private readonly List<string> _links = [];

    public void Dispose()
    {
        TreeRemoval.Files.Value = null;
        TreeRemoval.Listing.Value = null;
        foreach (var l in _links)
        {
            try { File.SetAttributes(l, File.GetAttributes(l) & ~FileAttributes.ReadOnly); } catch (Exception) { }
            try { if (Directory.Exists(l)) Directory.Delete(l); else if (File.Exists(l)) File.Delete(l); } catch (Exception) { }
        }
        var raw = Raw(_root);
        if (!Directory.Exists(raw)) return;
        foreach (var e in Directory.EnumerateFileSystemEntries(raw, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            try { File.SetAttributes(e, File.GetAttributes(e) & ~FileAttributes.ReadOnly); } catch (Exception) { }
        try { Directory.Delete(raw, recursive: true); } catch (Exception) { }
    }

    private static string Raw(string path) => OperatingSystem.IsWindows() && !path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\" + path : path;

    private static void Windows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("trailing dots and spaces, the \\\\?\\ form and the handle delete are Windows rules");
    }

    private void Recorded() => TreeRemoval.Files.Value = new TreeRemoval.FileOps
    {
        Windows = TreeRemoval.FileOps.Real.Windows,
        DeleteFile = p => { lock (_deleted) _deleted.Add(p); TreeRemoval.FileOps.Real.DeleteFile(p); },
        SetAttributes = (p, _) => { lock (_setAttributes) _setAttributes.Add(p); },
        DisposeIgnoringReadOnly = p => { lock (_disposed) _disposed.Add(p); return TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p); },
    };

    private static void Make(string path, string text, bool readOnly)
    {
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(path)!));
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

    private string Outside()
    {
        var keep = Path.Combine(_root, "outside", "keep.txt");
        Make(keep, "outside bytes", readOnly: true);
        return keep;
    }

    private static void AssertIntact(string keep, string bytes = "outside bytes")
    {
        Assert.True(File.Exists(Raw(keep)), "deleted: " + keep);
        Assert.Equal(bytes, File.ReadAllText(Raw(keep)));
        Assert.True(File.GetAttributes(Raw(keep)).HasFlag(FileAttributes.ReadOnly), "its read-only attribute was changed: " + keep);
    }

    private void FileLink(string link, string target, bool readOnly = true)
    {
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(link)!));
        try { File.CreateSymbolicLink(Raw(link), target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this machine cannot make a file symbolic link here: " + e.Message);
        }
        _links.Add(Raw(link));
        if (readOnly && OperatingSystem.IsWindows()) File.SetAttributes(Raw(link), File.GetAttributes(Raw(link)) | FileAttributes.ReadOnly);
    }

    private void FolderLink(string kind, string link, string target, bool readOnly = true)
    {
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(link)!));
        if (kind == "junction")
        {
            if (!OperatingSystem.IsWindows() || !TestFiles.TryCreateJunction(Raw(link), target)) Assert.Skip("this file system refuses junctions here");
        }
        else
        {
            try { Directory.CreateSymbolicLink(Raw(link), target); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Assert.Skip("this machine cannot make a folder symbolic link here: " + e.Message);
            }
        }
        _links.Add(Raw(link));
        if (readOnly && OperatingSystem.IsWindows()) File.SetAttributes(Raw(link), File.GetAttributes(Raw(link)) | FileAttributes.ReadOnly);
    }

    private static bool Ends(string p, string name) => p.EndsWith(@"\" + name, StringComparison.Ordinal);

    // ---------------------------------------------------------------- 1. real read-only file links by dotted names

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void Real_ReadOnlyFileLinks_s_sDot_sSpace_BesideAReadOnlyFile_s_EachLinkGoes_NothingElseChanges(string how)
    {
        Windows();
        var keep = Outside();
        var t = Path.Combine(_root, "clone");
        FileLink(Path.Combine(t, "a", "s."), keep);
        FileLink(Path.Combine(t, "a", "s "), keep);
        FileLink(Path.Combine(t, "b", "s"), keep);
        Make(Path.Combine(t, "b", "s."), "plain dot", readOnly: true);
        Make(Path.Combine(t, "a", "s"), "plain", readOnly: true);
        var seenA = new List<string>();
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p => { _deleted.Add(p); TreeRemoval.FileOps.Real.DeleteFile(p); },
            SetAttributes = (p, _) => _setAttributes.Add(p),
            // the plain files "a\s" and "b\s." are kept by refusing their own calls: a link's call must never reach them
            DisposeIgnoringReadOnly = p =>
            {
                _disposed.Add(p);
                if (p.EndsWith(@"\a\s", StringComparison.Ordinal) || p.EndsWith(@"\b\s.", StringComparison.Ordinal)) throw new IOException("kept by the test (error 32)");
                return TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p);
            },
        };

        var left = Run(how, t);

        Assert.False(Path.Exists(Raw(Path.Combine(t, "a", "s."))), "the link 's.' was left: " + string.Join(" | ", left));
        Assert.False(Path.Exists(Raw(Path.Combine(t, "a", "s "))), "the link 's ' was left: " + string.Join(" | ", left));
        Assert.False(Path.Exists(Raw(Path.Combine(t, "b", "s"))), "the link 's' was left: " + string.Join(" | ", left));
        AssertIntact(Path.Combine(t, "a", "s"), "plain");
        AssertIntact(Path.Combine(t, "b", "s."), "plain dot");
        AssertIntact(keep);
        Assert.Empty(_setAttributes);
        Assert.Single(_disposed, p => p.EndsWith(@"\a\s.", StringComparison.Ordinal));
        Assert.Single(_disposed, p => p.EndsWith(@"\a\s ", StringComparison.Ordinal));
        Assert.Single(_disposed, p => p.EndsWith(@"\b\s", StringComparison.Ordinal));
        Assert.Single(_disposed, p => p.EndsWith(@"\a\s", StringComparison.Ordinal));
        Assert.Single(_disposed, p => p.EndsWith(@"\b\s.", StringComparison.Ordinal));
        var all = string.Join(" | ", left);
        Assert.Contains(Path.Combine(t, "a", "s") + ": kept by the test", all, StringComparison.Ordinal);
        Assert.Contains(Path.Combine(t, "b", "s.") + ": kept by the test", all, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/")]
    [InlineData(@"\")]
    public void Real_DeleteFile_OfAReadOnlyFileLinkWithATrailingSeparator_IsRefused_TheLinkAndTargetKeepReadOnly(string suffix)
    {
        Windows();
        var keep = Outside();
        var link = Path.Combine(_root, "clone", "s.txt");
        FileLink(link, keep);
        Recorded();

        var thrown = Assert.ThrowsAny<Exception>(() => TreeRemoval.DeleteFile(link + suffix));

        Assert.True(thrown is IOException or UnauthorizedAccessException, thrown.GetType().Name + ": " + thrown.Message);
        Assert.True(Path.Exists(link));
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReadOnly));
        AssertIntact(keep);
        Assert.Empty(_setAttributes);
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void TheRootAsADevicePath_AFolderNamedDotDotSpace_NothingAboveTheTreeIsListedOrRemoved(string how)
    {
        Windows();
        var parent = Path.Combine(_root, "parent");
        var t = Path.Combine(parent, "clone");
        Make(Path.Combine(parent, "beside.txt"), "outside bytes", readOnly: true);
        Make(Path.Combine(parent, "beside-rw.txt"), "outside bytes", readOnly: false);
        Directory.CreateDirectory(Raw(Path.Combine(t, ".. ")));
        Make(Path.Combine(t, ".. ", "in"), "in", readOnly: false);
        var listed = new List<string>();
        TreeRemoval.Listing.Value = d => listed.Add(d);
        Recorded();

        var left = Run(how, @"\\.\" + t);

        Assert.True(File.Exists(Path.Combine(parent, "beside-rw.txt")), "a file beside the tree was removed: " + string.Join(" | ", left) + " listed: " + string.Join(" , ", listed));
        AssertIntact(Path.Combine(parent, "beside.txt"));
        Assert.DoesNotContain(_deleted.Concat(_disposed), p => p.EndsWith("beside.txt", StringComparison.Ordinal) || p.EndsWith("beside-rw.txt", StringComparison.Ordinal));
        Assert.Empty(_setAttributes);
    }

    // ---------------------------------------------------------------- 2. real read-only folder link and junction

    [Theory]
    [InlineData("symlink", "remove")]
    [InlineData("symlink", "empty")]
    [InlineData("symlink", "delete")]
    [InlineData("junction", "remove")]
    [InlineData("junction", "empty")]
    [InlineData("junction", "delete")]
    public void Real_AReadOnlyFolderLinkOrJunction_AndOneNamed_jDot_BesideAFolder_j_TheLinksGo_NothingBehindIsListedOrChanged(string kind, string how)
    {
        Windows();
        var keep = Outside();
        var behind = Path.GetDirectoryName(keep)!;
        Make(Path.Combine(behind, "sub", "deep.txt"), "outside bytes", readOnly: true);
        var t = Path.Combine(_root, "clone");
        FolderLink(kind, Path.Combine(t, "x", "j"), behind);
        FolderLink(kind, Path.Combine(t, "y", "j."), behind);
        Make(Path.Combine(t, "y", "j", "inner.txt"), "inner", readOnly: true);
        var listed = new List<string>();
        TreeRemoval.Listing.Value = d => { lock (listed) listed.Add(d); };
        Recorded();

        var left = Run(how, t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Path.Exists(Raw(Path.Combine(t, "x", "j"))));
        Assert.False(Path.Exists(Raw(Path.Combine(t, "y", "j."))));
        if (how == "empty") Assert.Empty(Directory.EnumerateFileSystemEntries(Raw(t)));
        else Assert.False(Directory.Exists(Raw(t)));
        AssertIntact(keep);
        AssertIntact(Path.Combine(behind, "sub", "deep.txt"));
        Assert.All(listed, d => Assert.StartsWith(t, d, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(listed, d => d.EndsWith(@"\j", StringComparison.Ordinal) && d.Contains(@"\x\", StringComparison.Ordinal));
        Assert.DoesNotContain(listed, d => d.EndsWith(@"\j.", StringComparison.Ordinal));
        Assert.Contains(listed, d => d.EndsWith(@"\y\j", StringComparison.Ordinal));
        Assert.Empty(_setAttributes);
        Assert.DoesNotContain(_deleted.Concat(_disposed), p => p.StartsWith(behind, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- 3. the handle delete of a read-only link failing with 5 or 32

    [Theory]
    [InlineData("file", 5)]
    [InlineData("file", 32)]
    [InlineData("symlink", 5)]
    [InlineData("symlink", 32)]
    [InlineData("junction", 5)]
    [InlineData("junction", 32)]
    public void AReadOnlyLink_TheHandleDeleteFailingWith5Or32_IsReported_NeverAClearingFallback_ItKeepsReadOnly(string kind, int error)
    {
        Windows();
        var keep = Outside();
        var t = Path.Combine(_root, "clone");
        var link = Path.Combine(t, "l.");
        if (kind == "file") FileLink(link, keep);
        else FolderLink(kind, link, Path.GetDirectoryName(keep)!);
        Exception Fail() => error == 5
            ? new UnauthorizedAccessException("cannot delete: Access is denied. (error 5)")
            : new IOException("cannot delete: in use by the test (error 32)");
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p => { _deleted.Add(p); TreeRemoval.FileOps.Real.DeleteFile(p); },
            SetAttributes = (p, _) => _setAttributes.Add(p),
            DisposeIgnoringReadOnly = p => { _disposed.Add(p); throw Fail(); },
        };

        var left = Run("remove", t);

        Assert.True(Path.Exists(Raw(link)), "the link went without the handle delete");
        Assert.True(File.GetAttributes(Raw(link)).HasFlag(FileAttributes.ReadOnly), "the link's read-only attribute was cleared");
        Assert.Contains(left, l => l.Contains(link, StringComparison.Ordinal) && l.Contains($"error {error}"));
        Assert.Contains(left, l => l.StartsWith(t + ":", StringComparison.Ordinal) || l.Contains(t + ":", StringComparison.Ordinal));
        Assert.Single(_disposed, p => p == link);
        Assert.Empty(_deleted);
        Assert.Empty(_setAttributes);
        AssertIntact(keep);

        // DeleteFile of a file link: thrown as what the callers catch (IOException or UnauthorizedAccessException), never cleared.
        if (kind == "file")
        {
            var linkNoDot = Path.Combine(t, "m");
            FileLink(linkNoDot, keep);
            var thrown = Assert.ThrowsAny<Exception>(() => TreeRemoval.DeleteFile(linkNoDot));
            Assert.True(thrown is IOException or UnauthorizedAccessException, thrown.GetType().Name);
            Assert.True(Path.Exists(linkNoDot));
            Assert.True(File.GetAttributes(linkNoDot).HasFlag(FileAttributes.ReadOnly));
            Assert.Empty(_setAttributes);
        }
    }

    // ---------------------------------------------------------------- 4. a link to a read-only target, the link itself not read-only

    [Theory]
    [InlineData("file")]
    [InlineData("symlink")]
    [InlineData("junction")]
    public void ALinkNotReadOnly_ToAReadOnlyTarget_GoesWithAPlainDelete_NoHandleCall_TheTargetUnchanged(string kind)
    {
        Windows();
        var keep = Outside();
        var behind = Path.GetDirectoryName(keep)!;
        File.SetAttributes(behind, File.GetAttributes(behind) | FileAttributes.ReadOnly);
        var t = Path.Combine(_root, "clone");
        var link = Path.Combine(t, "l. ");
        if (kind == "file") FileLink(link, keep, readOnly: false);
        else FolderLink(kind, link, behind, readOnly: false);
        Recorded();

        var left = Run("remove", t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Path.Exists(Raw(link)));
        Assert.Empty(_disposed);
        Assert.Empty(_deleted);
        Assert.Empty(_setAttributes);
        AssertIntact(keep);
        Assert.True(File.GetAttributes(behind).HasFlag(FileAttributes.ReadOnly));
        File.SetAttributes(behind, File.GetAttributes(behind) & ~FileAttributes.ReadOnly);
    }

    // ---------------------------------------------------------------- 5. dotted names beside their neighbours

    public static TheoryData<string, string, string, string, bool, bool> Neighbours()
    {
        var data = new TheoryData<string, string, string, string, bool, bool>();
        foreach (var (odd, plain) in new[] { ("ro.", "ro"), ("sp ", "sp"), ("a..", "a"), ("x. ", "x") })
            foreach (var kinds in new[] { ("file", "file"), ("folder", "folder"), ("file", "folder"), ("folder", "file") })
                foreach (var (oddRo, plainRo) in new[] { (false, false), (true, false), (false, true), (true, true) })
                    data.Add(odd, plain, kinds.Item1, kinds.Item2, oddRo, plainRo);
        return data;
    }

    private static string Put(string t, string name, string kind, bool readOnly)
    {
        var p = Path.Combine(t, name);
        if (kind == "file") { Make(p, name, readOnly); return p; }
        Directory.CreateDirectory(Raw(p));
        Make(Path.Combine(p, "in"), name, readOnly);
        return Path.Combine(p, "in");
    }

    [Theory]
    [MemberData(nameof(Neighbours))]
    public void ADottedNameAndItsNeighbour_EachOneCallOnItsOwnName_ARefusedCallOnOneNeverRemovesTheOther(
        string odd, string plain, string oddKind, string plainKind, bool oddRo, bool plainRo)
    {
        Windows();
        foreach (var refused in new[] { odd, plain })
        {
            var t = Path.Combine(_root, "clone-" + (refused == odd ? "odd" : "plain"));
            Directory.CreateDirectory(t);
            var oddFile = Put(t, odd, oddKind, oddRo);
            var plainFile = Put(t, plain, plainKind, plainRo);
            var refusedFile = refused == odd ? oddFile : plainFile;
            var otherFile = refused == odd ? plainFile : oddFile;
            var calls = new List<string>();
            TreeRemoval.Files.Value = new TreeRemoval.FileOps
            {
                Windows = true,
                DeleteFile = p => { calls.Add(p); if (p == refusedFile) throw new IOException("kept by the test"); TreeRemoval.FileOps.Real.DeleteFile(p); },
                SetAttributes = (p, _) => _setAttributes.Add(p),
                DisposeIgnoringReadOnly = p => { calls.Add(p); if (p == refusedFile) throw new IOException("kept by the test (error 32)"); return TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p); },
            };

            var left = Run("remove", t);

            Assert.True(File.Exists(Raw(refusedFile)), $"{refused}: its refused file went anyway (another name's call reached it)");
            Assert.Equal(refused, File.ReadAllText(Raw(refusedFile)));
            Assert.False(File.Exists(Raw(otherFile)), $"the other name was not removed: {string.Join(" | ", left)}");
            Assert.Single(calls, p => p == oddFile);
            Assert.Single(calls, p => p == plainFile);
            Assert.Equal(2, calls.Count);
            Assert.Contains(left, l => l.Contains(refusedFile, StringComparison.Ordinal) && l.Contains("kept by the test"));
            Assert.Empty(_setAttributes);
        }
    }

    // ---------------------------------------------------------------- 6. folders of only dots and spaces holding a read-only link

    [Theory]
    [InlineData("... ")]
    [InlineData(". ")]
    [InlineData(" ")]
    [InlineData(".. ")]
    [InlineData("...")]
    public void AFolderOfDotsAndSpaces_HoldingAReadOnlyLinkAndFile_NothingBesideOrAboveTheTree(string name)
    {
        Windows();
        var keep = Outside();
        var parent = Path.Combine(_root, "parent");
        var t = Path.Combine(parent, "clone");
        Make(Path.Combine(parent, "beside.txt"), "outside bytes", readOnly: true);
        Make(Path.Combine(parent, "clone2", "c.txt"), "outside bytes", readOnly: true);
        var odd = Path.Combine(t, name);
        try { Directory.CreateDirectory(Raw(odd)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Assert.Skip($"this file system refuses the folder name '{name}': {e.Message}");
        }
        FileLink(Path.Combine(odd, "l"), keep);
        Make(Path.Combine(odd, "f."), "inner", readOnly: true);
        var listed = new List<string>();
        TreeRemoval.Listing.Value = d => listed.Add(d);
        Recorded();

        var left = Run("remove", t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Directory.Exists(Raw(t)));
        Assert.True(Directory.Exists(parent));
        AssertIntact(Path.Combine(parent, "beside.txt"));
        AssertIntact(Path.Combine(parent, "clone2", "c.txt"));
        AssertIntact(keep);
        Assert.All(listed, d => Assert.StartsWith(t, d, StringComparison.OrdinalIgnoreCase));
        Assert.All(_deleted.Concat(_disposed), p => Assert.StartsWith(t + @"\", p, StringComparison.OrdinalIgnoreCase));
        // nothing listed or called with a "." or ".." segment that the file system would resolve
        Assert.All(listed.Concat(_deleted).Concat(_disposed), p => Assert.DoesNotContain(p[3..].Split('\\'), s => s is "." or ".."));
        Assert.Empty(_setAttributes);
    }

    // ---------------------------------------------------------------- 7. long paths and root forms

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void OverTwoHundredSixtyCharacters_DottedFolders_AReadOnlyLinkAndItsNeighbour_TheLinkGoes(string how)
    {
        Windows();
        var keep = Outside();
        var t = Path.Combine(_root, "clone");
        var dir = t;
        while (dir.Length < 320) dir = Path.Combine(dir, new string('d', 30) + ". ");
        var link = Path.Combine(dir, "l.");
        FileLink(link, keep);
        Make(Path.Combine(dir, "l"), "plain", readOnly: true);
        Assert.True(link.Length > 260);
        Recorded();

        var left = Run(how, t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        if (how == "empty") Assert.Empty(Directory.EnumerateFileSystemEntries(Raw(t)));
        else Assert.False(Directory.Exists(Raw(t)));
        AssertIntact(keep);
        Assert.Single(_disposed, p => p == link);
        Assert.Single(_disposed, p => p == Path.Combine(dir, "l"));
        Assert.Empty(_setAttributes);
    }

    public static TheoryData<string, string> RootForms()
    {
        var data = new TheoryData<string, string>();
        foreach (var how in new[] { "remove", "empty", "delete" })
            foreach (var form in new[] { "extended", "slashes", "trailing-back", "trailing-forward", "extended-trailing" })
                data.Add(how, form);
        return data;
    }

    private static string Form(string t, string form) => form switch
    {
        "extended" => @"\\?\" + t,
        "extended-trailing" => @"\\?\" + t + @"\",
        "device" => @"\\.\" + t,
        "slashes" => t.Replace('\\', '/'),
        "trailing-back" => t + @"\",
        _ => t + "/",
    };

    [Theory]
    [MemberData(nameof(RootForms))]
    public void TheRootInAnyForm_DottedNeighboursAndAReadOnlyLink_EachByItsOwnName_NothingOutside(string how, string form)
    {
        Windows();
        var keep = Outside();
        var parent = Path.Combine(_root, "parent");
        var t = Path.Combine(parent, "clone");
        Make(Path.Combine(parent, "beside.txt"), "outside bytes", readOnly: true);
        Make(Path.Combine(t, "ro."), "ro.", readOnly: true);
        Make(Path.Combine(t, "ro"), "ro", readOnly: true);
        Directory.CreateDirectory(Raw(Path.Combine(t, ".. ")));
        Make(Path.Combine(t, ".. ", "in"), "in", readOnly: true);
        FileLink(Path.Combine(t, "l."), keep);
        var calls = new List<string>();
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p => { calls.Add(p); TreeRemoval.FileOps.Real.DeleteFile(p); },
            SetAttributes = (p, _) => _setAttributes.Add(p),
            DisposeIgnoringReadOnly = p =>
            {
                calls.Add(p);
                if (p.EndsWith(@"\ro", StringComparison.Ordinal)) throw new IOException("kept by the test (error 32)");
                return TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p);
            },
        };

        var left = Run(how, Form(t, form));

        AssertIntact(Path.Combine(t, "ro"), "ro");
        Assert.False(File.Exists(Raw(Path.Combine(t, "ro."))), "'ro.' was not removed: " + string.Join(" | ", left));
        Assert.False(Path.Exists(Raw(Path.Combine(t, "l."))), "the link 'l.' was not removed: " + string.Join(" | ", left));
        Assert.False(Directory.Exists(Raw(Path.Combine(t, ".. "))), "'.. ' was not removed: " + string.Join(" | ", left));
        Assert.Contains(left, l => l.Contains("kept by the test"));
        AssertIntact(Path.Combine(parent, "beside.txt"));
        AssertIntact(keep);
        Assert.Single(calls, c => c.EndsWith(@"\ro.", StringComparison.Ordinal));
        Assert.Single(calls, c => c.EndsWith(@"\ro", StringComparison.Ordinal));
        Assert.Empty(_setAttributes);
    }

    /// <summary>
    /// FINDING (pinned, no caller passes one today: every root is built from the app's layout): a root given as a \\.\
    /// device path is kept as it is by WindowsDelete.Extended, and Win32 still normalises a \\.\ path, so the call made for
    /// "ro." reaches "ro". When Extended turns \\.\ into \\?\ (or refuses it), flip the two asserts.
    /// </summary>
    [Fact]
    public void Finding_TheRootAsADevicePath_TheCallForADottedNameReachesItsNeighbour()
    {
        Windows();
        var t = Path.Combine(_root, "clone");
        Make(Path.Combine(t, "ro."), "ro.", readOnly: true);
        Make(Path.Combine(t, "ro"), "ro", readOnly: true);
        var calls = new List<string>();
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p => { calls.Add(p); TreeRemoval.FileOps.Real.DeleteFile(p); },
            SetAttributes = (p, _) => _setAttributes.Add(p),
            DisposeIgnoringReadOnly = p =>
            {
                calls.Add(p);
                if (p.EndsWith(@"\ro", StringComparison.Ordinal)) throw new IOException("kept by the test (error 32)");
                return TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p);
            },
        };

        var left = Run("remove", @"\\.\" + t);

        Assert.False(File.Exists(Raw(Path.Combine(t, "ro"))), "fixed? the call for 'ro.' no longer reaches 'ro': flip this finding");
        Assert.True(File.Exists(Raw(Path.Combine(t, "ro."))), "fixed? 'ro.' went by its own call: flip this finding");
        Assert.NotEmpty(left);
        Assert.Empty(_setAttributes);
    }

    /// <summary>
    /// A real UNC root (\\localhost\C$). Over SMB the handle delete with IGNORE_READONLY_ATTRIBUTE is
    /// unsupported (the redirector does not take FileDispositionInfoEx) and no attribute-free route exists, so "ro." (one
    /// name) goes by the documented fallback: ReadOnly cleared on "ro." itself, then deleted by "ro.". The SetAttributes
    /// recorder therefore makes the real call (it was a no-op, so the fallback's File.Delete met a still read-only file:
    /// "Access to the path '\\?\UNC\...\ro.' is denied"), and the attribute call is allowed only for "ro." and only after
    /// its handle delete came back unsupported (guarded inside the callback, before the real call: a wrong name, a second
    /// call or one before that result throws InvalidOperationException, which the walk does not catch); the real delete
    /// likewise only for "ro.", once, after its attribute call. "ro" is refused by the test (error 32 injected) and keeps ReadOnly and bytes.
    /// </summary>
    [Fact]
    public void Real_AUncRoot_DottedNeighbours_EachByItsOwnName()
    {
        Windows();
        var parent = Path.Combine(_root, "parent");
        var t = Path.Combine(parent, "clone");
        Make(Path.Combine(t, "ro."), "ro.", readOnly: true);
        Make(Path.Combine(t, "ro"), "ro", readOnly: true);
        var unc = @"\\localhost\" + t[0] + "$" + t[2..];
        try { if (!Directory.Exists(unc)) Assert.Skip("the administrative share \\\\localhost\\" + t[0] + "$ is not reachable here"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Assert.Skip("the administrative share is refused here: " + e.Message); }
        var calls = new List<string>();
        var results = new Dictionary<string, TreeRemoval.DisposeResult>();
        var deletes = 0;
        // Each guard runs BEFORE the real call: a call on any other name, or out of order, throws and never reaches the share.
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p =>
            {
                var order = $"delete call {deletes + 1} on '{p}' after attribute calls [{string.Join(", ", _setAttributes)}]";
                if (!p.EndsWith(@"\ro.", StringComparison.Ordinal) || deletes > 0 || _setAttributes.Count != 1 || !string.Equals(_setAttributes[0], p, StringComparison.Ordinal))
                    throw new InvalidOperationException("refused by the test, the real delete was not made: " + order);
                deletes++;
                calls.Add(p);
                TreeRemoval.FileOps.Real.DeleteFile(p);
            },
            SetAttributes = (p, a) =>
            {
                var order = $"attribute call {_setAttributes.Count + 1} on '{p}' with handle results [{string.Join(", ", results.Select(r => $"{r.Key}={r.Value}"))}]";
                if (!p.EndsWith(@"\ro.", StringComparison.Ordinal) || _setAttributes.Count > 0
                    || !results.TryGetValue(p, out var r) || r.Deleted || r.LinkCount != 1)
                    throw new InvalidOperationException("refused by the test, the real attribute call was not made: " + order);
                calls.Add(p);
                _setAttributes.Add(p);
                TreeRemoval.FileOps.Real.SetAttributes(p, a);
            },
            DisposeIgnoringReadOnly = p =>
            {
                calls.Add(p);
                if (p.EndsWith(@"\ro", StringComparison.Ordinal)) throw new IOException("kept (error 32)");
                var r = TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p);
                results[p] = r;
                return r;
            },
        };

        var left = Run("remove", unc);

        AssertIntact(Path.Combine(t, "ro"), "ro");
        Assert.False(File.Exists(Raw(Path.Combine(t, "ro."))), string.Join(" | ", left));
        Assert.All(calls, c => Assert.StartsWith(@"\\localhost\", c, StringComparison.OrdinalIgnoreCase));
        Assert.All(calls, c => Assert.True(c.EndsWith(@"\ro.", StringComparison.Ordinal) || c.EndsWith(@"\ro", StringComparison.Ordinal), c));
        Assert.Single(left, l => l.EndsWith(@"\ro: kept (error 32)", StringComparison.Ordinal));
        var dotted = Assert.Single(results);
        Assert.EndsWith(@"\ro.", dotted.Key, StringComparison.Ordinal);
        if (dotted.Value.Deleted) Assert.Empty(_setAttributes);
        else Assert.Equal([dotted.Key], _setAttributes);
    }

    // ---------------------------------------------------------------- the caller left open: TeamDocuments.Delete of a listed dotted name

    /// <summary>
    /// The documents list shows a name ending in a dot or a space as it is ("notes.", "plan "): an agent can write one in
    /// the team's documents. Deleting that listed entry must remove it, never its neighbour without the dot or space.
    /// </summary>
    [Theory]
    [InlineData("notes.", "notes", false, "listed")]
    [InlineData("notes.", "notes", false, "name")]
    [InlineData("notes.", "notes", true, "listed")]
    [InlineData("notes.", "notes", true, "name")]
    [InlineData("plan ", "plan", false, "listed")]
    [InlineData("plan ", "plan", false, "name")]
    [InlineData("plans.", "plans", true, "name")]
    public void TeamDocumentsDelete_OfAListedNameEndingInADotOrSpace_NeverRemovesItsNeighbour(string odd, string plain, bool folders, string asking)
    {
        Windows();
        using var db = new Yawble.Core.Tests.Bus.TempDb();
        var docs = new Yawble.Core.Teams.TeamDocuments(new Yawble.Core.Teams.TeamRepos(db.Dir, db.ConnectionString));
        var root = docs.Root("Alpha");
        if (folders)
        {
            Make(Path.Combine(root, odd, "in.md"), "odd", readOnly: false);
            Make(Path.Combine(root, plain, "in.md"), "plain", readOnly: false);
        }
        else
        {
            Make(Path.Combine(root, odd), "odd", readOnly: false);
            Make(Path.Combine(root, plain), "plain", readOnly: false);
        }
        // The list shows the entry by its own name; the path it gives for it is what the app sends back to delete it.
        var entry = docs.List("Alpha", null)["entries"]!.AsArray().Single(e => (string)e!["name"]! == odd)!;
        var plainPath = folders ? Path.Combine(root, plain, "in.md") : Path.Combine(root, plain);

        var asked = asking == "listed" ? (string)entry["path"]! : odd;

        try { docs.Delete("Alpha", asked); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Yawble.Core.Teams.DocumentsException) { }

        Assert.True(File.Exists(plainPath), $"deleting the listed '{odd}' (asked as '{asked}') removed its neighbour '{plain}'");
        Assert.Equal("plain", File.ReadAllText(plainPath));
    }

    // ---------------------------------------------------------------- 8. Extended: anything not as walked is made full first

    [Theory]
    [InlineData(@"C:\a\b\..")]
    [InlineData(@"C:\a\b\..\")]
    [InlineData(@"C:\a\.\b\")]
    [InlineData(@"C:\a\b\.")]
    [InlineData(@"C:\a/..\b")]
    [InlineData(@"C:a\b")]
    [InlineData(@"..\b")]
    [InlineData(@".\b.")]
    [InlineData(@"\a\b")]
    [InlineData(@"\\server\share\.\b")]
    [InlineData(@"\\server\share\x\..\..\b")]
    public void Extended_APathNotAsWalked_IsMadeFullFirst_NeverALiteralDotSegment(string path)
    {
        Windows();
        var extended = WindowsDelete.Extended(path);
        var full = Path.GetFullPath(path);
        var expected = full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
        Assert.Equal(expected, extended);
        Assert.DoesNotContain(extended[4..].Split('\\'), s => s is "." or "..");
    }
}
