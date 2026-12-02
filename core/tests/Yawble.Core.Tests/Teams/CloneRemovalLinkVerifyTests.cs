using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The verify of the link-safe clone removal: every removal path that uses <see cref="TreeRemoval"/>, each
/// with a link inside what it removes. Bypass inputs, up front:
/// <list type="bullet">
/// <item>RemoveExtra (the reference checkout, the shared view and every member's clone of the repository), each holding a
/// folder link 4 deep and one whose reparse tag cannot be read;</item>
/// <item>RemoveCloneQuietly both ways (a failed add of a cloned repository, with and without an empty folder there
/// before), a link 5 deep with an unreadable tag and a link named for the clone's parent;</item>
/// <item>MakeMain's clean-up of the added repository's shared view, with a link inside;</item>
/// <item>team delete (BusEngine.DeleteTeamAsync: links in a member's clone, home and the documents; and the team's folder
/// itself a link);</item>
/// <item>member reset (ClearHome: home and tmp emptied; RemoveClone: repo and repos removed; ClearDocuments), with a link in
/// each, and with home and repo themselves links;</item>
/// <item>CloneFromAddressAsync (through AddExtraAsync and CloneForTeamAsync) with the target already a link to an empty
/// folder, to a folder with content, and dangling (nothing there): refused before any clone, nothing behind it changed.</item>
/// </list>
/// A link is a plain folder or file that <see cref="PathLinks.SeenAsLink"/> (or an unreadable
/// <see cref="PathLinks.SeenWithReparseTag"/>) reports as one; what is inside a fake folder link stands for what is
/// behind a real one. Asserted each time: the bytes and ReadOnly attribute behind the link stay, nothing at or below it is
/// listed by the removal, and the rest goes. git clone is <see cref="TeamRepos.CloneSeam"/>; everything is under TestTemp.
/// </summary>
public sealed class CloneRemovalLinkVerifyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Url = "https://git.example.invalid/owner/lib.git";
    private const string MainUrl = "https://git.example.invalid/owner/svc.git";

    private readonly TempDb _db = new();
    private TeamRepos _repos = null!;
    private BusEngine _bus = null!;
    private readonly List<string> _links = [];
    private readonly List<string> _unreadable = [];
    private readonly List<string> _listed = [];
    private readonly List<string> _log = [];
    private int _clones;

    public async ValueTask InitializeAsync()
    {
        _repos = new TeamRepos(_db.Dir, _db.ConnectionString, log: line => { lock (_log) _log.Add(line); })
        {
            CloneSeam = (url, target, ct) =>
            {
                Interlocked.Increment(ref _clones);
                Directory.CreateDirectory(target);
                AgentGit.Host(target, "init", "-q", "-b", "trunk");
                File.WriteAllText(Path.Combine(target, "README.md"), "# lib\n");
                AgentGit.Host(target, "add", "README.md");
                AgentGit.Host(target, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
                return Task.FromResult(new GitResult(0, "", ""));
            },
        };
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { Repos = _repos, IdleOffer = false });
        await _bus.CreateTeamAsync("Alpha", ct: Ct);
        await _bus.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await _bus.AddMemberAsync("Alpha", "Ben", ct: Ct);
    }

    public async ValueTask DisposeAsync()
    {
        PathLinks.SeenAsLink.Value = null;
        PathLinks.SeenWithReparseTag.Value = null;
        TreeRemoval.Listing.Value = null;
        await _bus.DisposeAsync();
        foreach (var f in Directory.EnumerateFiles(_db.Dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            File.SetAttributes(f, FileAttributes.Normal);
        _db.Dispose();
    }

    /// <summary>The seams, set in the test's own flow (they reach the removal through Task.Run, which carries the context).</summary>
    private void Arm()
    {
        PathLinks.SeenAsLink.Value = p => { lock (_links) return _links.Any(l => Same(l, p)); };
        PathLinks.SeenWithReparseTag.Value = p => { lock (_unreadable) if (_unreadable.Any(l => Same(l, p))) throw new IOException("tag unreadable"); return null; };
        TreeRemoval.Listing.Value = d => { lock (_listed) _listed.Add(Path.GetFullPath(d)); };
    }

    private static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    private long TeamId
    {
        get
        {
            using var store = _db.OpenStore();
            return store.TeamIdOf("Alpha")!.Value;
        }
    }

    /// <summary>A fake folder link at <paramref name="link"/> holding a read-only file, a writable one and a subfolder.</summary>
    private string Link(string link, bool unreadableTag = false)
    {
        Directory.CreateDirectory(Path.Combine(link, "sub"));
        File.WriteAllText(Path.Combine(link, "keep.txt"), "behind the link");
        File.SetAttributes(Path.Combine(link, "keep.txt"), FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(link, "sub", "deep.txt"), "deep behind");
        if (unreadableTag) lock (_unreadable) _unreadable.Add(link);
        else lock (_links) _links.Add(link);
        return link;
    }

    /// <summary>A plain folder as git leaves it: a read-only object and a file.</summary>
    private static void Plain(string folder)
    {
        Directory.CreateDirectory(Path.Combine(folder, ".git", "objects", "ab"));
        var obj = Path.Combine(folder, ".git", "objects", "ab", "cdef");
        File.WriteAllText(obj, "object");
        File.SetAttributes(obj, FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(folder, "plain.txt"), "plain");
    }

    private void AssertBehindAndNotEntered(string link)
    {
        var keep = Path.Combine(link, "keep.txt");
        Assert.True(File.Exists(keep), "a file behind the link was deleted: " + keep);
        Assert.Equal("behind the link", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute behind the link was cleared: " + keep);
        Assert.Equal("deep behind", File.ReadAllText(Path.Combine(link, "sub", "deep.txt")));
        var full = Path.GetFullPath(link);
        lock (_listed)
            Assert.DoesNotContain(_listed, d => Same(d, full) || d.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertPlainGone(string folder)
    {
        Assert.False(Directory.Exists(Path.Combine(folder, ".git")), "the read-only git objects are left in " + folder);
        Assert.False(File.Exists(Path.Combine(folder, "plain.txt")), "a plain file is left in " + folder);
    }

    private void FailExtraInsert()
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TRIGGER fail_962 BEFORE INSERT ON team_extra_repos BEGIN SELECT RAISE(ABORT, 'injected-962'); END;";
        cmd.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- RemoveExtra

    [Fact]
    public async Task RemoveExtra_ALinkInTheReferenceTheSharedViewAndEachMembersClone_IsNeverEntered()
    {
        await _repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, Ct);
        Arm();
        var folders = new[]
        {
            _repos.ReferencePath("Alpha", "lib"), _repos.ExtraSharedPath("Alpha", "lib"),
            _repos.ExtraClonePath("Alpha", "Ada", "lib"), _repos.ExtraClonePath("Alpha", "Ben", "lib"),
        };
        var links = new List<string>();
        foreach (var f in folders)
        {
            Plain(f);
            links.Add(Link(Path.Combine(f, "a", "b", "c", "vendor")));
            links.Add(Link(Path.Combine(f, "x", "cache"), unreadableTag: true));
        }

        var left = _repos.RemoveExtra(TeamId, "Alpha", ["Manager", "Ada", "Ben"], "lib");

        foreach (var l in links) AssertBehindAndNotEntered(l);
        foreach (var f in folders) AssertPlainGone(f);
        Assert.Equal(links.Count, left.Count(l => l.Contains("vendor", StringComparison.Ordinal) || l.Contains("cache", StringComparison.Ordinal)));
        Assert.True(File.Exists(Path.Combine(_repos.ExtraClonePathFor("Alpha", "lib"), "README.md")), "the repository itself was touched");
    }

    // ---------------------------------------------------------------- RemoveCloneQuietly, both ways

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFailedAdd_RemoveCloneQuietly_ALinkFiveDeepWithAnUnreadableTag_AndOneNamedForTheParent_AreNeverEntered(bool emptyFolderBefore)
    {
        Arm();
        var target = _repos.ExtraClonePathFor("Alpha", "lib");
        if (emptyFolderBefore) Directory.CreateDirectory(target);
        FailExtraInsert();
        // The links are made once the clone ran: a seam wrapping the clone.
        var deep = Path.Combine(target, "a", "b", "c", "d", "vendor");
        var up = Path.Combine(target, "parent");
        var repos = new TeamRepos(_db.Dir, _db.ConnectionString, log: line => { lock (_log) _log.Add(line); })
        {
            CloneSeam = async (url, t, ct) =>
            {
                var r = await _repos.CloneSeam!(url, t, ct);
                Link(deep, unreadableTag: true);
                Link(up);
                return r;
            },
        };

        await Assert.ThrowsAsync<SqliteException>(() => repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, Ct));

        AssertBehindAndNotEntered(deep);
        AssertBehindAndNotEntered(up);
        Assert.False(Directory.Exists(Path.Combine(target, ".git")), "the clone's .git is left");
        Assert.False(File.Exists(Path.Combine(target, "README.md")));
        lock (_listed) Assert.Contains(_listed, d => Same(d, Path.Combine(target, "a", "b", "c", "d")));
        lock (_log) Assert.Contains(_log, l => l.Contains("could not remove", StringComparison.Ordinal) && l.Contains("vendor", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- MakeMain's clean-up

    [Fact]
    public async Task MakeMain_TheSharedViewOfTheAddedRepository_ALinkInItIsNeverEntered()
    {
        // A team of its own, as MakeMainTests makes it (no bus, the person's repository as main).
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team("Gamma");
        var main = PlainRepo(f.Db.Dir, "service");
        var cloud = PlainRepo(f.Db.Dir, "cloud");
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Gamma", main, Ct);
        await f.Repos.AddExtraAsync(ada.TeamId, "Gamma", "cloud", cloud, null, writable: true, Ct);
        Arm();
        var shared = f.Repos.ExtraSharedPath("Gamma", "cloud");
        Plain(shared);
        var link = Link(Path.Combine(shared, "objects", "pack", "vendor"));
        var unreadable = Link(Path.Combine(shared, "hooks", "x"), unreadableTag: true);
        try
        {
            await f.Repos.MakeMainAsync(ada.TeamId, "Gamma", "cloud", _ => Task.FromResult<IReadOnlyList<string>>([]), Ct);

            Assert.Equal(cloud, f.Repos.RepoOf(ada.TeamId)!.Path);
            AssertBehindAndNotEntered(link);
            AssertBehindAndNotEntered(unreadable);
            AssertPlainGone(shared);
            Assert.True(File.Exists(Path.Combine(cloud, "cloud.txt")));
            Assert.True(File.Exists(Path.Combine(main, "service.txt")));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(f.Db.Dir, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
                File.SetAttributes(file, FileAttributes.Normal);
        }
    }

    private static string PlainRepo(string under, string name)
    {
        var dir = Path.Combine(under, name);
        Directory.CreateDirectory(dir);
        AgentGit.Host(dir, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(dir, name + ".txt"), name);
        AgentGit.Host(dir, "add", name + ".txt");
        AgentGit.Host(dir, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial " + name);
        return dir;
    }

    // ---------------------------------------------------------------- team delete

    [Fact]
    public async Task DeletingATeam_LinksInAClone_AHome_AndTheDocuments_AreNeverEntered_TheRestGoes()
    {
        Arm();
        var root = _repos.TeamRoot("Alpha");
        var ada = _repos.MemberRoot("Alpha", "Ada");
        Plain(Path.Combine(ada, "repo"));
        Plain(Path.Combine(ada, "home"));
        var links = new[]
        {
            Link(Path.Combine(ada, "repo", "node_modules", "a", "b", "pkg")),
            Link(Path.Combine(ada, "home", ".cache"), unreadableTag: true),
            Link(Path.Combine(root, TeamDocuments.Folder, "linked")),
        };

        var left = await _bus.DeleteTeamAsync("Alpha", Ct);

        foreach (var l in links) AssertBehindAndNotEntered(l);
        AssertPlainGone(Path.Combine(ada, "repo"));
        AssertPlainGone(Path.Combine(ada, "home"));
        Assert.NotEmpty(left);
        lock (_listed) Assert.Contains(_listed, d => Same(d, root));
    }

    [Fact]
    public async Task DeletingATeam_TheTeamsFolderItselfALink_NothingBehindItChanges()
    {
        Arm();
        var root = _repos.TeamRoot("Alpha");
        Plain(Path.Combine(root, "members", "Ada", "repo"));
        Link(root);

        var left = await _bus.DeleteTeamAsync("Alpha", Ct);

        AssertBehindAndNotEntered(root);
        Assert.True(File.Exists(Path.Combine(root, "members", "Ada", "repo", "plain.txt")));
        Assert.Contains(left, l => l.Contains("is a link", StringComparison.Ordinal));
        lock (_listed) Assert.Empty(_listed);
    }

    // ---------------------------------------------------------------- member reset

    [Fact]
    public async Task AMemberReset_LinksInHomeTmpRepoReposAndDocuments_AreNeverEntered_TheRestIsCleared()
    {
        Arm();
        var ada = _repos.MemberRoot("Alpha", "Ada");
        var docs = Path.Combine(_repos.TeamRoot("Alpha"), TeamDocuments.Folder);
        foreach (var f in new[] { "home", "tmp", "repo", Path.Combine("repos", "lib") }) Plain(Path.Combine(ada, f));
        Plain(docs);
        var links = new[]
        {
            Link(Path.Combine(ada, "home", ".config", "gh")),
            Link(Path.Combine(ada, "tmp", "x", "y", "z", "scratch"), unreadableTag: true),
            Link(Path.Combine(ada, "repo", "a", "b", "c", "vendor")),
            Link(Path.Combine(ada, "repos", "lib", "deps")),
            Link(Path.Combine(docs, "reports", "linked")),
        };
        var ben = _repos.MemberRoot("Alpha", "Ben");
        Plain(Path.Combine(ben, "home"));

        var result = await _bus.ResetTeamAsync("Alpha", ["Ada"], new TeamResetOptions(true, true, true, true), Ct);

        foreach (var l in links) AssertBehindAndNotEntered(l);
        foreach (var f in new[] { "home", "tmp", "repo", Path.Combine("repos", "lib") }) AssertPlainGone(Path.Combine(ada, f));
        AssertPlainGone(docs);
        Assert.True(Directory.Exists(Path.Combine(ada, "home")));
        Assert.True(File.Exists(Path.Combine(ben, "home", "plain.txt")), "Ben was not picked");
        Assert.NotEmpty(result.Left);
    }

    [Fact]
    public async Task AMemberReset_HomeAndRepoThemselvesLinks_NothingBehindThemChanges()
    {
        Arm();
        var ada = _repos.MemberRoot("Alpha", "Ada");
        var home = Link(Path.Combine(ada, "home"));
        var repo = Link(Path.Combine(ada, "repo"));
        var tmp = Link(Path.Combine(ada, "tmp"), unreadableTag: true);

        var result = await _bus.ResetTeamAsync("Alpha", ["Ada"], new TeamResetOptions(true, true, true, false), Ct);

        AssertBehindAndNotEntered(home);
        AssertBehindAndNotEntered(repo);
        AssertBehindAndNotEntered(tmp);
        Assert.Contains(result.Left, l => l.Contains("is a link", StringComparison.Ordinal));
        lock (_listed) Assert.Empty(_listed);
    }

    // ---------------------------------------------------------------- real links (a junction, or a directory symbolic link where junctions are refused)

    /// <summary>A real folder outside the app's folders with a read-only file, and a real link to it at <paramref name="link"/>; false when this machine makes neither.</summary>
    private bool RealLinkToOutside(string link, out string outside)
    {
        outside = Path.Combine(_db.Dir, "outside-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(outside, "sub"));
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "behind the link");
        File.SetAttributes(Path.Combine(outside, "keep.txt"), FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(outside, "sub", "deep.txt"), "deep behind");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        if (OperatingSystem.IsWindows() && TestFiles.TryCreateJunction(link, outside)) return true;
        try { Directory.CreateSymbolicLink(link, outside); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    [Fact]
    public async Task Real_DeletingATeam_ALinkInAMembersCloneToAFolderOutside_IsRemovedItself_TheFolderOutsideStays()
    {
        var link = Path.Combine(_repos.MemberRoot("Alpha", "Ada"), "repo", "node_modules", "pkg");
        Plain(Path.Combine(_repos.MemberRoot("Alpha", "Ada"), "repo"));
        if (!RealLinkToOutside(link, out var outside)) Assert.Skip("this file system refuses junctions and directory symbolic links here; run on a real host");

        var left = await _bus.DeleteTeamAsync("Alpha", Ct);

        Assert.Empty(left);
        Assert.False(Directory.Exists(_repos.TeamRoot("Alpha")));
        Assert.Equal("behind the link", File.ReadAllText(Path.Combine(outside, "keep.txt")));
        Assert.True(File.GetAttributes(Path.Combine(outside, "keep.txt")).HasFlag(FileAttributes.ReadOnly), "the read-only attribute behind the link was cleared");
        Assert.Equal("deep behind", File.ReadAllText(Path.Combine(outside, "sub", "deep.txt")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_AFailedAdd_ALinkInTheCloneToAFolderOutside_IsRemovedItself_TheFolderOutsideStays(bool emptyFolderBefore)
    {
        var target = _repos.ExtraClonePathFor("Alpha", "lib");
        if (emptyFolderBefore) Directory.CreateDirectory(target);
        FailExtraInsert();
        string? outside = null;
        var made = false;
        var repos = new TeamRepos(_db.Dir, _db.ConnectionString)
        {
            CloneSeam = async (url, t, ct) =>
            {
                var r = await _repos.CloneSeam!(url, t, ct);
                made = RealLinkToOutside(Path.Combine(t, "a", "b", "c", "vendor"), out var o);
                outside = o;
                return r;
            },
        };

        await Assert.ThrowsAsync<SqliteException>(() => repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, Ct));
        if (!made) Assert.Skip("this file system refuses junctions and directory symbolic links here; run on a real host");

        Assert.Equal("behind the link", File.ReadAllText(Path.Combine(outside!, "keep.txt")));
        Assert.True(File.GetAttributes(Path.Combine(outside!, "keep.txt")).HasFlag(FileAttributes.ReadOnly), "the read-only attribute behind the link was cleared");
        Assert.Equal("deep behind", File.ReadAllText(Path.Combine(outside!, "sub", "deep.txt")));
        if (emptyFolderBefore) Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        else Assert.False(Directory.Exists(target), "the clone is left at " + target);
    }

    [Fact]
    public async Task Real_ACloneTargetAlreadyALinkToAFolderOutside_IsRefusedBeforeAnyClone()
    {
        var target = _repos.ExtraClonePathFor("Alpha", "lib");
        if (!RealLinkToOutside(target, out var outside)) Assert.Skip("this file system refuses junctions and directory symbolic links here; run on a real host");
        try
        {
            var e = await Assert.ThrowsAsync<ArgumentException>(() => _repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, Ct));
            Assert.Contains("is a link", e.Message, StringComparison.Ordinal);
            Assert.Equal(0, _clones);
            Assert.Equal(["keep.txt", "sub"], Directory.EnumerateFileSystemEntries(outside).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray());
        }
        finally { Directory.Delete(target); } // the link itself
    }

    // ---------------------------------------------------------------- a clone target that is already a link

    [Theory]
    [InlineData("extra", "empty")]
    [InlineData("extra", "content")]
    [InlineData("extra", "dangling")]
    [InlineData("main", "empty")]
    [InlineData("main", "content")]
    [InlineData("main", "dangling")]
    public async Task ACloneTargetAlreadyALink_IsRefusedBeforeAnyClone_NothingBehindItChanges(string which, string kind)
    {
        Arm();
        var target = which == "extra" ? _repos.ExtraClonePathFor("Alpha", "lib") : _repos.ClonePathFor("Beta");
        switch (kind)
        {
            case "empty": Directory.CreateDirectory(target); lock (_links) _links.Add(target); break;
            case "content": Link(target); break;
            default: lock (_links) _links.Add(target); break; // a dangling link: the listing shows it, nothing is behind it
        }

        var e = which == "extra"
            ? await Assert.ThrowsAsync<ArgumentException>(() => _repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, Ct))
            : await Assert.ThrowsAsync<ArgumentException>(() => _repos.CloneForTeamAsync("Beta", MainUrl, Ct));

        Assert.Contains("is a link", e.Message, StringComparison.Ordinal);
        Assert.Equal(0, _clones);
        lock (_listed) Assert.Empty(_listed);
        switch (kind)
        {
            case "empty": Assert.Empty(Directory.EnumerateFileSystemEntries(target)); break;
            case "content":
                AssertBehindAndNotEntered(target);
                Assert.Equal(2, Directory.EnumerateFileSystemEntries(target).Count());
                break;
            default: Assert.False(Directory.Exists(target)); break;
        }
    }
}
