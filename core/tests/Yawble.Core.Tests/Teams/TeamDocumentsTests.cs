using Yawble.Core.Credentials;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;
using TargetOs = Yawble.Core.Policy.TargetOs;

namespace Yawble.Core.Tests.Teams;

/// <summary>A team's documents: what the person browses and edits, and what the team's runs may write.</summary>
public class TeamDocumentsTests
{
    private static (TempDb Db, TeamDocuments Docs) Make()
    {
        var db = new TempDb();
        return (db, new TeamDocuments(new TeamRepos(db.Dir, db.ConnectionString)));
    }

    [Fact]
    public void ThePersonWritesReadsListsRenamesAndDeletes_InsideTheTeamsFolder()
    {
        var (db, docs) = Make();
        using (db)
        {
            docs.MakeFolder("Alpha", null, "specs");
            docs.Write("Alpha", "specs/login.md", "# Login\n\nPasswords are hashed.");
            docs.Write("Alpha", "notes.txt", "remember the cache");
            var upload = docs.Upload("Alpha", "specs", "diagram.png", Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47]), replace: false);
            var again = docs.Upload("Alpha", "specs", "diagram.png", Convert.ToBase64String([1, 2, 3]), replace: false);
            Assert.Equal("specs/diagram.png", upload["path"]!.GetValue<string>());
            Assert.Equal("specs/diagram (2).png", again["path"]!.GetValue<string>());

            var top = docs.List("Alpha", null)["entries"]!.AsArray().Select(e => (e!["name"]!.GetValue<string>(), e["folder"]!.GetValue<bool>())).ToArray();
            Assert.Equal([("specs", true), ("notes.txt", false)], top); // folders first

            var md = docs.Read("Alpha", "specs/login.md");
            Assert.Equal(("markdown", "# Login\n\nPasswords are hashed."), (md["kind"]!.GetValue<string>(), md["text"]!.GetValue<string>()));
            Assert.Equal("image", docs.Read("Alpha", "specs/diagram.png")["kind"]!.GetValue<string>());
            Assert.Equal("text", docs.Read("Alpha", "notes.txt")["kind"]!.GetValue<string>());

            docs.Rename("Alpha", "notes.txt", "todo.txt");
            Assert.Throws<DocumentsException>(() => docs.Rename("Alpha", "todo.txt", "specs"));
            docs.Delete("Alpha", "specs");
            Assert.Equal(["todo.txt"], docs.List("Alpha", null)["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()));
            Assert.Throws<DocumentsException>(() => docs.Delete("Alpha", ""));
        }
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("specs/../../escape.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("..")]
    public void APathThatWouldLeaveTheFolderIsRefused(string path)
    {
        var (db, docs) = Make();
        using (db)
        {
            var e = Assert.Throws<DocumentsException>(() => docs.Write("Alpha", path, "x"));
            Assert.Equal("bad_path", e.Code);
        }
    }

    [Fact]
    public void ALinkInsideTheFolderIsNotFollowed()
    {
        var (db, docs) = Make();
        using (db)
        {
            var root = docs.Root("Alpha");
            var outside = Directory.CreateTempSubdirectory("yawble-outside-").FullName;
            try
            {
                try { Directory.CreateSymbolicLink(Path.Combine(root, "elsewhere"), outside); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // no symlink right here
                Assert.Equal("bad_path", Assert.Throws<DocumentsException>(() => docs.Write("Alpha", "elsewhere/x.txt", "x")).Code);
                Assert.DoesNotContain(docs.List("Alpha", null)["entries"]!.AsArray(), e => e!["name"]!.GetValue<string>() == "elsewhere");
            }
            finally
            {
                Directory.Delete(outside, true);
            }
        }
    }

    [Fact]
    public void ACloudFileOrFolderIsListed_AndOneWithALinkTagIsNot()
    {
        var (db, docs) = Make();
        using (db)
        {
            var root = docs.Root("Alpha");
            foreach (var folder in new[] { "cloud", "junction", "unreadable" }) Directory.CreateDirectory(Path.Combine(root, folder));
            foreach (var file in new[] { "placeholder.pdf", "link.txt", "plain.txt" }) File.WriteAllText(Path.Combine(root, file), "x");
            bool Is(string p, string name) =>
                string.Equals(Path.GetFullPath(p), Path.GetFullPath(Path.Combine(root, name)), StringComparison.OrdinalIgnoreCase);
            Yawble.Core.Ops.PathLinks.SeenWithReparseTag.Value = p =>
                Is(p, "cloud") || Is(p, "placeholder.pdf") ? 0x9000001A
                : Is(p, "junction") ? 0xA0000003
                : Is(p, "link.txt") ? 0xA000000C
                : Is(p, "unreadable") ? throw new IOException("the tag cannot be read")
                : null;
            try
            {
                var names = docs.List("Alpha", null)["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()).ToArray();
                Assert.Equal(["cloud", "placeholder.pdf", "plain.txt"], names);
            }
            finally { Yawble.Core.Ops.PathLinks.SeenWithReparseTag.Value = null; }
        }
    }

    [Theory]
    [InlineData(0xA000000CU)] // symbolic link
    [InlineData(0xA0000003U)] // junction
    [InlineData(null)] // the tag cannot be read
    public void APathThroughAFolderWithALinkTag_IsRefused_AndThroughACloudFolderIsReadAndWritten(uint? tag)
    {
        var (db, docs) = Make();
        using (db)
        {
            var root = docs.Root("Alpha");
            foreach (var folder in new[] { "linked", "cloud" }) Directory.CreateDirectory(Path.Combine(root, folder));
            File.WriteAllText(Path.Combine(root, "linked", "behind.md"), "behind");
            File.WriteAllText(Path.Combine(root, "cloud", "photo.md"), "in the cloud");
            bool Is(string p, string name) =>
                string.Equals(Path.GetFullPath(p), Path.GetFullPath(Path.Combine(root, name)), StringComparison.OrdinalIgnoreCase);
            Yawble.Core.Ops.PathLinks.SeenWithReparseTag.Value = p =>
                Is(p, "linked") ? tag ?? throw new IOException("the tag cannot be read")
                : Is(p, "cloud") || Is(p, Path.Combine("cloud", "photo.md")) ? 0x9000001A
                : null;
            try
            {
                foreach (var refused in new Action[]
                {
                    () => docs.Read("Alpha", "linked/behind.md"),
                    () => docs.Write("Alpha", "linked/new.md", "x"),
                    () => docs.List("Alpha", "linked"),
                    () => docs.Upload("Alpha", "linked", "u.txt", Convert.ToBase64String([1]), replace: false),
                })
                    Assert.Contains("goes through a link, which is not followed", Assert.Throws<DocumentsException>(refused).Message);

                Assert.Equal("in the cloud", docs.Read("Alpha", "cloud/photo.md")["text"]!.GetValue<string>());
                docs.Write("Alpha", "cloud/notes.md", "written");
                Assert.Equal(["notes.md", "photo.md"],
                    docs.List("Alpha", "cloud")["entries"]!.AsArray().Select(e => e!["name"]!.GetValue<string>()));
            }
            finally { Yawble.Core.Ops.PathLinks.SeenWithReparseTag.Value = null; }
            Assert.Equal(["behind.md"], Directory.GetFiles(Path.Combine(root, "linked")).Select(Path.GetFileName));
        }
    }

    [Fact]
    public void AnUploadWhoseNameIsALink_NeverWritesWhatTheLinkPointsAt()
    {
        var (db, docs) = Make();
        using (db)
        {
            var root = docs.Root("Alpha");
            var outside = Directory.CreateTempSubdirectory("yawble-outside-").FullName;
            try
            {
                var theirs = Path.Combine(outside, "report.txt");
                File.WriteAllText(theirs, "the person's own");
                var notThere = Path.Combine(outside, "not-there.txt");
                try
                {
                    File.CreateSymbolicLink(Path.Combine(root, "report.txt"), theirs);
                    File.CreateSymbolicLink(Path.Combine(root, "new.txt"), notThere);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // no symlink right here

                // Replacing the name replaces the link itself.
                docs.Upload("Alpha", null, "report.txt", Convert.ToBase64String([1, 2, 3]), replace: true);
                Assert.Equal("the person's own", File.ReadAllText(theirs));
                Assert.Null(new FileInfo(Path.Combine(root, "report.txt")).LinkTarget);
                Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(root, "report.txt")));

                // A link that points at nothing is still a name that is taken: the upload gets the next one.
                var added = docs.Upload("Alpha", null, "new.txt", Convert.ToBase64String([4, 5]), replace: false);
                Assert.Equal("new (2).txt", added["path"]!.GetValue<string>());
                Assert.False(File.Exists(notThere));
            }
            finally
            {
                Directory.Delete(outside, true);
            }
        }
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("what?")]
    [InlineData("..")]
    [InlineData("")]
    public void ANameWithAPathOrAReservedCharacterIsRefused(string name)
    {
        var (db, docs) = Make();
        using (db) Assert.Equal("bad_name", Assert.Throws<DocumentsException>(() => docs.MakeFolder("Alpha", null, name)).Code);
    }

    [Fact]
    public void ARunGetsItsOwnTeamsDocuments_ReadWrite_AndNoOtherFolder()
    {
        var run = PolicyFixtures.Run(TargetOs.Linux, CredentialMode.ClaudeSubscription);
        var mine = run with { Layout = run.Layout with { TeamDocuments = run.Layout.TeamDocumentsCandidate } };
        var compiled = SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, mine);
        Assert.Empty(SandboxRequestInvariants.Check(compiled, mine));
        var rw = compiled.Request["filesystem"]!["readwritePaths"]!.AsArray().Select(n => n!.GetValue<string>());
        Assert.Contains(mine.Layout.TeamDocumentsCandidate, rw);
        var env = compiled.Request["process"]!["env"]!.AsArray().Select(e => e!.GetValue<string>());
        Assert.Contains($"YAWBLE_TEAM_DOCS={mine.Layout.TeamDocumentsCandidate}", env);

        // Pointed anywhere else (another team's documents), the compiler refuses the request.
        var other = run with { Layout = run.Layout with { TeamDocuments = run.Layout.TeamDocumentsCandidate.Replace("/documents", "-other/documents") } };
        var refused = Assert.Throws<InvalidOperationException>(() => SandboxRequestCompiler.Compile(PolicyFixtures.Global, null, null, other));
        Assert.Contains("not this member's team's", refused.Message);
    }
}
