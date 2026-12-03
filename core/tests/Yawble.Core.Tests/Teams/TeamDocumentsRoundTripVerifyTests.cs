using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Every path List hands back reaches that entry and no other (Read, then
/// Delete removes only it), also inside a folder "d." beside "d"; the bypass inputs never touch anything outside the
/// documents folder; Rename of "notes." never clobbers "notes"; Write to an existing "notes." edits it, not "notes"; a link
/// part of a path is still refused.
/// </summary>
public sealed class TeamDocumentsRoundTripVerifyTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly TeamDocuments _docs;
    private readonly string _root;
    private readonly string _outside;

    public TeamDocumentsRoundTripVerifyTests()
    {
        _docs = new TeamDocuments(new TeamRepos(_db.Dir, _db.ConnectionString));
        _root = _docs.Root("Alpha");
        _outside = Path.Combine(Path.GetDirectoryName(_root)!, "x");
        File.WriteAllText(_outside, "outside");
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
        if (!OperatingSystem.IsWindows()) Assert.Skip("names ending in a dot or a space are a Windows rule");
    }

    private static string Raw(string path) => OperatingSystem.IsWindows() && !path.StartsWith(@"\\?\") ? @"\\?\" + path : path;

    private string At(string rel) => Path.Combine(_root, rel.Replace('/', Path.DirectorySeparatorChar));

    private void Put(string rel, string text)
    {
        var p = At(rel);
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(p)!));
        File.WriteAllText(Raw(p), text);
    }

    private void Folder(string rel) => Directory.CreateDirectory(Raw(At(rel)));

    private string? Text(string rel) => File.Exists(Raw(At(rel))) ? File.ReadAllText(Raw(At(rel))) : null;

    private bool There(string rel) => File.Exists(Raw(At(rel))) || Directory.Exists(Raw(At(rel)));

    private static string Code(Action act) => Assert.Throws<DocumentsException>(act).Code;

    /// <summary>Every file and folder below the root by its exact relative name, with each file's text.</summary>
    private Dictionary<string, string?> Snapshot()
    {
        var all = new Dictionary<string, string?>(StringComparer.Ordinal);
        var rawRoot = Raw(_root);
        foreach (var e in new DirectoryInfo(rawRoot).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            var rel = e.FullName[(rawRoot.Length + 1)..].Replace('\\', '/');
            all[rel] = e is FileInfo ? File.ReadAllText(e.FullName) : null;
        }
        return all;
    }

    private void Tree()
    {
        // Each entry holds its own name as text so a read of the wrong one shows.
        foreach (var f in new[] { "notes", "notes.", "notes ", "plan", "plan ", "a", "a..", "x", "x. ", "d/f", "d./f", "d /f", "d./g.", "d/g" })
            Put(f, f);
        Folder("plans");
        Folder("plans.");
        Put("plans/in", "plans/in");
        Put("plans./in", "plans./in");
    }

    // ------------------------------------------------------------------ round trip

    [Fact]
    public void EveryListedPath_ReadsItsOwnEntry_AndDeleteRemovesOnlyIt()
    {
        Windows();
        Tree();
        var listed = new List<(string path, bool folder)>();
        void Walk(string? at)
        {
            foreach (var e in _docs.List("Alpha", at)["entries"]!.AsArray())
            {
                var p = (string)e!["path"]!;
                var name = (string)e["name"]!;
                Assert.Equal(at is null or "" ? name : at + "/" + name, p);
                var folder = (bool)e["folder"]!;
                listed.Add((p, folder));
                if (folder) Walk(p);
            }
        }
        Walk(null);
        var before = Snapshot();
        Assert.Equal(before.Keys.OrderBy(k => k, StringComparer.Ordinal), listed.Select(l => l.path).OrderBy(k => k, StringComparer.Ordinal));

        // Read: each file's text is its own path.
        foreach (var (p, folder) in listed.Where(l => !l.folder))
        {
            var read = _docs.Read("Alpha", p);
            Assert.Equal(p, (string)read["text"]!);
            Assert.Equal(p, (string)read["path"]!);
        }

        // Delete files deepest first, one at a time: only that entry goes.
        var expected = new Dictionary<string, string?>(before, StringComparer.Ordinal);
        foreach (var (p, _) in listed.Where(l => !l.folder).OrderByDescending(l => l.path.Count(c => c == '/')))
        {
            _docs.Delete("Alpha", p);
            expected.Remove(p);
            Assert.Equal(expected.OrderBy(k => k.Key, StringComparer.Ordinal), Snapshot().OrderBy(k => k.Key, StringComparer.Ordinal));
        }
        foreach (var (p, _) in listed.Where(l => l.folder))
        {
            _docs.Delete("Alpha", p);
            expected.Remove(p);
            Assert.Equal(expected.OrderBy(k => k.Key, StringComparer.Ordinal), Snapshot().OrderBy(k => k.Key, StringComparer.Ordinal));
        }
        Assert.Empty(Snapshot());
        Assert.Equal("outside", File.ReadAllText(_outside));
    }

    [Theory]
    [InlineData("notes.", "notes")]
    [InlineData("notes ", "notes")]
    [InlineData("plan ", "plan")]
    [InlineData("a..", "a")]
    [InlineData("x. ", "x")]
    [InlineData("plans.", "plans")]
    [InlineData("d./f", "d/f")]
    [InlineData("d /f", "d/f")]
    [InlineData("d./g.", "d/g")]
    [InlineData("notes", "notes.")]
    [InlineData("plans", "plans.")]
    [InlineData("d/f", "d./f")]
    public void DeletingOneOfANeighbourPair_KeepsTheOther(string gone, string kept)
    {
        Windows();
        Tree();
        var keptText = Text(kept);
        _docs.Delete("Alpha", gone);
        Assert.False(There(gone));
        Assert.True(There(kept));
        Assert.Equal(keptText, Text(kept));
        if (kept.StartsWith("plans")) Assert.Equal(kept + "/in", Text(kept + "/in"));
    }

    [Fact]
    public void InsideFolderDDot_ListReadDelete_NeverReachD()
    {
        Windows();
        Put("d/f", "d/f");
        Put("d./f", "d./f");
        var list = _docs.List("Alpha", "d.");
        Assert.Equal("d.", (string)list["path"]!);
        var entry = Assert.Single(list["entries"]!.AsArray());
        Assert.Equal("d./f", (string)entry!["path"]!);
        Assert.Equal("d./f", (string)_docs.Read("Alpha", "d./f")["text"]!);
        _docs.Delete("Alpha", "d./f");
        Assert.False(There("d./f"));
        Assert.True(There("d."));
        Assert.Equal("d/f", Text("d/f"));
        // Not there any more: not_found, never d/f.
        Assert.Equal("not_found", Code(() => _docs.Read("Alpha", "d./f")));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", "d./f")));
        Assert.Equal("d/f", Text("d/f"));
    }

    [Fact]
    public void ADottedNameNotThere_IsNotFound_NeverItsNeighbour()
    {
        Windows();
        Put("notes", "notes");
        Folder("plans");
        Assert.Equal("not_found", Code(() => _docs.Read("Alpha", "notes.")));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", "notes.")));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", "notes ")));
        Assert.Equal("not_found", Code(() => _docs.Delete("Alpha", "plans.")));
        Assert.Equal("not_found", Code(() => _docs.List("Alpha", "plans.")));
        Assert.Equal("notes", Text("notes"));
        Assert.True(There("plans"));
    }

    // ------------------------------------------------------------------ bypass inputs

    public static TheoryData<string> Bypass() => new()
    {
        "../x", "./x", "a/../b", "C:x", @"\\srv\s\x", "notes:s", "notes::$DATA", "notes.:s", @"..\x", "d./../x", "d/./f", "d//f",
        "notes./..", "../Alpha/notes", "/../x", "../x/", "C:/x", @"C:\x",
    };

    [Theory]
    [MemberData(nameof(Bypass))]
    public void ABypassInput_IsRefusedAsBadPath_ByEveryCall_NothingTouched(string path)
    {
        Tree();
        var before = Snapshot();
        Assert.Equal("bad_path", Code(() => _docs.Read("Alpha", path)));
        Assert.Equal("bad_path", Code(() => _docs.Write("Alpha", path, "w")));
        Assert.Equal("bad_path", Code(() => _docs.Delete("Alpha", path)));
        Assert.Equal("bad_path", Code(() => _docs.List("Alpha", path)));
        Assert.Equal("bad_path", Code(() => _docs.Rename("Alpha", path, "y")));
        Assert.Equal("bad_path", Code(() => _docs.MakeFolder("Alpha", path, "y")));
        Assert.Equal("bad_path", Code(() => _docs.Upload("Alpha", path, "y", "AA==", replace: true)));
        Assert.Equal(before, Snapshot());
        Assert.Equal("outside", File.ReadAllText(_outside));
    }

    /// <summary>A leading or trailing '/' (or '\') is dropped (as before the fix): it reaches the named entry, never its neighbour.</summary>
    [Theory]
    [InlineData("/notes.", "notes.", "notes")]
    [InlineData("notes./", "notes.", "notes")]
    [InlineData(@"\notes.\", "notes.", "notes")]
    [InlineData("/plan ", "plan ", "plan")]
    [InlineData("plan /", "plan ", "plan")]
    [InlineData("/d./f/", "d./f", "d/f")]
    [InlineData("///notes.", "", "")]
    public void ALeadingOrTrailingSlash_ReachesTheNamedEntryOnly(string path, string named, string neighbour)
    {
        Windows();
        Tree();
        if (named.Length == 0)
        {
            // Three slashes start with "//": refused as UNC.
            Assert.Equal("bad_path", Code(() => _docs.Delete("Alpha", path)));
            Assert.Equal("notes.", Text("notes."));
            return;
        }
        Assert.Equal(named, (string)_docs.Read("Alpha", path)["text"]!);
        _docs.Delete("Alpha", path);
        Assert.False(There(named));
        Assert.Equal(neighbour, Text(neighbour));
    }

    // ------------------------------------------------------------------ rename and write

    [Fact]
    public void RenameNotesDot_ToANewName_MovesOnlyIt()
    {
        Windows();
        Put("notes", "notes");
        Put("notes.", "notes.");
        var r = _docs.Rename("Alpha", "notes.", "renamed");
        Assert.Equal("renamed", (string)r["path"]!);
        Assert.Equal("notes.", Text("renamed"));
        Assert.False(There("notes."));
        Assert.Equal("notes", Text("notes"));
    }

    [Theory]
    [InlineData("notes")]
    [InlineData("notes ")]
    [InlineData(" notes")]
    [InlineData("NOTES")]
    [InlineData("notes.")]
    [InlineData("notes..")]
    public void RenameNotesDot_OntoNotes_NeverClobbersIt(string newName)
    {
        Windows();
        Put("notes", "notes");
        Put("notes.", "notes.");
        Assert.Contains(Code(() => _docs.Rename("Alpha", "notes.", newName)), new[] { "exists", "bad_name" });
        Assert.Equal("notes", Text("notes"));
        Assert.Equal("notes.", Text("notes."));
    }

    [Fact]
    public void RenameFolderPlansDot_OntoPlans_NeverClobbersIt()
    {
        Windows();
        Put("plans/in", "plans/in");
        Put("plans./in", "plans./in");
        Assert.Equal("exists", Code(() => _docs.Rename("Alpha", "plans.", "plans")));
        Assert.Equal("not_found", Code(() => _docs.Rename("Alpha", "plans. ", "plans")));
        Assert.Equal("bad_name", Code(() => _docs.Rename("Alpha", "plans./in", "../plans/in")));
        Assert.Equal("plans/in", Text("plans/in"));
        Assert.Equal("plans./in", Text("plans./in"));
    }

    [Fact]
    public void RenameNotes_OntoNotesDot_IsRefused_NotesDotKept()
    {
        Windows();
        Put("notes", "notes");
        Put("notes.", "notes.");
        Assert.Contains(Code(() => _docs.Rename("Alpha", "notes", "notes.")), new[] { "exists", "bad_name" });
        Assert.Equal("notes", Text("notes"));
        Assert.Equal("notes.", Text("notes."));
    }

    [Theory]
    [InlineData("notes.", "notes")]
    [InlineData("notes ", "notes")]
    [InlineData("d./f", "d/f")]
    [InlineData("d./g.", "d/g")]
    [InlineData("x. ", "x")]
    public void WriteToAnExistingDottedName_EditsIt_NotItsNeighbour(string path, string neighbour)
    {
        Windows();
        Tree();
        var r = _docs.Write("Alpha", path, "edited");
        Assert.Equal(path, (string)r["path"]!);
        Assert.Equal("edited", (string)r["text"]!);
        Assert.Equal("edited", Text(path));
        Assert.Equal(neighbour, Text(neighbour));
    }

    // ------------------------------------------------------------------ links

    [Theory]
    [InlineData("ln")]
    [InlineData("ln.")]
    [InlineData("d./ln")]
    public void ALinkPartOfAPath_IsStillRefused(string link)
    {
        var target = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(_root)!, "theirs")).FullName;
        File.WriteAllText(Path.Combine(target, "secret.md"), "secret");
        Folder("d.");
        var linkPath = At(link);
        try { Directory.CreateSymbolicLink(Raw(linkPath), target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // No symlink right here: the seam stands in for the link at that exact name.
            Directory.CreateDirectory(Raw(linkPath));
            File.WriteAllText(Raw(Path.Combine(linkPath, "secret.md")), "secret");
            PathLinks.SeenAsLink.Value = p => string.Equals(WindowsDelete.Plain(p), linkPath, StringComparison.OrdinalIgnoreCase);
        }
        var through = link + "/secret.md";
        Assert.Equal("bad_path", Code(() => _docs.Read("Alpha", through)));
        Assert.Equal("bad_path", Code(() => _docs.Write("Alpha", through, "w")));
        Assert.Equal("bad_path", Code(() => _docs.Delete("Alpha", through)));
        Assert.Equal("bad_path", Code(() => _docs.List("Alpha", link)));
        Assert.Equal("bad_path", Code(() => _docs.Rename("Alpha", through, "y")));
        Assert.Equal("bad_path", Code(() => _docs.Upload("Alpha", link, "y", "AA==", replace: true)));
        Assert.Equal("bad_path", Code(() => _docs.MakeFolder("Alpha", link, "y")));
        Assert.Equal("secret", File.ReadAllText(Path.Combine(target, "secret.md")));
        Assert.False(File.Exists(Path.Combine(target, "y")));
        Assert.False(Directory.Exists(Path.Combine(target, "y")));
    }
}
