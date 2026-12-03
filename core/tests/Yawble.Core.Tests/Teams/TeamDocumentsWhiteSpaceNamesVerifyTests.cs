using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A new name with white space at either end is refused bad_name by Upload (replace
/// or not), MakeFolder and Rename's new name, never trimmed onto its neighbour. Real files: "notes", "notes " and "other"
/// at the top and the same in folder "d" (beside a folder "d "). After every refused call the whole tree (names and bytes)
/// is unchanged. Inputs beyond the fix's own list: U+2028, U+2029, U+0085, U+1680, U+2000, VT, FF, CR, LF at an end, leading
/// NBSP, "NOTES " (another case), a folder path whose middle part ends in a space, Rename onto " notes", and zero-width
/// characters (not white space: they make a name of their own, never "notes"). An existing "notes " (and a folder "d ")
/// is still listed, read, written, renamed from and deleted by its own path.
/// </summary>
public sealed class TeamDocumentsWhiteSpaceNamesVerifyTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly TeamDocuments _docs;
    private readonly string _root;
    private static readonly string Up = Convert.ToBase64String("up"u8.ToArray());

    public TeamDocumentsWhiteSpaceNamesVerifyTests()
    {
        _docs = new TeamDocuments(new TeamRepos(_db.Dir, _db.ConnectionString));
        _root = _docs.Root("Alpha");
        Put("notes", "plain");
        Put("notes ", "odd");
        Put("other", "other");
        Put("d/notes", "d-plain");
        Put("d/notes ", "d-odd");
        Put("d/other", "d-other");
        Put("d /inner", "spaced-folder");
    }

    public void Dispose() => _db.Dispose();

    private static string Raw(string path) => OperatingSystem.IsWindows() && !path.StartsWith(@"\\?\") ? @"\\?\" + path : path;

    private string At(string rel) => Path.Combine([_root, .. rel.Split('/')]);

    private void Put(string rel, string text)
    {
        var p = At(rel);
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(p)!));
        File.WriteAllText(Raw(p), text);
    }

    private string? Text(string rel) => File.Exists(Raw(At(rel))) ? File.ReadAllText(Raw(At(rel))) : null;

    /// <summary>Every entry under the documents folder with its bytes ("&lt;dir&gt;" for a folder), sorted ordinally.</summary>
    private string[] Snapshot()
    {
        var raw = Raw(_root);
        return Directory.EnumerateFileSystemEntries(raw, "*", SearchOption.AllDirectories)
            .Select(e => e[(raw.Length + 1)..].Replace('\\', '/') + "=" + (Directory.Exists(e) ? "<dir>" : File.ReadAllText(e)))
            .Order(StringComparer.Ordinal).ToArray();
    }

    private static string Code(Action act) => Assert.Throws<DocumentsException>(act).Code;

    public static TheoryData<string> Spaced() => new()
    {
        "notes ", " notes", "notes\t", "\tnotes", "notes\u00A0", "\u00A0notes", "\u3000notes", "notes\u3000", "notes  ", "notes. ",
        "notes .", " ", "\t", "  ", "\u3000",
        // beyond the fix's list
        "notes\u2028", "\u2028notes", "notes\u2029", "notes\u0085", "\u0085notes", "notes\u1680", "notes\u2000", "notes\u205F",
        "notes\u000B", "notes\u000C", "notes\r", "notes\n", "\nnotes", "NOTES ", " NOTES", "other ", " other", "d ", " d",
        "notes \u00A0", "\u00A0 notes", "notes.\t",
    };

    [Theory]
    [MemberData(nameof(Spaced))]
    public void ANewNameWithWhiteSpaceAtAnEnd_IsRefusedBadName_ByEveryCall_AtTopAndInAFolder_TreeUnchanged(string name)
    {
        if (name.TrimEnd().EndsWith('.') && !OperatingSystem.IsWindows() && !char.IsWhiteSpace(name[^1]))
            Assert.Skip("a name ending in a dot is a Windows rule");
        var before = Snapshot();

        foreach (var folder in new string?[] { null, "d", "d " })
        {
            Assert.Equal("bad_name", Code(() => _docs.Upload("Alpha", folder, name, Up, replace: true)));
            Assert.Equal("bad_name", Code(() => _docs.Upload("Alpha", folder, name, Up, replace: false)));
            Assert.Equal("bad_name", Code(() => _docs.MakeFolder("Alpha", folder, name)));
            Assert.Equal(before, Snapshot());
        }
        foreach (var from in new[] { "other", "notes", "notes ", "d/other", "d/notes", "d/notes ", "d /inner", "d", "d " })
        {
            Assert.Equal("bad_name", Code(() => _docs.Rename("Alpha", from, name)));
            Assert.Equal(before, Snapshot());
        }
    }

    [Fact]
    public void AnExistingSpacedName_IsListedReadWrittenRenamedFromAndDeleted_ByItsOwnPath_NeverTouchingNotes()
    {
        var top = _docs.List("Alpha", null)["entries"]!.AsArray().Select(e => (string)e!["name"]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["d", "d ", "notes", "notes ", "other"], top);
        var inD = _docs.List("Alpha", "d")["entries"]!.AsArray().Select(e => (string)e!["name"]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["notes", "notes ", "other"], inD);
        var inDSpace = _docs.List("Alpha", "d ")["entries"]!.AsArray().Select(e => (string)e!["name"]!).ToArray();
        Assert.Equal(["inner"], inDSpace);

        Assert.Equal("odd", (string)_docs.Read("Alpha", "notes ")["text"]!);
        Assert.Equal("plain", (string)_docs.Read("Alpha", "notes")["text"]!);
        Assert.Equal("d-odd", (string)_docs.Read("Alpha", "d/notes ")["text"]!);
        Assert.Equal("spaced-folder", (string)_docs.Read("Alpha", "d /inner")["text"]!);

        _docs.Write("Alpha", "notes ", "odd-edited");
        Assert.Equal("odd-edited", Text("notes "));
        Assert.Equal("plain", Text("notes"));
        _docs.Write("Alpha", "d/notes ", "d-odd-edited");
        Assert.Equal("d-odd-edited", Text("d/notes "));
        Assert.Equal("d-plain", Text("d/notes"));

        // Uploads and folders into the existing spaced folder land there, not in "d".
        Assert.Equal("d /new", (string)_docs.Upload("Alpha", "d ", "new", Up, replace: false)["path"]!);
        Assert.Equal("d /made", (string)_docs.MakeFolder("Alpha", "d ", "made")["path"]!);
        Assert.False(File.Exists(Raw(At("d/new"))) || Directory.Exists(Raw(At("d/made"))));

        // Renaming onto the plain neighbour is "exists"; nothing moves.
        Assert.Equal("exists", Code(() => _docs.Rename("Alpha", "notes ", "notes")));
        Assert.Equal("exists", Code(() => _docs.Rename("Alpha", "d ", "d")));
        Assert.Equal("odd-edited", Text("notes "));
        Assert.Equal("plain", Text("notes"));

        Assert.Equal("renamed", (string)_docs.Rename("Alpha", "notes ", "renamed")["path"]!);
        Assert.Equal("odd-edited", Text("renamed"));
        Assert.Null(Text("notes "));
        Assert.Equal("plain", Text("notes"));

        Assert.Equal("d2", (string)_docs.Rename("Alpha", "d ", "d2")["path"]!);
        Assert.Equal("spaced-folder", Text("d2/inner"));
        Assert.Equal("d-plain", Text("d/notes"));

        _docs.Delete("Alpha", "d/notes ");
        Assert.Null(Text("d/notes "));
        Assert.Equal("d-plain", Text("d/notes"));
        Assert.Equal("d-other", Text("d/other"));

        Assert.Equal(
            ["d/<dir>", "d/notes=d-plain", "d/other=d-other", "d2/<dir>", "d2/inner=spaced-folder", "d2/made/<dir>", "d2/new=up", "notes=plain", "other=other", "renamed=odd-edited"],
            Snapshot().Select(s => s.EndsWith("=<dir>") ? s[..^6] + "/<dir>" : s).Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void AnExistingSpacedFolderOnly_DeletedByItsOwnPath_KeepsThePlainFolder()
    {
        _docs.Delete("Alpha", "d ");
        Assert.False(Directory.Exists(Raw(At("d "))));
        Assert.Equal("d-plain", Text("d/notes"));
        Assert.Equal("d-odd", Text("d/notes "));
        Assert.Equal("d-other", Text("d/other"));
        _docs.Delete("Alpha", "notes ");
        Assert.Equal("plain", Text("notes"));
        Assert.Null(Text("notes "));
    }

    /// <summary>A folder path whose middle part ends in a space where only the plain folder is there: never reaches the plain one.</summary>
    [Fact]
    public void AFolderPathWhosePartEndsInASpace_WhereOnlyThePlainOneIsThere_NeverReachesIt()
    {
        Directory.CreateDirectory(Raw(At("e")));
        Put("e/x", "e-x");
        var before = Snapshot();

        Assert.Equal("not_found", Code(() => _docs.Upload("Alpha", "e ", "x", Up, replace: true)));
        Assert.Equal("not_found", Code(() => _docs.Upload("Alpha", "e ", "y", Up, replace: false)));
        Assert.Equal("not_found", Code(() => _docs.MakeFolder("Alpha", "e ", "y")));
        Assert.Equal("not_found", Code(() => _docs.Read("Alpha", "e /x")));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", "e /x")));
        Assert.Equal("not_found", Code(() => _docs.Rename("Alpha", "e /x", "z")));
        Assert.Equal("not_found", Code(() => _docs.List("Alpha", "e ")));
        if (OperatingSystem.IsWindows())
        {
            // Write makes new names: a new folder or file name ending in a space is refused on Windows.
            Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", "e /x", "w")));
            Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", "e/x ", "w")));
            Assert.Equal("bad_name", Code(() => _docs.Write("Alpha", "e/sub /f", "w")));
        }
        Assert.Equal(before, Snapshot());
        Assert.Equal("e-x", Text("e/x"));
    }

    /// <summary>
    /// Zero-width characters are not white space: a name ending in one is its own entry (the file system keeps it), so an
    /// upload makes a new name and never writes "notes" or "notes ".
    /// </summary>
    [Theory]
    [InlineData("notes\u200B")]
    [InlineData("\u200Bnotes")]
    [InlineData("notes\uFEFF")]
    [InlineData("notes\u200D")]
    [InlineData("notes\u180E")]
    public void AZeroWidthCharacterAtAnEnd_IsItsOwnName_NeverTheNeighbour(string name)
    {
        var answer = (string)_docs.Upload("Alpha", null, name, Up, replace: true)["path"]!;
        Assert.Equal(name, answer);
        Assert.Equal("up", Text(name));
        Assert.Equal("plain", Text("notes"));
        Assert.Equal("odd", Text("notes "));
        Assert.Equal("other", Text("other"));
        Assert.Equal("exists", Code(() => _docs.Rename("Alpha", "other", name)));
        Assert.Equal("other", Text("other"));
    }

    [Fact]
    public void PlainNames_StillUploadMakeAndRename_AndReplaceNotesWritesOnlyNotes()
    {
        Assert.Equal("notes", (string)_docs.Upload("Alpha", null, "notes", Up, replace: true)["path"]!);
        Assert.Equal("up", Text("notes"));
        Assert.Equal("odd", Text("notes "));
        Assert.Equal("d/notes", (string)_docs.Upload("Alpha", "d", "notes", Up, replace: true)["path"]!);
        Assert.Equal("up", Text("d/notes"));
        Assert.Equal("d-odd", Text("d/notes "));

        Assert.Equal("notes (2)", (string)_docs.Upload("Alpha", null, "notes", Up, replace: false)["path"]!);
        Assert.Equal("a b", (string)_docs.Upload("Alpha", null, "a b", Up, replace: false)["path"]!);
        Assert.Equal("f g", (string)_docs.MakeFolder("Alpha", null, "f g")["path"]!);
        Assert.Equal("other.md", (string)_docs.Rename("Alpha", "other", "other.md")["path"]!);
        Assert.Equal("other", Text("other.md"));
        Assert.Equal("odd", Text("notes "));
    }
}
