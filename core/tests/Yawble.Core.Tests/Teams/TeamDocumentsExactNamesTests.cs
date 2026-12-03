using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The team's documents keep each name exactly: an entry an agent named "notes.", "plan ", "a..", "x. " or "plans." is
/// listed, read, written, renamed and deleted by its own name, never its neighbour without the dot or space ("notes",
/// "plan", ...), and a path that would leave the folder is refused by its text alone (nothing made full).
/// </summary>
public class TeamDocumentsExactNamesTests
{
    private static (TempDb Db, TeamDocuments Docs, string Root) Make()
    {
        var db = new TempDb();
        var docs = new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString));
        return (db, docs, docs.Root("Alpha"));
    }

    private static void Windows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("a name ending in a dot or a space is a Windows rule");
    }

    /// <summary>The \\?\ form: the name exactly, as Windows would otherwise drop a trailing dot or space.</summary>
    private static string Raw(string path) => OperatingSystem.IsWindows() ? @"\\?\" + path : path;

    private static void File_(string path, string text)
    {
        Directory.CreateDirectory(Raw(Path.GetDirectoryName(path)!));
        File.WriteAllText(Raw(path), text);
    }

    private static string Text(string path) => File.ReadAllText(Raw(path));

    private static bool There(string path) => File.Exists(Raw(path)) || Directory.Exists(Raw(path));

    /// <summary>The pairs: an odd entry and its plain neighbour, each a file (with text) or a folder (holding in.md).</summary>
    public static TheoryData<string, string, bool> Pairs() => new()
    {
        { "notes.", "notes", false },
        { "plan ", "plan", false },
        { "a..", "a", false },
        { "x. ", "x", false },
        { "plans.", "plans", true },
        { "notes.", "notes", true },
    };

    private static void Lay(string root, string odd, string plain, bool folders)
    {
        if (folders)
        {
            File_(Path.Combine(root, odd, "in.md"), "odd");
            File_(Path.Combine(root, plain, "in.md"), "plain");
        }
        else
        {
            File_(Path.Combine(root, odd), "odd");
            File_(Path.Combine(root, plain), "plain");
        }
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void ListGivesEachEntryItsOwnPath_AndDeleteByThatPathRemovesOnlyIt(string odd, string plain, bool folders)
    {
        Windows();
        var (db, docs, root) = Make();
        using (db)
        {
            Lay(root, odd, plain, folders);
            var entries = docs.List("Alpha", null)["entries"]!.AsArray();
            var entry = entries.Single(e => (string)e!["name"]! == odd)!;
            Assert.Equal(odd, (string)entry["path"]!);

            docs.Delete("Alpha", (string)entry["path"]!);

            Assert.False(There(Path.Combine(root, odd)), $"'{odd}' is still there");
            Assert.Equal("plain", Text(folders ? Path.Combine(root, plain, "in.md") : Path.Combine(root, plain)));
        }
    }

    [Theory]
    [MemberData(nameof(Pairs))]
    public void TheNameTyped_DeletesOnlyItsOwnEntry_AndThePlainNameOnlyThePlainOne(string odd, string plain, bool folders)
    {
        Windows();
        var (db, docs, root) = Make();
        using (db)
        {
            Lay(root, odd, plain, folders);
            docs.Delete("Alpha", "/" + plain); // a leading '/' is dropped, as before
            Assert.False(There(Path.Combine(root, plain)));
            Assert.True(There(Path.Combine(root, odd)));
            docs.Delete("Alpha", odd);
            Assert.False(There(Path.Combine(root, odd)));
        }
    }

    [Theory]
    [InlineData("notes.", "notes")]
    [InlineData("plan ", "plan")]
    [InlineData("a..", "a")]
    [InlineData("x. ", "x")]
    public void ReadWriteAndRename_ReachTheirOwnEntry(string odd, string plain)
    {
        Windows();
        var (db, docs, root) = Make();
        using (db)
        {
            Lay(root, odd, plain, folders: false);
            var read = docs.Read("Alpha", odd);
            Assert.Equal(("odd", odd, odd), ((string)read["text"]!, (string)read["name"]!, (string)read["path"]!));
            Assert.Equal("plain", (string)docs.Read("Alpha", plain)["text"]!);

            // An edit of the existing odd entry writes that entry.
            var written = docs.Write("Alpha", odd, "odd edited");
            Assert.Equal(odd, (string)written["path"]!);
            Assert.Equal("odd edited", Text(Path.Combine(root, odd)));
            Assert.Equal("plain", Text(Path.Combine(root, plain)));

            // Renaming the odd entry moves it, never the plain one.
            Assert.Throws<DocumentsException>(() => docs.Rename("Alpha", odd, plain)); // the plain name is already there
            var renamed = docs.Rename("Alpha", odd, "moved.md");
            Assert.Equal("moved.md", (string)renamed["path"]!);
            Assert.Equal("odd edited", Text(Path.Combine(root, "moved.md")));
            Assert.False(There(Path.Combine(root, odd)));
            Assert.Equal("plain", Text(Path.Combine(root, plain)));
        }
    }

    [Fact]
    public void AFileInAFolderNamedWithADot_IsReachedBesideTheSameFileInThePlainFolder()
    {
        Windows();
        var (db, docs, root) = Make();
        using (db)
        {
            File_(Path.Combine(root, "d.", "f"), "odd");
            File_(Path.Combine(root, "d", "f"), "plain");

            var inner = docs.List("Alpha", "d.");
            Assert.Equal("d.", (string)inner["path"]!);
            var entry = inner["entries"]!.AsArray().Single()!;
            Assert.Equal("d./f", (string)entry["path"]!);
            Assert.Equal("odd", (string)docs.Read("Alpha", "d./f")["text"]!);
            Assert.Equal("odd", (string)docs.Read("Alpha", @"d.\f")["text"]!);

            docs.Write("Alpha", "d./f", "odd edited");
            Assert.Equal("odd edited", Text(Path.Combine(root, "d.", "f")));
            Assert.Equal("plain", Text(Path.Combine(root, "d", "f")));

            docs.Delete("Alpha", (string)entry["path"]!);
            Assert.False(There(Path.Combine(root, "d.", "f")));
            Assert.Equal("plain", Text(Path.Combine(root, "d", "f")));
        }
    }

    /// <summary>Every entry List gives, its path sent back to Read and to Delete, reaches that entry and no other.</summary>
    [Fact]
    public void EveryListedPath_RoundTripsToItsOwnEntry()
    {
        Windows();
        string[] names = ["notes.", "notes", "plan ", "plan", "a..", "a", "x. ", "x"];
        var (db, docs, root) = Make();
        using (db)
        {
            foreach (var n in names) File_(Path.Combine(root, n), "text of " + n);
            File_(Path.Combine(root, "plans.", "in.md"), "in plans.");
            File_(Path.Combine(root, "plans", "in.md"), "in plans");
            File_(Path.Combine(root, "d.", "f"), "text of d./f");
            File_(Path.Combine(root, "d", "f"), "text of d/f");

            var listed = docs.List("Alpha", null)["entries"]!.AsArray()
                .Select(e => ((string)e!["name"]!, (string)e["path"]!, (bool)e["folder"]!)).ToList();
            Assert.Equal(names.Length + 4, listed.Count);
            foreach (var (name, path, folder) in listed)
            {
                Assert.Equal(name, path);
                if (folder)
                {
                    var inner = docs.List("Alpha", path)["entries"]!.AsArray().Single()!;
                    var innerPath = (string)inner["path"]!;
                    Assert.Equal(path + "/" + (string)inner["name"]!, innerPath);
                    var expected = name is "plans." or "plans" ? "in " + name : "text of " + name + "/f";
                    Assert.Equal(expected, (string)docs.Read("Alpha", innerPath)["text"]!);
                }
                else
                {
                    Assert.Equal("text of " + name, (string)docs.Read("Alpha", path)["text"]!);
                }
            }

            // Delete each listed entry in turn: only it goes; everything not yet deleted stays.
            var left = listed.Select(l => l.Item2).ToList();
            foreach (var (_, path, _) in listed)
            {
                docs.Delete("Alpha", path);
                left.Remove(path);
                Assert.False(There(Path.Combine(root, path)), $"'{path}' is still there");
                foreach (var other in left) Assert.True(There(Path.Combine(root, other)), $"deleting '{path}' removed '{other}'");
                Assert.Equal(left.OrderBy(p => p, StringComparer.Ordinal),
                    docs.List("Alpha", null)["entries"]!.AsArray().Select(e => (string)e!["path"]!).OrderBy(p => p, StringComparer.Ordinal));
            }
        }
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("./x")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("a//b")]
    [InlineData(@"a\\b")]
    [InlineData("C:x")]
    [InlineData("C:/x")]
    [InlineData(@"C:\x")]
    [InlineData(@"\\srv\s\x")]
    [InlineData("//srv/s/x")]
    [InlineData(@"\\?\C:\x")]
    [InlineData("notes:s")]
    [InlineData("notes::$DATA")]
    [InlineData("x/..")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a\0b")]
    public void APathThatCouldLeaveTheFolder_IsRefused_AndNothingIsTouched(string path)
    {
        var (db, docs, root) = Make();
        using (db)
        {
            File_(Path.Combine(root, "notes"), "notes");
            File_(Path.Combine(root, "a", "b"), "a/b");
            File_(Path.Combine(root, "b"), "b");
            File_(Path.Combine(root, "x"), "x");
            var outside = Path.Combine(Path.GetDirectoryName(root)!, "x");
            File_(outside, "outside");

            foreach (var call in new Action[]
                     {
                         () => docs.Delete("Alpha", path), () => docs.Read("Alpha", path), () => docs.Write("Alpha", path, "written"),
                         () => docs.List("Alpha", path), () => docs.Rename("Alpha", path, "renamed"),
                     })
            {
                var e = Assert.Throws<DocumentsException>(call);
                Assert.Equal("bad_path", e.Code);
            }

            Assert.Equal("notes", Text(Path.Combine(root, "notes")));
            Assert.Equal("a/b", Text(Path.Combine(root, "a", "b")));
            Assert.Equal("b", Text(Path.Combine(root, "b")));
            Assert.Equal("x", Text(Path.Combine(root, "x")));
            Assert.Equal("outside", Text(outside));
            Assert.False(There(Path.Combine(root, "renamed")));
        }
    }

    [Theory]
    [InlineData("new.")]
    [InlineData("new ")]
    [InlineData("dir./new.md")]
    [InlineData("dir /new.md")]
    public void WritingANewNameEndingInADotOrSpace_IsRefused_NeverMadeIntoItsNeighbour(string path)
    {
        Windows();
        var (db, docs, root) = Make();
        using (db)
        {
            File_(Path.Combine(root, "new"), "plain");
            File_(Path.Combine(root, "dir", "new.md"), "plain");
            var e = Assert.Throws<DocumentsException>(() => docs.Write("Alpha", path, "written"));
            Assert.Equal("bad_name", e.Code);
            Assert.Equal("plain", Text(Path.Combine(root, "new")));
            Assert.Equal("plain", Text(Path.Combine(root, "dir", "new.md")));
            Assert.Equal(["dir", "new"], docs.List("Alpha", null)["entries"]!.AsArray().Select(x => (string)x!["name"]!));
        }
    }

    [Theory]
    [InlineData("new.")]
    [InlineData("notes.")]
    public void ANewFolderOrUploadOrRenameNameEndingInADot_IsRefused(string name)
    {
        Windows();
        var (db, docs, root) = Make();
        using (db)
        {
            File_(Path.Combine(root, "notes"), "plain");
            File_(Path.Combine(root, "other"), "other");
            Assert.Equal("bad_name", Assert.Throws<DocumentsException>(() => docs.MakeFolder("Alpha", null, name)).Code);
            Assert.Equal("bad_name", Assert.Throws<DocumentsException>(() => docs.Upload("Alpha", null, name, Convert.ToBase64String([1]), replace: true)).Code);
            Assert.Equal("bad_name", Assert.Throws<DocumentsException>(() => docs.Rename("Alpha", "other", name)).Code);
            Assert.Equal("plain", Text(Path.Combine(root, "notes")));
            Assert.Equal("other", Text(Path.Combine(root, "other")));
        }
    }

    /// <summary>
    /// A new name with white space at either end is refused on every OS, never trimmed onto its neighbour (card 1015):
    /// Upload (replace or not), MakeFolder and Rename all answer bad_name, "notes", "notes " and "other" keep their bytes and
    /// nothing new is made.
    /// </summary>
    [Theory]
    [InlineData("notes ")]
    [InlineData(" notes")]
    [InlineData("notes\t")]
    // The next three are a trailing no-break space (U+00A0), a leading and a trailing ideographic space (U+3000).
    [InlineData("notes ")]
    [InlineData("　notes")]
    [InlineData("notes　")]
    [InlineData("notes  ")]
    [InlineData("notes. ")]
    [InlineData("notes .")]
    [InlineData(" ")]
    [InlineData("\t")]
    public void ANewNameWithWhiteSpaceAtEitherEnd_IsRefused_NeverTrimmedOntoItsNeighbour(string name)
    {
        // "notes ." ends in a dot (not a space): refused by the Windows trailing-dot rule; elsewhere it is its own name.
        if (name.EndsWith('.') && !OperatingSystem.IsWindows()) Assert.Skip("a name ending in a dot is a Windows rule");
        var (db, docs, root) = Make();
        using (db)
        {
            File_(Path.Combine(root, "notes"), "plain");
            File_(Path.Combine(root, "notes "), "odd");
            File_(Path.Combine(root, "other"), "other");
            var up = Convert.ToBase64String("up"u8.ToArray());

            foreach (var call in new Action[]
                     {
                         () => docs.Upload("Alpha", null, name, up, replace: true),
                         () => docs.Upload("Alpha", null, name, up, replace: false),
                         () => docs.MakeFolder("Alpha", null, name),
                         () => docs.Rename("Alpha", "other", name),
                     })
            {
                Assert.Equal("bad_name", Assert.Throws<DocumentsException>(call).Code);
            }

            Assert.Equal("plain", Text(Path.Combine(root, "notes")));
            Assert.Equal("odd", Text(Path.Combine(root, "notes ")));
            Assert.Equal("other", Text(Path.Combine(root, "other")));
            Assert.Equal(["notes", "notes ", "other"], Directory.GetFileSystemEntries(Raw(root)).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        }
    }

    [Fact]
    public void APlainNameUpload_StillWorks_AndReplacingNotes_WritesOnlyNotes_NeverItsSpacedNeighbour()
    {
        var (db, docs, root) = Make();
        using (db)
        {
            Assert.Equal("notes", (string)docs.Upload("Alpha", null, "notes", Convert.ToBase64String("first"u8.ToArray()), replace: false)["path"]!);
            Assert.Equal("first", Text(Path.Combine(root, "notes")));

            File_(Path.Combine(root, "notes "), "odd");
            Assert.Equal("notes", (string)docs.Upload("Alpha", null, "notes", Convert.ToBase64String("up"u8.ToArray()), replace: true)["path"]!);

            Assert.Equal("up", Text(Path.Combine(root, "notes")));
            Assert.Equal("odd", Text(Path.Combine(root, "notes ")));
            Assert.Equal(["notes", "notes "], Directory.GetFileSystemEntries(Raw(root)).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        }
    }
}
