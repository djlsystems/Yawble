using System.Text;
using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// On Windows a new name that is a device name (NUL, CON, COM1, NUL.txt, "NUL .txt", ...) is refused bad_name by Write
/// (every missing part), MakeFolder, Upload (replace or not) and Rename's new name, never a raw IOException, nothing made
/// inside and nothing outside touched; near names (NULL, COM10, a.NUL, ...) are plain files; an existing CON / nul.txt made
/// with the \\?\ form is listed, read, written, renamed and deleted by its own name.
/// </summary>
public sealed class TeamDocumentsDeviceNamesVerifyTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly TeamDocuments _docs;
    private readonly string _root;
    private readonly string _teamRoot;
    private readonly string _outside;

    public TeamDocumentsDeviceNamesVerifyTests()
    {
        _docs = new TeamDocuments(new TeamRepos(_db.Dir, _db.ConnectionString));
        _root = _docs.Root("Alpha");
        _teamRoot = Path.GetDirectoryName(_root)!;
        _outside = Path.Combine(_teamRoot, "x");
        File.WriteAllText(_outside, "outside");
    }

    public void Dispose() => _db.Dispose();

    private static readonly string[] Refused =
    [
        "NUL", "nul", "Nul", "CON", "PRN", "AUX", "CONIN$", "conout$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM\u00b9", "COM\u00b2", "COM\u00b3", "LPT\u00b9",
        "NUL.txt", "nul.tar.gz", "NUL .txt", "con.", "aux ",
    ];

    private static readonly string[] Allowed = ["NULL", "NULx", "xNUL", "a.NUL", "CONSOLE", "COM", "COM10", "LPT", "LPT10"];

    private static void Windows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("device names are a Windows rule");
    }

    private static string Raw(string path) => OperatingSystem.IsWindows() && !path.StartsWith(@"\\?\") ? @"\\?\" + path : path;

    private string At(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    private void Put(string rel, string text)
    {
        var p = At(rel);
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(p)!));
        File.WriteAllText(Raw(p), text);
    }

    private string? Text(string rel) => File.Exists(Raw(At(rel))) ? File.ReadAllText(Raw(At(rel))) : null;

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

    /// <summary>Every entry below the documents, the team root's own entries and the outside file's text.</summary>
    private string State()
    {
        var sb = new StringBuilder();
        var rawRoot = Raw(_root);
        foreach (var e in new DirectoryInfo(rawRoot).EnumerateFileSystemInfos("*", SearchOption.AllDirectories)
                     .OrderBy(e => e.FullName, StringComparer.Ordinal))
            sb.Append(e.FullName[(rawRoot.Length + 1)..]).Append('=').Append(e is FileInfo ? File.ReadAllText(e.FullName) : "<dir>").Append('\n');
        foreach (var e in Directory.EnumerateFileSystemEntries(_teamRoot).Order(StringComparer.Ordinal)) sb.Append("T:").Append(e).Append('\n');
        sb.Append("outside=").Append(File.ReadAllText(_outside));
        return sb.ToString();
    }

    private void Base()
    {
        Put("d/keep", "keep");
        Put("src", "src");
        Directory.CreateDirectory(Raw(At("srcdir")));
    }

    private void RefusedBadName(string what, Action act, string before)
    {
        Exception? ex = null;
        try { act(); } catch (Exception e) { ex = e; }
        Assert.True(ex is DocumentsException { Code: "bad_name" }, $"{what}: {ex?.GetType().Name ?? "no exception"} {(ex as DocumentsException)?.Code} {ex?.Message}");
        Assert.Equal(before, State());
    }

    [Fact]
    public void Write_EveryDeviceNamePart_IsBadName_NothingMade()
    {
        Windows();
        Base();
        var before = State();
        foreach (var n in Refused)
            foreach (var p in new[] { n, "d/" + n, "new/" + n, n + "/x", "d/" + n + "/x", "new/" + n + "/x", "d\\" + n, "/" + n + "/" })
                RefusedBadName($"Write '{p}'", () => _docs.Write("Alpha", p, "x"), before);
        RefusedBadName("Write 'CON /x'", () => _docs.Write("Alpha", "CON /x", "x"), before);
    }

    [Fact]
    public void MakeFolderUploadRename_DeviceName_IsBadName_NothingMade()
    {
        Windows();
        Base();
        var before = State();
        foreach (var n in Refused)
        {
            RefusedBadName($"MakeFolder '{n}'", () => _docs.MakeFolder("Alpha", null, n), before);
            RefusedBadName($"MakeFolder d/'{n}'", () => _docs.MakeFolder("Alpha", "d", n), before);
            RefusedBadName($"Upload '{n}'", () => _docs.Upload("Alpha", null, n, B64("u"), replace: false), before);
            RefusedBadName($"Upload replace '{n}'", () => _docs.Upload("Alpha", "d", n, B64("u"), replace: true), before);
            RefusedBadName($"Rename src->'{n}'", () => _docs.Rename("Alpha", "src", n), before);
            RefusedBadName($"Rename srcdir->'{n}'", () => _docs.Rename("Alpha", "srcdir", n), before);
            RefusedBadName($"Rename d/keep->'{n}'", () => _docs.Rename("Alpha", "d/keep", n), before);
        }
    }

    [Fact]
    public void NearNames_ArePlainFiles_ByEveryCall()
    {
        Windows();
        Base();
        foreach (var n in Allowed)
        {
            _docs.Write("Alpha", n, "w" + n);
            Assert.Equal("w" + n, Text(n));
            Assert.Equal("w" + n, _docs.Read("Alpha", n)["text"]!.GetValue<string>());
            _docs.Write("Alpha", "d/" + n + "/x", "dx" + n);
            Assert.Equal("dx" + n, Text("d/" + n + "/x"));
            Assert.Equal(n, _docs.MakeFolder("Alpha", "srcdir", n)["path"]!.GetValue<string>().Split('/')[^1]);
            Assert.True(Directory.Exists(Raw(At("srcdir/" + n))));
            Assert.Equal(n, _docs.Upload("Alpha", null, n, B64("u" + n), replace: true)["path"]!.GetValue<string>());
            Assert.Equal("u" + n, Text(n));
            Assert.Equal("srcdir/" + n + "/" + n, _docs.Upload("Alpha", "srcdir/" + n, n, B64("v" + n), replace: false)["path"]!.GetValue<string>());
            Assert.Equal("v" + n, Text("srcdir/" + n + "/" + n));
            Put("r" + n, "r");
            _docs.Rename("Alpha", "r" + n, "z" + n);
            Assert.Equal("r", Text("z" + n));
            Directory.CreateDirectory(Raw(At("f" + n)));
            _docs.Rename("Alpha", "f" + n, n + "_");
        }
        Put("ren", "ren");
        // COM10 already exists from the loop: exists, not bad_name.
        Assert.Equal("exists", Assert.Throws<DocumentsException>(() => _docs.Rename("Alpha", "ren", "COM10")).Code);
        Assert.Equal("ren", Text("ren"));
        _docs.Delete("Alpha", "COM10");
        _docs.Rename("Alpha", "ren", "COM10");
        Assert.Equal("ren", Text("COM10"));
        var listed = _docs.List("Alpha", null)["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToHashSet();
        foreach (var n in Allowed) Assert.Contains(n, listed);
        Assert.Equal("outside", File.ReadAllText(_outside));
    }

    [Fact]
    public void ExistingDeviceNamedEntries_WorkByTheirOwnName()
    {
        Windows();
        foreach (var n in new[] { "CON", "nul.txt", "COM1", "d/AUX.md" })
        {
            Put(n, "orig");
            var dir = n.Contains('/') ? n[..n.LastIndexOf('/')] : null;
            var name = n.Split('/')[^1];
            Assert.Contains(_docs.List("Alpha", dir)["entries"]!.AsArray(), e => e!["name"]!.GetValue<string>() == name && e["path"]!.GetValue<string>() == n);
            Assert.Equal("orig", _docs.Read("Alpha", n)["text"]!.GetValue<string>());
            _docs.Write("Alpha", n, "edited");
            Assert.Equal("edited", Text(n));
            Assert.Equal("edited", _docs.Read("Alpha", n)["text"]!.GetValue<string>());
            var moved = (dir is null ? "" : dir + "/") + "moved";
            _docs.Rename("Alpha", n, "moved");
            Assert.False(File.Exists(Raw(At(n))));
            Assert.Equal("edited", Text(moved));
            File.Move(Raw(At(moved)), Raw(At(n)));
            _docs.Delete("Alpha", n);
            Assert.False(File.Exists(Raw(At(n))));
        }
        Assert.Equal("outside", File.ReadAllText(_outside));
    }

    [Fact]
    public void PinnedHostWritesCases_NothingWritten()
    {
        Windows();
        Put("NUL", "orig");
        Directory.CreateDirectory(Raw(At("NULdir")));
        Directory.CreateDirectory(Raw(At("AUX")));
        Directory.CreateDirectory(Raw(At("d/NUL")));
        var before = State();
        Assert.ThrowsAny<Exception>(() => _docs.Write("Alpha", "NUL", "edited"));
        Assert.Equal(before, State());
        Assert.ThrowsAny<Exception>(() => _docs.Write("Alpha", "d/NUL/x", "x"));
        Assert.Equal(before, State());
        Assert.Equal("outside", File.ReadAllText(_outside));
    }

    [Fact]
    public void ExistingFolderAUX_WriteBelow_LandsInsideByItsOwnName()
    {
        Windows();
        Directory.CreateDirectory(Raw(At("AUX")));
        Directory.CreateDirectory(Raw(At("d/COM1")));
        _docs.Write("Alpha", "AUX/x", "ax");
        Assert.Equal("ax", Text("AUX/x"));
        _docs.Write("Alpha", "d/COM1/y", "cy");
        Assert.Equal("cy", Text("d/COM1/y"));
        // A new device-named folder below an existing one is still refused.
        Assert.Equal("bad_name", Assert.Throws<DocumentsException>(() => _docs.Write("Alpha", "AUX/NUL/z", "z")).Code);
        Assert.False(Directory.Exists(Raw(At("AUX/NUL"))));
        Assert.Equal("outside", File.ReadAllText(_outside));
    }
}
