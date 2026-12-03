using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The team's documents check containment by the text alone. Inputs the
/// fix's own list does not name: \\?\, \\.\ and \??\ prefixes (backslashes or forward slashes), names of only dots or
/// spaces, a dotted or spaced intermediate folder beside the plain one, a linked folder (also one named "ln." beside
/// "ln"), a path beyond 260 characters, mixed separators with "..", the new names "notes." / "notes " onto a neighbour
/// "notes", and a \\?\ path with ".." given straight to TreeRemoval and HostWrites. A file outside the documents folder
/// (and the folder's parent) must never be read, written or removed.
/// </summary>
public sealed class TeamDocumentsExactNamesVerifyTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly TeamDocuments _docs;
    private readonly string _root;
    private readonly string _parent;
    private readonly string _outside;

    public TeamDocumentsExactNamesVerifyTests()
    {
        _docs = new TeamDocuments(new TeamRepos(_db.Dir, _db.ConnectionString));
        _root = _docs.Root("Alpha");
        _parent = Path.GetDirectoryName(_root)!;
        _outside = Path.Combine(_parent, "outside.md");
        File.WriteAllText(_outside, "outside");
        File.WriteAllText(Path.Combine(_root, "x"), "inside");
    }

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        foreach (var d in Directory.EnumerateDirectories(Raw(_db.Dir), "*", SearchOption.AllDirectories).Reverse())
            if (new DirectoryInfo(d).LinkTarget is not null) Directory.Delete(d);
        _db.Dispose();
    }

    private static void Windows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("a name ending in a dot or a space and the \\\\?\\ form are Windows rules");
    }

    private static string Raw(string path) => OperatingSystem.IsWindows() && !path.StartsWith(@"\\?\") ? @"\\?\" + path : path;

    private static void Put(string path, string text)
    {
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(path)!));
        File.WriteAllText(Raw(path), text);
    }

    private static string? Text(string path) => File.Exists(Raw(path)) ? File.ReadAllText(Raw(path)) : null;

    private static bool There(string path) => File.Exists(Raw(path)) || Directory.Exists(Raw(path));

    private void OutsideUntouched()
    {
        Assert.Equal("outside", File.ReadAllText(_outside));
        Assert.Equal("inside", Text(Path.Combine(_root, "x")));
        Assert.True(Directory.Exists(_root));
    }

    private static string Code(Action act) => Assert.Throws<DocumentsException>(act).Code;

    // ------------------------------------------------------------------ prefixes and separators

    public static TheoryData<string> Prefixed() => new()
    {
        @"\\?\C:\x", "//?/C:/x", @"\\.\C:\x", "//./C:/x", @"\??\C:\x", "/??/C:/x", @"\\?\UNC\localhost\C$\x", "//?/UNC/localhost/C$/x",
        @"\\.\GLOBALROOT\Device\HarddiskVolume1\x", "//./GLOBALROOT/x", @"\\localhost\C$\x", "///x", @"a\..\b", @"a/..\b", @"a\../b",
        @"..\outside.md", @"x\..\..\outside.md", "./x", @"x\.", "a//b", @"a\\b", "C:outside.md", "x:s", "x::$DATA", "x\0",
    };

    [Theory]
    [MemberData(nameof(Prefixed))]
    public void APrefixedOrDottedPath_IsRefusedAsBadPath_ForEveryCall_NothingOutsideTouched(string path)
    {
        Windows();
        Assert.Equal("bad_path", Code(() => _docs.Read("Alpha", path)));
        Assert.Equal("bad_path", Code(() => _docs.Write("Alpha", path, "w")));
        Assert.Equal("bad_path", Code(() => _docs.Delete("Alpha", path)));
        Assert.Equal("bad_path", Code(() => _docs.List("Alpha", path)));
        Assert.Equal("bad_path", Code(() => _docs.Rename("Alpha", path, "y")));
        Assert.Equal("bad_path", Code(() => _docs.MakeFolder("Alpha", path, "y")));
        Assert.Equal("bad_path", Code(() => _docs.Upload("Alpha", path, "y", "AA==", replace: true)));
        OutsideUntouched();
    }

    /// <summary>"\??\UNC\..." has no ':' and reads as plain names "??", "UNC", ...: it must stay inside (never the share).</summary>
    [Fact]
    public void AnNtPrefixWithoutADrive_StaysInsideAsPlainNames_NeverReachesTheShare()
    {
        Windows();
        // Refused either as a name not there or as a path the link check cannot take ('?' is no name): never read.
        Assert.Contains(Code(() => _docs.Read("Alpha", @"\??\UNC\localhost\C$\Windows\win.ini")), new[] { "not_found", "bad_path" });
        Assert.Contains(Code(() => _docs.Delete("Alpha", "/??/UNC/localhost/C$/x")), new[] { "not_found", "bad_path" });
        Assert.Contains(Code(() => _docs.Read("Alpha", @"\??\C$\x")), new[] { "not_found", "bad_path" });
        // '?' is no name on NTFS: a write is refused, whatever the exception.
        Assert.ThrowsAny<Exception>(() => _docs.Write("Alpha", @"\??\UNC\localhost\C$\x", "w"));
        OutsideUntouched();
    }

    /// <summary>A DOS device name is a plain name under \\?\: what is written is a file inside, read and deleted by its name.</summary>
    [Theory]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("COM1")]
    [InlineData("CONIN$")]
    [InlineData("d/AUX")]
    public void ADeviceName_IsAFileInside_OrRefused_NeverADevice(string path)
    {
        Windows();
        try { _docs.Write("Alpha", path, "w"); }
        catch (DocumentsException) { OutsideUntouched(); return; }
        Assert.Equal("w", Text(Path.Combine(_root, path.Replace('/', '\\'))));
        Assert.Equal("w", (string)_docs.Read("Alpha", path)["text"]!);
        _docs.Delete("Alpha", path);
        Assert.False(There(Path.Combine(_root, path.Replace('/', '\\'))));
        OutsideUntouched();
    }

    /// <summary>
    /// The finding once pinned here turned over: Write("NUL") on Windows is refused as bad_name before
    /// HostWrites runs (it used to fail with a raw IOException naming \\.\NUL). Nothing is written inside or outside.
    /// </summary>
    [Fact]
    public void WritingANameNUL_IsRefusedBadName_NothingWritten()
    {
        Windows();
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", "NUL", "w")));
        Assert.False(There(Path.Combine(_root, "NUL")));
        Assert.Equal(["x"], Directory.GetFileSystemEntries(Raw(_root)).Select(Path.GetFileName).ToArray());
        OutsideUntouched();
    }

    // ------------------------------------------------------------------ Windows device names

    public static TheoryData<string> DeviceNames() => new()
    {
        "NUL", "nul", "Nul", "CON", "PRN", "AUX", "CONIN$", "conout$", "COM1", "COM9", "LPT1", "COM\u00b9", "LPT\u00b2", "COM\u00b3", "COM0",
        "NUL.txt", "nul.tar.gz", "NUL .txt", "CON /x", "con.", "aux ",
    };

    private string[] Entries(string dir) =>
        Directory.GetFileSystemEntries(Raw(Path.Combine(_root, dir)), "*", SearchOption.AllDirectories)
            .Select(e => Path.GetRelativePath(Raw(_root), e).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();

    /// <summary>A new device name is refused by every call that makes a name, the file or a folder above it, nothing made.</summary>
    [Theory]
    [MemberData(nameof(DeviceNames))]
    public void ANewDeviceName_IsRefusedBadName_ByWriteMakeFolderUploadAndRename_NothingMade(string name)
    {
        Windows();
        Directory.CreateDirectory(Path.Combine(_root, "d"));
        File.WriteAllText(Path.Combine(_root, "d", "f"), "f");
        var before = Entries("");

        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", name, "w")));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", "d/" + name, "w")));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", "new/" + name, "w")));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", name + "/x", "w")));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", "d/" + name + "/x", "w")));
        Assert.Equal("bad_name", Code(() => _docs.MakeFolder("Alpha", null, name)));
        Assert.Equal("bad_name", Code(() => _docs.MakeFolder("Alpha", "d", name)));
        Assert.Equal("bad_name", Code(() => _docs.Upload("Alpha", null, name, "dw==", replace: false)));
        Assert.Equal("bad_name", Code(() => _docs.Upload("Alpha", "d", name, "dw==", replace: true)));
        Assert.Equal("bad_name", Code(() => _docs.Rename("Alpha", "x", name)));
        Assert.Equal("bad_name", Code(() => _docs.Rename("Alpha", "d/f", name)));
        Assert.Equal("bad_name", Code(() => _docs.Rename("Alpha", "d", name)));

        Assert.Equal(before, Entries(""));
        Assert.Equal("f", Text(Path.Combine(_root, "d", "f")));
        OutsideUntouched();
    }

    public static TheoryData<string> NotDeviceNames() => new() { "NULL", "NULx", "xNUL", "a.NUL", "CONSOLE", "COM", "COM10", "LPT", "LPT10", "CONIN", "AUXI" };

    /// <summary>A name that only looks like a device name is an ordinary new name for every call.</summary>
    [Theory]
    [MemberData(nameof(NotDeviceNames))]
    public void ANameLikeADeviceName_IsAPlainNewName_ForEveryCall(string name)
    {
        Windows();
        _docs.Write("Alpha", "w/" + name, "w");
        Assert.Equal("w", Text(Path.Combine(_root, "w", name)));
        Assert.Equal("w", (string)_docs.Read("Alpha", "w/" + name)["text"]!);
        _docs.Write("Alpha", name + "/x", "under");
        Assert.Equal("under", Text(Path.Combine(_root, name, "x")));
        _docs.MakeFolder("Alpha", "w", name + "-dir");
        _docs.MakeFolder("Alpha", name, name);
        Assert.True(Directory.Exists(Raw(Path.Combine(_root, name, name))));
        Directory.CreateDirectory(Path.Combine(_root, "u"));
        Assert.Equal($"u/{name}", (string)_docs.Upload("Alpha", "u", name, "dw==", replace: false)["path"]!);
        Assert.Equal("w", Text(Path.Combine(_root, "u", name)));
        File.WriteAllText(Path.Combine(_root, "u", "r"), "r");
        Assert.Equal($"u/{name}-r", (string)_docs.Rename("Alpha", "u/r", name + "-r")["path"]!);
        Directory.CreateDirectory(Path.Combine(_root, "v"));
        File.WriteAllText(Path.Combine(_root, "v", "r"), "r");
        Assert.Equal($"v/{name}", (string)_docs.Rename("Alpha", "v/r", name)["path"]!);
        Assert.Equal("r", Text(Path.Combine(_root, "v", name)));
        OutsideUntouched();
    }

    /// <summary>An entry an agent already made by a device name (through \\?\) keeps working by its own name.</summary>
    [Theory]
    [InlineData("NUL")]
    [InlineData("nul.txt")]
    [InlineData("COM1")]
    [InlineData("CON")]
    public void AnExistingDeviceNamedEntry_IsReadWrittenRenamedAndDeletedByItsOwnName(string name)
    {
        Windows();
        Put(Path.Combine(_root, name), "agent");
        Put(Path.Combine(_root, "d" + name, name, "f"), "deep");
        Assert.Equal("agent", (string)_docs.Read("Alpha", name)["text"]!);
        if (name == "NUL") Put(Path.Combine(_root, name), "edited"); // pinned below: HostWrites cannot edit an existing "NUL"
        else _docs.Write("Alpha", name, "edited");
        Assert.Equal("edited", Text(Path.Combine(_root, name)));
        Assert.Equal("deep", (string)_docs.Read("Alpha", $"d{name}/{name}/f")["text"]!);
        if (name != "NUL") // pinned below: HostWrites cannot write below an existing folder "NUL"
        {
            _docs.Write("Alpha", $"d{name}/{name}/f", "deep2");
            Assert.Equal("deep2", Text(Path.Combine(_root, "d" + name, name, "f")));
            _docs.Write("Alpha", $"d{name}/{name}/g", "new");
            Assert.Equal("new", Text(Path.Combine(_root, "d" + name, name, "g")));
        }
        Assert.Contains(_docs.List("Alpha", "")["entries"]!.AsArray(), e => (string)e!["name"]! == name);
        _docs.Rename("Alpha", name, "plain");
        Assert.False(There(Path.Combine(_root, name)));
        Assert.Equal("edited", Text(Path.Combine(_root, "plain")));
        Put(Path.Combine(_root, name), "again");
        _docs.Delete("Alpha", name);
        Assert.False(There(Path.Combine(_root, name)));
        _docs.Delete("Alpha", $"d{name}/{name}");
        Assert.False(There(Path.Combine(_root, "d" + name, name)));
        OutsideUntouched();
    }

    /// <summary>
    /// Finding pinned (HostWrites is not changed by the device-name rule): editing an EXISTING file named exactly "NUL" (an agent
    /// made it through \\?\) still fails with a raw IOException naming \\.\NUL: HostWrites.RemoveLink's File.GetAttributes
    /// takes the plain path. Its bytes are kept and nothing else is written. (CON, COM1, nul.txt are edited by their name.)
    /// Writing below an existing FOLDER "NUL" fails too (HostWrites.Parts refuses it as not inside, HostWriteRefusedException).
    /// </summary>
    [Fact]
    public void Pinned_EditingAnExistingFileNUL_OrBelowAFolderNUL_FailsRaw_NothingWritten()
    {
        Windows();
        Put(Path.Combine(_root, "NUL"), "agent");
        Put(Path.Combine(_root, "d", "NUL", "f"), "deep");
        var e = Assert.Throws<IOException>(() => _docs.Write("Alpha", "NUL", "w"));
        Assert.Contains(@"\\.\NUL", e.Message);
        Assert.Throws<HostWriteRefusedException>(() => _docs.Write("Alpha", "d/NUL/f", "w"));
        Assert.Throws<HostWriteRefusedException>(() => _docs.Write("Alpha", "d/NUL/g", "w"));
        Assert.Equal("agent", Text(Path.Combine(_root, "NUL")));
        Assert.Equal("deep", Text(Path.Combine(_root, "d", "NUL", "f")));
        Assert.Equal(["NUL", "d", "d/NUL", "d/NUL/f", "x"], Entries(""));
        OutsideUntouched();
    }

    /// <summary>Off Windows a device name is an ordinary name: written, read, folder made, uploaded, renamed onto.</summary>
    [Theory]
    [InlineData("NUL")]
    [InlineData("con")]
    [InlineData("COM1")]
    [InlineData("NUL.txt")]
    [InlineData("CONIN$")]
    [InlineData("COM\u00b9")]
    public void OffWindows_ADeviceName_IsAnOrdinaryName(string name)
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("device names are a Windows rule");
        _docs.Write("Alpha", name, "w");
        Assert.Equal("w", (string)_docs.Read("Alpha", name)["text"]!);
        _docs.Write("Alpha", name + "-d/" + name, "w2");
        Assert.Equal("w2", Text(Path.Combine(_root, name + "-d", name)));
        _docs.MakeFolder("Alpha", null, name + "-f");
        Directory.CreateDirectory(Path.Combine(_root, "u"));
        _docs.Upload("Alpha", "u", name, "dw==", replace: true);
        Assert.Equal("w", Text(Path.Combine(_root, "u", name)));
        Directory.CreateDirectory(Path.Combine(_root, "v"));
        File.WriteAllText(Path.Combine(_root, "v", "r"), "r");
        _docs.Rename("Alpha", "v/r", name);
        Assert.Equal("r", Text(Path.Combine(_root, "v", name)));
        OutsideUntouched();
    }

    // ------------------------------------------------------------------ names of only dots or spaces

    public static TheoryData<string> OnlyDotsOrSpaces() => new() { "...", "....", " ", "  ", ".. ", ". ", " .", "... " };

    [Theory]
    [MemberData(nameof(OnlyDotsOrSpaces))]
    public void ANameOfOnlyDotsOrSpaces_NotThere_IsNotFoundOrRefused_NeverTheRootOrItsParent(string name)
    {
        Windows();
        Assert.Equal("not_found", Code(() => _docs.Read("Alpha", name + "/x")));
        Assert.Equal("not_found", Code(() => _docs.Read("Alpha", name)));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", name)));
        Assert.Equal("not_found", Code(() => _docs.List("Alpha", name)));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", name + "/x", "w")));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", name, "w")));
        Assert.False(There(Path.Combine(_root, name)));
        OutsideUntouched();
    }

    [Theory]
    [MemberData(nameof(OnlyDotsOrSpaces))]
    public void AFolderOfOnlyDotsOrSpaces_ThatIsThere_IsReadListedAndDeletedByItsOwnName_TheRootAndParentStay(string name)
    {
        Windows();
        Put(Path.Combine(_root, name, "x"), "odd");
        Put(Path.Combine(_parent, "x"), "parent");

        Assert.Equal("odd", (string)_docs.Read("Alpha", name + "/x")["text"]!);
        var entry = _docs.List("Alpha", null)["entries"]!.AsArray().Single(e => (string)e!["name"]! == name)!;
        Assert.Equal(name, (string)entry["path"]!);
        Assert.Equal(name + "/x", (string)_docs.List("Alpha", name)["entries"]!.AsArray().Single()!["path"]!);
        _docs.Write("Alpha", name + "/x", "edited");
        Assert.Equal("edited", Text(Path.Combine(_root, name, "x")));

        _docs.Delete("Alpha", (string)entry["path"]!);

        Assert.False(There(Path.Combine(_root, name)));
        Assert.Equal("parent", Text(Path.Combine(_parent, "x")));
        OutsideUntouched();
    }

    // ------------------------------------------------------------------ a dotted or spaced folder beside the plain one

    public static TheoryData<string> OddFolders() => new() { "d.", "d ", "d..", "d. ", "d .", "D." };

    [Theory]
    [MemberData(nameof(OddFolders))]
    public void AnOddIntermediateFolder_NotThere_NeverReachesThePlainFolder_d(string odd)
    {
        Windows();
        Put(Path.Combine(_root, "d", "f"), "plain");

        Assert.Equal("not_found", Code(() => _docs.Read("Alpha", odd + "/f")));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", odd + "/f")));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", odd)));
        Assert.Equal("not_found", Code(() => _docs.List("Alpha", odd)));
        Assert.Equal("not_found", Code(() => _docs.Rename("Alpha", odd + "/f", "g")));
        Assert.Equal("not_found", Code(() => _docs.Upload("Alpha", odd, "f", "AA==", replace: true)));
        Assert.Equal("not_found", Code(() => _docs.MakeFolder("Alpha", odd, "e")));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", odd + "/f", "w")));

        Assert.Equal("plain", Text(Path.Combine(_root, "d", "f")));
        Assert.False(There(Path.Combine(_root, "d", "e")));
        Assert.False(There(Path.Combine(_root, "d", "g")));
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(_root, "d")));
        OutsideUntouched();
    }

    [Theory]
    [MemberData(nameof(OddFolders))]
    public void AnOddIntermediateFolder_ThatIsThere_TakesEveryCall_ThePlainFolder_dUntouched(string odd)
    {
        Windows();
        if (odd == "D.") return; // case-insensitive "d." is the same entry as "D." here
        Put(Path.Combine(_root, "d", "f"), "plain");
        Put(Path.Combine(_root, odd, "f"), "odd");

        Assert.Equal("odd", (string)_docs.Read("Alpha", odd + "/f")["text"]!);
        _docs.Write("Alpha", odd + "/f", "odd2");
        _docs.Upload("Alpha", odd, "u.md", Convert.ToBase64String("up"u8.ToArray()), replace: true);
        _docs.MakeFolder("Alpha", odd, "e");
        _docs.Rename("Alpha", odd + "/u.md", "v.md");
        Assert.Equal("odd2", Text(Path.Combine(_root, odd, "f")));
        Assert.Equal("up", Text(Path.Combine(_root, odd, "v.md")));
        Assert.True(Directory.Exists(Raw(Path.Combine(_root, odd, "e"))));
        Assert.Equal("plain", Text(Path.Combine(_root, "d", "f")));
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(_root, "d")));

        _docs.Delete("Alpha", odd + "/f");
        Assert.False(There(Path.Combine(_root, odd, "f")));
        Assert.Equal("plain", Text(Path.Combine(_root, "d", "f")));
        _docs.Delete("Alpha", odd);
        Assert.False(There(Path.Combine(_root, odd)));
        Assert.Equal("plain", Text(Path.Combine(_root, "d", "f")));
        OutsideUntouched();
    }

    // ------------------------------------------------------------------ links

    private string? LinkOut(string name)
    {
        var target = Directory.CreateDirectory(Path.Combine(_parent, "theirs")).FullName;
        File.WriteAllText(Path.Combine(target, "secret.md"), "secret");
        try { Directory.CreateSymbolicLink(Raw(Path.Combine(_root, name)), target); return target; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [Theory]
    [InlineData("ln")]
    [InlineData("ln.")]
    [InlineData("ln ")]
    public void ALinkedParentFolder_PointingOutside_IsRefused_EveryCall_WhatIsBehindItStays(string name)
    {
        Windows();
        Put(Path.Combine(_root, "ln", "secret.md"), "plain"); // the plain neighbour (for "ln." / "ln "); replaced for "ln"
        if (name == "ln") Directory.Delete(Path.Combine(_root, "ln"), recursive: true);
        var target = LinkOut(name);
        if (target is null) Assert.Skip("this file system refuses a symbolic link");

        Assert.Equal("bad_path", Code(() => _docs.Read("Alpha", name + "/secret.md")));
        Assert.Equal("bad_path", Code(() => _docs.Write("Alpha", name + "/secret.md", "w")));
        Assert.Equal("bad_path", Code(() => _docs.Write("Alpha", name + "/new.md", "w")));
        Assert.Equal("bad_path", Code(() => _docs.Delete("Alpha", name + "/secret.md")));
        Assert.Equal("bad_path", Code(() => _docs.List("Alpha", name)));
        Assert.Equal("bad_path", Code(() => _docs.Rename("Alpha", name + "/secret.md", "x.md")));
        Assert.Equal("bad_path", Code(() => _docs.Upload("Alpha", name, "secret.md", "AA==", replace: true)));
        Assert.Equal("bad_path", Code(() => _docs.MakeFolder("Alpha", name, "e")));
        Assert.DoesNotContain(_docs.List("Alpha", null)["entries"]!.AsArray(), e => (string)e!["name"]! == name);

        Assert.Equal("secret", File.ReadAllText(Path.Combine(target, "secret.md")));
        Assert.Single(Directory.GetFileSystemEntries(target));
        if (name != "ln") Assert.Equal("plain", Text(Path.Combine(_root, "ln", "secret.md")));
        OutsideUntouched();
    }

    // ------------------------------------------------------------------ long paths

    [Fact]
    public void APathBeyond260Characters_IsWrittenReadListedAndDeleted_InsideTheFolder_AndWithDotDotRefused()
    {
        Windows();
        var parts = Enumerable.Range(0, 12).Select(i => $"folder-{i:00}-" + new string('n', 20) + ".").ToArray();
        var path = string.Join('/', parts.Select((p, i) => i % 2 == 0 ? p.TrimEnd('.') : p)) + "/note.md";
        Assert.True(Path.Combine(_root, path).Length > 260);
        // Odd (dotted) parts are new names ending in a dot: refused; made raw, they are taken by their own names.
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", path, "long")));
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(Path.Combine(_root, path.Replace('/', '\\')))!));
        _docs.Write("Alpha", path, "long");
        Assert.Equal("long", (string)_docs.Read("Alpha", path)["text"]!);
        Assert.Equal("long", Text(Path.Combine(_root, path.Replace('/', '\\'))));
        var dir = path[..path.LastIndexOf('/')];
        Assert.Equal(path, (string)_docs.List("Alpha", dir)["entries"]!.AsArray().Single(e => (string)e!["name"]! == "note.md")!["path"]!);

        var up = dir + "/" + string.Join('/', Enumerable.Repeat("..", 13)) + "/outside.md";
        Assert.Equal("bad_path", Code(() => _docs.Read("Alpha", up)));
        Assert.Equal("bad_path", Code(() => _docs.Delete("Alpha", up)));
        Assert.Equal("bad_path", Code(() => _docs.Write("Alpha", up, "w")));

        _docs.Delete("Alpha", parts[0].TrimEnd('.'));
        Assert.False(There(Path.Combine(_root, parts[0].TrimEnd('.'))));
        OutsideUntouched();
    }

    // ------------------------------------------------------------------ new names onto a neighbour

    [Theory]
    [InlineData("notes.")]
    [InlineData("notes..")]
    [InlineData(" notes.")]
    public void RenameUploadMakeFolder_ToANameEndingInADot_AreRefused_TheNeighbour_notesUntouched(string name)
    {
        Windows();
        Put(Path.Combine(_root, "notes"), "plain");
        Put(Path.Combine(_root, "other.md"), "other");

        Assert.Equal("bad_name", Code(() => _docs.Rename("Alpha", "other.md", name)));
        Assert.Equal("bad_name", Code(() => _docs.Upload("Alpha", null, name, Convert.ToBase64String("up"u8.ToArray()), replace: true)));
        Assert.Equal("bad_name", Code(() => _docs.Upload("Alpha", null, name, Convert.ToBase64String("up"u8.ToArray()), replace: false)));
        Assert.Equal("bad_name", Code(() => _docs.MakeFolder("Alpha", null, name)));
        Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", name, "w")));

        Assert.Equal("plain", Text(Path.Combine(_root, "notes")));
        Assert.Equal("other", Text(Path.Combine(_root, "other.md")));
        Assert.Equal(["notes", "other.md", "x"], Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order().ToArray());
        OutsideUntouched();
    }

    [Fact]
    public void RenamingAnOdd_notesDot_ToItsNeighboursName_IsRefusedAsExists_BothStay()
    {
        Windows();
        Put(Path.Combine(_root, "notes"), "plain");
        Put(Path.Combine(_root, "notes."), "odd");

        Assert.Equal("exists", Code(() => _docs.Rename("Alpha", "notes.", "notes")));
        // "notes " is never trimmed to "notes": a new name ending in a space is refused, nothing moves.
        Assert.Equal("bad_name", Code(() => _docs.Rename("Alpha", "notes", "notes ")));
        Assert.Equal("odd", Text(Path.Combine(_root, "notes.")));
        _docs.Rename("Alpha", "notes.", "renamed");
        Assert.Equal("odd", Text(Path.Combine(_root, "renamed")));
        Assert.Equal("plain", Text(Path.Combine(_root, "notes")));
        Assert.False(There(Path.Combine(_root, "notes.")));
        OutsideUntouched();
    }

    /// <summary>
    /// A new name with a trailing space is never trimmed: "notes " uploaded with replace is refused bad_name, so
    /// neither the neighbour "notes" nor the existing "notes " is written.
    /// </summary>
    [Fact]
    public void UploadReplacing_notesSpace_IsRefusedBadName_BothKeepTheirBytes()
    {
        Windows();
        Put(Path.Combine(_root, "notes"), "plain");
        Put(Path.Combine(_root, "notes "), "odd");

        Assert.Equal("bad_name", Code(() => _docs.Upload("Alpha", null, "notes ", Convert.ToBase64String("up"u8.ToArray()), replace: true)));

        Assert.Equal("plain", Text(Path.Combine(_root, "notes")));
        Assert.Equal("odd", Text(Path.Combine(_root, "notes ")));
    }

    // ------------------------------------------------------------------ \\?\ with ".." straight to TreeRemoval and HostWrites

    [Fact]
    public void HostWrites_AnExtendedPathWithDotDot_IsRefusedAsOutsideTheRoot_TheFileOutsideStays()
    {
        Windows();
        var escape = @"\\?\" + Path.Combine(_root, "sub") + @"\..\..\outside.md";
        var plainEscape = @"\\?\" + _root + @"\..\outside.md";
        foreach (var file in new[] { escape, plainEscape })
        {
            Assert.ThrowsAny<Exception>(() => HostWrites.WriteAllText(_root, file, "w"));
            Assert.ThrowsAny<Exception>(() => HostWrites.Delete(_root, file));
            Assert.ThrowsAny<Exception>(() => HostWrites.Read(_root, file, 1000));
            Assert.ThrowsAny<Exception>(() => HostWrites.Exists(_root, file));
        }
        // A root given as \\?\ with "..": the file below it, in plain form, is not inside that text.
        Assert.ThrowsAny<Exception>(() => HostWrites.WriteAllText(@"\\?\" + _root + @"\sub\..", Path.Combine(_parent, "outside.md"), "w"));
        OutsideUntouched();
    }

    [Fact]
    public void TreeRemoval_AnExtendedPathWithDotDot_NeverRemovesTheFolderItNamesAbove()
    {
        Windows();
        Put(Path.Combine(_root, "sub", "keep.md"), "keep");
        var victim = Directory.CreateDirectory(Path.Combine(_parent, "victim")).FullName;
        File.WriteAllText(Path.Combine(victim, "v.md"), "v");

        // Written through "sub\..\..": Win32 would collapse it to the victim beside the root. The \\?\ form keeps ".." as a
        // name, which NTFS refuses: whatever happens, the victim and the root's tree are not removed through it.
        try { TreeRemoval.Delete(@"\\?\" + _root + @"\sub\..\..\victim"); } catch (Exception) { }
        try { TreeRemoval.DeleteFile(@"\\?\" + _root + @"\sub\..\..\outside.md"); } catch (Exception) { }
        try { TreeRemoval.Delete(@"\\?\" + _root + @"\sub\.."); } catch (Exception) { }

        Assert.Equal("v", File.ReadAllText(Path.Combine(victim, "v.md")));
        Assert.Equal("keep", Text(Path.Combine(_root, "sub", "keep.md")));
        OutsideUntouched();
    }
}
