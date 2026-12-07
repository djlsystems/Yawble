using System.Runtime.InteropServices;
using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// The verify of the tree removal that never changes a file's attributes or mode (a hard link inside the tree shares them
/// with a file outside). Bypass inputs, up front:
/// <list type="bullet">
/// <item>real hard links (5 deep, two to one file, for Remove, Empty, Delete and TeamDocuments.Delete of the folder and of
/// the file itself), skipped only where the file system refuses them (error 5): they must run on a real Windows host;</item>
/// <item>through the seam: the handle failing to open (error 5) or failing with an error other than 87/50/1 (32, 2) is
/// reported, never a fallback that clears ReadOnly; a fallback link count of 3 or 0 is left and reported; a count of 1 is
/// cleared and deleted;</item>
/// <item>real: a read-only file held open without delete sharing (sharing violation, error 32) is reported and keeps
/// ReadOnly; the handle opens the name itself (OPEN_REPARSE_POINT): a read-only junction given to the handle delete is
/// removed itself and what is behind it stays; a real read-only file symbolic link inside the tree (skipped where
/// refused);</item>
/// <item>a read-only FOLDER inside the tree and a read-only file directly at the root, and the root itself read-only:
/// removed or reported, never a hang;</item>
/// <item>paths: a read-only file at a path over 260 characters, names ending in a dot or a space, the root given with a
/// trailing slash or backslash;</item>
/// <item>off Windows (seam): no attribute or mode call for any file, in a tree of read-only, hidden and system files and
/// folders;</item>
/// <item>TeamDocuments.Delete: an IOException (or UnauthorizedAccessException, which every caller also catches) naming
/// what is left, for a folder and for a file.</item>
/// </list>
/// Everything is under TestTemp.
/// </summary>
public sealed class TreeRemovalHardLinkVerifyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("tree-removal-966-").FullName;
    private readonly Dictionary<string, string> _hardLinks = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _setAttributes = [];
    private readonly List<string> _disposed = [];
    private readonly List<string> _deleted = [];
    private readonly List<string> _realLinks = [];

    public void Dispose()
    {
        TreeRemoval.Files.Value = null;
        TreeRemoval.Listing.Value = null;
        PathLinks.SeenAsLink.Value = null;
        foreach (var l in _realLinks)
        {
            try { if (Directory.Exists(l)) Directory.Delete(l); else if (File.Exists(l)) File.Delete(l); } catch (Exception) { }
        }
        try { Normalise(_root); } catch (Exception) { }
        try { Directory.Delete(Long(_root), recursive: true); } catch (Exception) { }
    }

    /// <summary>
    /// The \\?\ form on Windows (long paths, names ending in a dot or a space); Linux and macOS have no such prefix, and
    /// there it would make a relative path that names nothing.
    /// </summary>
    private static string Long(string path) => OperatingSystem.IsWindows() ? @"\\?\" + path : path;

    private static void Normalise(string dir)
    {
        if (!Directory.Exists(dir)) return;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        foreach (var e in Directory.EnumerateFileSystemEntries(Long(dir), "*", opts))
            try { File.SetAttributes(e, File.GetAttributes(e) & ~FileAttributes.ReadOnly); } catch (Exception) { }
    }

    // ---------------------------------------------------------------- helpers

    private static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static void ReadOnlyFile(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetAttributes(path, FileAttributes.ReadOnly);
    }

    private string Outside()
    {
        var keep = Path.Combine(_root, "outside", "keep.txt");
        ReadOnlyFile(keep, "outside bytes");
        return keep;
    }

    private static void AssertOutsideIntact(string keep)
    {
        Assert.True(File.Exists(keep), "the file outside was deleted: " + keep);
        Assert.Equal("outside bytes", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute of the file outside was changed: " + keep);
    }

    /// <summary>
    /// A file in a read-only folder: on Windows the folder's ReadOnly does not stop the delete, so the file goes. On Linux
    /// and macOS a read-only folder (no write bit) refuses the unlink and the removal changes no mode there, so the file
    /// may stay, but then it is reported. Either way the file is never left silently.
    /// </summary>
    private static void AssertGoneOnWindows_ReportedElsewhere(string file, List<string> left, string message)
    {
        if (OperatingSystem.IsWindows()) Assert.False(File.Exists(file), message);
        else Assert.True(!File.Exists(file) || left.Any(l => l.Contains(Path.GetFileName(file), StringComparison.Ordinal)),
            message + " without being reported: " + string.Join(" | ", left));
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

    /// <summary>
    /// Runs <paramref name="action"/> with a time limit: a removal must never hang. What the action throws (a failed
    /// assertion, a skip) comes out as itself, never wrapped in an AggregateException.
    /// </summary>
    private static T NoHang<T>(Func<T> action)
    {
        var flowing = TreeRemoval.Files.Value;
        var task = Task.Run(() => { TreeRemoval.Files.Value = flowing; return action(); });
        Assert.True(((IAsyncResult)task).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(30)), "the removal did not finish in 30 seconds");
        return task.GetAwaiter().GetResult();
    }

    /// <summary>The real calls, recorded: an attribute change on a FILE is a failure of this card.</summary>
    private void Recorded() => TreeRemoval.Files.Value = new TreeRemoval.FileOps
    {
        Windows = TreeRemoval.FileOps.Real.Windows,
        // Through the real calls (which make the \\?\ form): a plain File.Delete("x\ro.") would reach "x\ro".
        DeleteFile = p => { lock (_deleted) _deleted.Add(p); TreeRemoval.FileOps.Real.DeleteFile(p); },
        SetAttributes = (p, a) => { lock (_setAttributes) _setAttributes.Add(p); TreeRemoval.FileOps.Real.SetAttributes(p, a); },
        DisposeIgnoringReadOnly = p => { lock (_disposed) _disposed.Add(p); return TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p); },
    };

    /// <summary>The model of a shared inode as in TreeRemovalHardLinkTests, with failure modes added.</summary>
    private void Fake(string mode, int? linkCount = null) => TreeRemoval.Files.Value = new TreeRemoval.FileOps
    {
        Windows = mode != "posix",
        DeleteFile = p =>
        {
            _deleted.Add(p);
            if (mode != "posix" && File.GetAttributes(p).HasFlag(FileAttributes.ReadOnly)) throw new UnauthorizedAccessException($"Access to the path '{p}' is denied.");
            File.SetAttributes(p, FileAttributes.Normal);
            File.Delete(p);
        },
        SetAttributes = (p, a) =>
        {
            _setAttributes.Add(p);
            if (mode == "posix") Assert.Fail("an attribute or mode was changed outside Windows: " + p);
            File.SetAttributes(p, a);
            if (_hardLinks.TryGetValue(p, out var outside)) File.SetAttributes(outside, a);
        },
        DisposeIgnoringReadOnly = p =>
        {
            _disposed.Add(p);
            switch (mode)
            {
                case "posix": Assert.Fail("the Windows handle delete was used outside Windows: " + p); break;
                case "open-denied": throw new UnauthorizedAccessException("cannot delete: Access is denied. (error 5)");
                case "sharing": throw new IOException("cannot delete: The process cannot access the file because it is being used by another process. (error 32)");
                case "not-found": throw new IOException("cannot delete: The system cannot find the file specified. (error 2)");
                case "fallback": return new TreeRemoval.DisposeResult(false, linkCount ?? (_hardLinks.ContainsKey(p) ? 2 : 1));
            }
            File.SetAttributes(p, FileAttributes.Normal);
            File.Delete(p);
            return new TreeRemoval.DisposeResult(true, 0);
        },
    };

    private string HardLinkFake(string name, string outside)
    {
        ReadOnlyFile(name, File.ReadAllText(outside));
        _hardLinks[name] = outside;
        return name;
    }

    // ---------------------------------------------------------------- 1. real hard links (skipped only where refused)

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    [DllImport("libc", SetLastError = true, EntryPoint = "link")]
    private static extern int PosixLink(string existing, string link);

    private static void RealHardLink(string link, string existing)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (OperatingSystem.IsWindows() ? CreateHardLinkW(link, existing, 0) : PosixLink(existing, link) == 0) return;
        var error = Marshal.GetLastPInvokeError();
        if (OperatingSystem.IsWindows() ? error == 5 : error is 1 or 13)
            Assert.Skip($"this file system refuses hard links here (error {error}); must run on a real Windows host");
        Assert.Fail($"making the hard link failed with error {error}, which is not a refusal");
    }

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    [InlineData("docs-folder")]
    [InlineData("docs-file")]
    public void Real_HardLinksFiveDeepAndTwoToOneFile_TheFileOutsideKeepsReadOnlyAndBytes(string how)
    {
        using var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        var t = how.StartsWith("docs", StringComparison.Ordinal) ? Path.Combine(docs.Root("Alpha"), "specs") : Path.Combine(_root, "clone");
        ReadOnlyFile(Path.Combine(t, ".git", "objects", "ab", "cdef"), "object");
        var keep = Outside();
        var deep = Path.Combine(t, "a", "b", "c", "d", "e", "hard.txt");
        RealHardLink(deep, keep);
        RealHardLink(Path.Combine(t, "second.txt"), keep);
        Assert.Equal(3, TestFiles.LinkCount(keep));
        Recorded();

        var left = new List<string>();
        switch (how)
        {
            case "docs-folder":
                try { docs.Delete("Alpha", "specs"); } catch (IOException e) { left.Add(e.Message); }
                break;
            case "docs-file":
                try { docs.Delete("Alpha", "specs/a/b/c/d/e/hard.txt"); } catch (IOException e) { left.Add(e.Message); }
                break;
            default: left = Run(how, t); break;
        }

        AssertOutsideIntact(keep);
        Assert.Empty(_setAttributes);
        Assert.Empty(left);
        Assert.False(File.Exists(deep));
    }

    // ---------------------------------------------------------------- 2. failures of the handle never fall back to clearing

    [Theory]
    [InlineData("open-denied", "remove")]
    [InlineData("open-denied", "empty")]
    [InlineData("open-denied", "delete")]
    [InlineData("sharing", "remove")]
    [InlineData("sharing", "delete")]
    [InlineData("not-found", "remove")]
    public void TheHandleFailing_OrAnErrorOtherThan87_50_1_IsReported_NeverAFallbackThatClears(string mode, string how)
    {
        var t = Path.Combine(_root, "clone");
        var keep = Outside();
        var link = HardLinkFake(Path.Combine(t, "a", "b", "c", "d", "e", "hard.txt"), keep);
        File.WriteAllText(Path.Combine(t, "plain.txt"), "p");
        Fake(mode);

        var left = Run(how, t);

        AssertOutsideIntact(keep);
        Assert.Empty(_setAttributes);
        Assert.DoesNotContain(_deleted, p => Same(p, link));
        Assert.True(File.Exists(link));
        Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReadOnly));
        Assert.Contains(left, l => l.Contains("hard.txt", StringComparison.OrdinalIgnoreCase) && l.Contains("cannot delete", StringComparison.Ordinal));
        Assert.True(Directory.Exists(Path.GetDirectoryName(link)), "the folder holding the left file was removed");
        Assert.False(File.Exists(Path.Combine(t, "plain.txt")), "the rest did not go on");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(0)]
    public void TheFallbackLinkCount_OneClearsAndDeletes_AnyOtherIsLeftAndReported(int count)
    {
        var t = Path.Combine(_root, "clone");
        var file = Path.Combine(t, "x", "y", "ro.txt");
        ReadOnlyFile(file, "ro");
        Fake("fallback", count);

        var left = Run("remove", t);

        if (count == 1)
        {
            Assert.Empty(left);
            Assert.True(Same(Assert.Single(_setAttributes), file));
            Assert.False(Directory.Exists(t));
        }
        else
        {
            Assert.Empty(_setAttributes);
            Assert.True(File.Exists(file));
            Assert.True(File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
            Assert.Contains(left, l => l.Contains("ro.txt", StringComparison.Ordinal) && l.Contains($"{count} names", StringComparison.Ordinal));
            Assert.True(Directory.Exists(Path.Combine(t, "x", "y")));
        }
    }

    [Fact]
    public void TeamDocumentsDeleteOfAFile_TheHandleFailing_ThrowsAndNothingIsCleared()
    {
        using var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        var keep = Outside();
        var link = HardLinkFake(Path.Combine(docs.Root("Alpha"), "hard.txt"), keep);
        Fake("sharing");

        var e = Assert.ThrowsAny<IOException>(() => docs.Delete("Alpha", "hard.txt"));
        Assert.Contains("error 32", e.Message, StringComparison.Ordinal);
        AssertOutsideIntact(keep);
        Assert.True(File.Exists(link));
        Assert.Empty(_setAttributes);
    }

    // ---------------------------------------------------------------- 2 (real): a sharing violation keeps ReadOnly

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Real_AFileHeldOpenWithoutDeleteSharing_IsReported_KeepsItsAttribute(bool readOnly)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows sharing modes");
        var t = Path.Combine(_root, "clone");
        var file = Path.Combine(t, "a", "held.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "held");
        if (readOnly) File.SetAttributes(file, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(t, "plain.txt"), "p");
        Recorded();

        List<string> left;
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            left = NoHang(() => Run("remove", t));

        Assert.Empty(_setAttributes);
        Assert.True(File.Exists(file));
        Assert.Equal("held", File.ReadAllText(file));
        Assert.Equal(readOnly, File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly));
        Assert.Contains(left, l => l.Contains("held.txt", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(t, "plain.txt")));
    }

    // ---------------------------------------------------------------- 3. OPEN_REPARSE_POINT: the name itself, never its target

    [Fact]
    public void Real_TheHandleDelete_GivenAReadOnlyJunction_RemovesTheJunctionItself_WhatIsBehindStays()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("the handle delete is Windows only");
        var behind = Path.Combine(_root, "behind");
        ReadOnlyFile(Path.Combine(behind, "keep.txt"), "outside bytes");
        var link = Path.Combine(_root, "clone", "j");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (!OperatingSystem.IsWindows() || !TestFiles.TryCreateJunction(link, behind)) Assert.Skip("this file system refuses junctions here; run on a real host");
        _realLinks.Add(link);
        File.SetAttributes(link, File.GetAttributes(link) | FileAttributes.ReadOnly);

        var result = TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(link);

        Assert.True(result.Deleted);
        Assert.False(Directory.Exists(link) || File.Exists(link), "the junction itself is still there");
        AssertOutsideIntact(Path.Combine(behind, "keep.txt"));
        Assert.True(Directory.Exists(behind));
    }

    [Fact]
    public void Real_AReadOnlyFileSymbolicLinkInTheTree_IsRemovedItself_TheTargetKeepsReadOnlyAndBytes()
    {
        var keep = Outside();
        var t = Path.Combine(_root, "clone");
        var link = Path.Combine(t, "a", "b", "s.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try { File.CreateSymbolicLink(link, keep); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Assert.Skip("this machine cannot make a file symbolic link here (Windows: developer mode or the privilege): " + e.Message);
        }
        _realLinks.Add(link);
        if (OperatingSystem.IsWindows()) File.SetAttributes(link, File.GetAttributes(link) | FileAttributes.ReadOnly);
        Recorded();

        var left = Run("remove", t);

        Assert.True(left.Count == 0, string.Join(" | ", left));
        Assert.False(Path.Exists(link));
        AssertOutsideIntact(keep);
        Assert.True(_setAttributes.Count == 0, string.Join(" | ", _setAttributes));
    }

    // ---------------------------------------------------------------- 4. read-only folders, a read-only file at the root

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void Real_AReadOnlyFolderInTheTree_AndAReadOnlyFileAtTheRoot_AreRemovedOrReported_NeverAHang(string how)
    {
        var t = Path.Combine(_root, "clone");
        var roDir = Path.Combine(t, "a", "ro-dir");
        ReadOnlyFile(Path.Combine(roDir, "inner.txt"), "inner");
        Directory.CreateDirectory(Path.Combine(roDir, "empty-ro"));
        File.SetAttributes(Path.Combine(roDir, "empty-ro"), FileAttributes.Directory | FileAttributes.ReadOnly);
        File.SetAttributes(roDir, FileAttributes.Directory | FileAttributes.ReadOnly);
        ReadOnlyFile(Path.Combine(t, "root-ro.txt"), "root");
        Recorded();

        var left = NoHang(() => Run(how, t));

        Assert.Empty(_setAttributes);
        Assert.False(File.Exists(Path.Combine(t, "root-ro.txt")), "a read-only file at the root was left");
        AssertGoneOnWindows_ReportedElsewhere(Path.Combine(roDir, "inner.txt"), left, "a read-only file in a read-only folder was left");
        foreach (var dir in new[] { Path.Combine(roDir, "empty-ro"), roDir })
            Assert.True(!Directory.Exists(dir) || left.Any(l => l.Contains(dir, StringComparison.OrdinalIgnoreCase)),
                "a read-only folder was left without being reported: " + dir);
        if (how == "empty") Assert.True(Directory.Exists(t));
        else Assert.True(!Directory.Exists(t) || left.Count > 0, "the root was left without a report");
    }

    [Fact]
    public void Real_TheRootItselfReadOnly_IsRemovedOrReported()
    {
        var t = Path.Combine(_root, "clone");
        ReadOnlyFile(Path.Combine(t, "f.txt"), "f");
        File.SetAttributes(t, FileAttributes.Directory | FileAttributes.ReadOnly);
        Recorded();

        var left = NoHang(() => Run("remove", t));

        Assert.Empty(_setAttributes);
        AssertGoneOnWindows_ReportedElsewhere(Path.Combine(t, "f.txt"), left, "a file in the read-only root was left");
        Assert.True(!Directory.Exists(t) || left.Any(l => l.Contains(t, StringComparison.OrdinalIgnoreCase)), "the read-only root was left without a report");
    }

    [Fact]
    public void Real_DeleteFile_OfAReadOnlyFileGivenDirectly_Goes_NoAttributeCall()
    {
        var file = Path.Combine(_root, "ro.txt");
        ReadOnlyFile(file, "ro");
        Recorded();

        TreeRemoval.DeleteFile(file);

        Assert.False(File.Exists(file));
        Assert.Empty(_setAttributes);
    }

    // ---------------------------------------------------------------- 5. paths

    [Theory]
    [InlineData("remove")]
    [InlineData("delete")]
    public void Real_AReadOnlyFileOver260Characters_IsRemoved(string how)
    {
        var t = Path.Combine(_root, "clone");
        var dir = t;
        while (dir.Length < 300) dir = Path.Combine(dir, new string('d', 40));
        var file = Path.Combine(dir, new string('f', 30) + ".txt");
        Assert.True(file.Length > 260);
        ReadOnlyFile(file, "long");
        Recorded();

        var left = NoHang(() => Run(how, t));

        Assert.Empty(left);
        Assert.Empty(_setAttributes);
        Assert.False(Directory.Exists(t));
        if (OperatingSystem.IsWindows()) Assert.Contains(_disposed, p => p.Length > 260);
    }

    [Fact]
    public void Real_NamesEndingInADotOrASpace_AreRemovedOrReported()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("trailing dots and spaces are a Windows path rule");
        var t = Path.Combine(_root, "clone");
        Directory.CreateDirectory(t);
        string Raw(string name) => @"\\?\" + Path.Combine(t, name);
        foreach (var name in new[] { "ro.", "sp ", "plain." })
            File.WriteAllText(Raw(name), name);
        File.SetAttributes(Raw("ro."), FileAttributes.ReadOnly);
        File.SetAttributes(Raw("sp "), FileAttributes.ReadOnly);
        Recorded();

        var left = NoHang(() => Run("empty", t));

        Assert.Empty(_setAttributes);
        foreach (var name in new[] { "ro.", "sp ", "plain." })
            Assert.True(!File.Exists(Raw(name)) || left.Any(l => l.Contains(name.TrimEnd('.', ' '), StringComparison.Ordinal)),
                $"'{name}' was left without being reported");
    }

    /// <summary>
    /// "ro." beside "ro" in the tree, both of the same kind (read-only: the handle delete; writable: File.Delete). The seam
    /// refuses every call made with the name "ro" itself, so "ro" can only go if a call for "ro." reached it. Win32 path
    /// normalisation drops a trailing dot: a call for "ro." must never delete "ro" instead. Fixed: every call is
    /// made with the \\?\ form, so each name goes by its own call and the root ends empty and is removed.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Fixed_ANameEndingInADot_ItsNeighbourWithoutTheDotIsNeverTakenInstead_InsideTheTree(bool readOnly)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("trailing dots are a Windows path rule");
        var t = Path.Combine(_root, "clone");
        Directory.CreateDirectory(t);
        var dotted = @"\\?\" + Path.Combine(t, "ro.");
        File.WriteAllText(dotted, "dotted");
        var neighbour = Path.Combine(t, "ro");
        File.WriteAllText(neighbour, "outside bytes");
        if (readOnly)
        {
            File.SetAttributes(dotted, FileAttributes.ReadOnly);
            File.SetAttributes(neighbour, FileAttributes.ReadOnly);
        }
        static bool IsNeighbour(string p) => p.EndsWith(Path.DirectorySeparatorChar + "ro", StringComparison.Ordinal);
        var calls = new List<string>();
        var keepNeighbour = true;
        TreeRemoval.Files.Value = new TreeRemoval.FileOps
        {
            Windows = true,
            DeleteFile = p =>
            {
                calls.Add(p);
                if (IsNeighbour(p) && keepNeighbour) throw new IOException("kept by the test");
                TreeRemoval.FileOps.Real.DeleteFile(p);
            },
            SetAttributes = (p, a) => { _setAttributes.Add(p); File.SetAttributes(p, a); },
            DisposeIgnoringReadOnly = p =>
            {
                calls.Add(p);
                if (IsNeighbour(p) && keepNeighbour) throw new IOException("cannot delete: kept by the test (error 32)");
                return TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly(p);
            },
        };

        // First the call for "ro" is refused: the call for "ro." must still take "ro." and never "ro".
        var left = Run("remove", t);

        Assert.True(File.Exists(neighbour), "the call for 'ro.' took 'ro' instead");
        Assert.Equal("outside bytes", File.ReadAllText(neighbour));
        Assert.False(File.Exists(dotted), "'ro.' was not removed by its own name: " + string.Join(" | ", left));
        Assert.Contains(left, l => l.Contains(neighbour, StringComparison.OrdinalIgnoreCase) && l.Contains("kept by the test"));
        Assert.Single(calls, p => p.EndsWith(@"\ro.", StringComparison.Ordinal));

        // Then nothing is refused: both names went, each by its own call, and the root ends empty and is removed.
        keepNeighbour = false;
        left = Run("remove", t);

        Assert.Empty(left);
        Assert.False(File.Exists(neighbour));
        Assert.False(Directory.Exists(t));
        Assert.Equal(2, calls.Count(IsNeighbour));
        Assert.Empty(_setAttributes);
    }

    /// <summary>
    /// A name made only of dots and spaces (".. ", "... ") inside the tree: Win32 path normalisation (GetFullPath) turns
    /// "tree\.. " into the tree's PARENT. A folder or a read-only file with such a name must never make the removal list,
    /// change or delete anything beside the tree.
    /// </summary>
    [Theory]
    [InlineData(".. ", true)]
    [InlineData(".. ", false)]
    [InlineData("... ", true)]
    [InlineData("... ", false)]
    public void Real_ANameOfDotsAndSpaces_NeverReachesBesideTheTree(string name, bool folder)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("trailing dots and spaces are a Windows path rule");
        var parent = Path.Combine(_root, "parent");
        var t = Path.Combine(parent, "clone");
        var sibling = Path.Combine(parent, "sibling", "keep.txt");
        ReadOnlyFile(sibling, "outside bytes");
        File.WriteAllText(Path.Combine(parent, "beside.txt"), "outside bytes");
        Directory.CreateDirectory(t);
        var raw = @"\\?\" + Path.Combine(t, name);
        try
        {
            if (folder)
            {
                Directory.CreateDirectory(raw);
                File.WriteAllText(raw + @"\inner.txt", "inner");
            }
            else
            {
                File.WriteAllText(raw, "odd");
                File.SetAttributes(raw, FileAttributes.ReadOnly);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Assert.Skip($"this file system refuses the name '{name}': {e.Message}");
        }
        var listed = new List<string>();
        TreeRemoval.Listing.Value = d => { lock (listed) listed.Add(d); };
        Recorded();

        var left = NoHang(() => Run("remove", t));

        AssertOutsideIntact(sibling);
        Assert.Equal("outside bytes", File.ReadAllText(Path.Combine(parent, "beside.txt")));
        Assert.Empty(_setAttributes);
        // Compared as listed: Path.GetFullPath would itself turn the tree's own "clone\.. " into the parent.
        Assert.DoesNotContain(listed, d => string.Equals(Path.TrimEndingDirectorySeparator(d), parent, StringComparison.OrdinalIgnoreCase));
        Assert.All(listed, d => Assert.StartsWith(t, d, StringComparison.OrdinalIgnoreCase));
        Assert.Empty(left);
        Assert.False(Directory.Exists(t));
    }

    [Theory]
    [InlineData("remove", "\\")]
    [InlineData("remove", "/")]
    [InlineData("empty", "\\")]
    [InlineData("empty", "/")]
    [InlineData("delete", "\\")]
    [InlineData("delete", "/")]
    public void Real_TheRootWithATrailingSeparator_ReadOnlyFilesGo(string how, string suffix)
    {
        Assert.SkipWhen(suffix == "\\" && !OperatingSystem.IsWindows(),
            "a backslash is a file-name character on Linux and macOS, not a separator");
        var t = Path.Combine(_root, "clone");
        ReadOnlyFile(Path.Combine(t, ".git", "objects", "ab", "cdef"), "object");
        ReadOnlyFile(Path.Combine(t, "top.txt"), "top");
        Recorded();

        var left = Run(how, t + suffix);

        Assert.Empty(left);
        Assert.Empty(_setAttributes);
        if (how == "empty") Assert.Empty(Directory.EnumerateFileSystemEntries(t));
        else Assert.False(Directory.Exists(t));
    }

    // ---------------------------------------------------------------- 6. off Windows

    [Theory]
    [InlineData("remove")]
    [InlineData("empty")]
    [InlineData("delete")]
    public void OffWindows_ReadOnlyFoldersAndHiddenSystemFiles_NoAttributeCall_AllRemoved(string how)
    {
        var t = Path.Combine(_root, "clone");
        var keep = Outside();
        HardLinkFake(Path.Combine(t, "a", "b", "c", "d", "e", "hard.txt"), keep);
        ReadOnlyFile(Path.Combine(t, "ro-dir", "inner.txt"), "inner");
        File.WriteAllText(Path.Combine(t, "hs.txt"), "hs");
        File.SetAttributes(Path.Combine(t, "hs.txt"), FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly);
        ReadOnlyFile(Path.Combine(t, "root-ro.txt"), "root");
        Fake("posix");

        var left = Run(how, t);

        Assert.Empty(left);
        Assert.Empty(_setAttributes);
        Assert.Empty(_disposed);
        Assert.Equal(4, _deleted.Count);
        AssertOutsideIntact(keep);
    }

    // ---------------------------------------------------------------- 7. TeamDocuments.Delete still throws, naming what is left

    [Fact]
    public void Real_TeamDocumentsDelete_OfAFolderWithAHeldFile_ThrowsIOExceptionNamingIt_TheRestGoes()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows sharing modes");
        using var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        var root = docs.Root("Alpha");
        var held = Path.Combine(root, "specs", "held.md");
        ReadOnlyFile(held, "held");
        File.WriteAllText(Path.Combine(root, "specs", "other.md"), "o");

        IOException e;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            e = Assert.ThrowsAny<IOException>(() => docs.Delete("Alpha", "specs"));

        Assert.Contains("held.md", e.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(held));
        Assert.True(File.GetAttributes(held).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.Exists(Path.Combine(root, "specs", "other.md")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Real_TeamDocumentsDelete_OfAHeldFile_ThrowsWhatEveryCallerCatches(bool readOnly)
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows sharing modes");
        using var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        var held = Path.Combine(docs.Root("Alpha"), "held.md");
        Directory.CreateDirectory(Path.GetDirectoryName(held)!);
        File.WriteAllText(held, "held");
        if (readOnly) File.SetAttributes(held, FileAttributes.ReadOnly);

        Exception e;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            e = Assert.ThrowsAny<Exception>(() => docs.Delete("Alpha", "held.md"));

        Assert.True(e is IOException or UnauthorizedAccessException, "DocRoutes and UiRpc catch only IOException and UnauthorizedAccessException, got " + e.GetType());
        Assert.True(File.Exists(held));
        Assert.Equal(readOnly, File.GetAttributes(held).HasFlag(FileAttributes.ReadOnly));
    }
}
