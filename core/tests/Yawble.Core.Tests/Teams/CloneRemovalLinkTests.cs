using Microsoft.Data.Sqlite;
using Yawble.Core.Ops;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A clone the app made from an address and then removes (a later step of adding it failed) is removed without ever
/// following a link inside it. The sandbox cannot make junctions or symbolic links, so a link is a plain file or folder
/// that <see cref="PathLinks.SeenAsLink"/> reports as one, "pointing at nothing": what is inside a fake folder link
/// stands for what would be behind a real one. Bypass inputs, up front: a folder link right inside the clone holding a
/// read-only file, a writable file and a subfolder; the same nested deep (clone\a\b\vendor); an empty folder link; a
/// read-only file link; the clone's own folder seen as a link once the clone ran; each with and without an empty folder
/// at the target before the clone; the main clone (CloneForTeamAsync) failing part-way; a refused clone target that is
/// already a link. Asserted each time: what is behind the link keeps its bytes and ReadOnly attribute, nothing at or below
/// the link is listed by the removal (<see cref="TreeRemoval.Listing"/>), the link itself goes when it can (a fake folder
/// link that holds files cannot go without a walk, so it stays, reported), and everything else of the clone goes,
/// including git's read-only objects. git clone is <see cref="TeamRepos.CloneSeam"/>; everything is under TestTemp.
/// </summary>
public sealed class CloneRemovalLinkTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Url = "https://git.example.invalid/owner/lib.git";
    private const string MainUrl = "https://git.example.invalid/owner/svc.git";

    private readonly TeamsFixture _f = new();
    private readonly TeamRepos _repos;
    private readonly long _teamId;
    private readonly List<string> _links = [];
    private readonly List<string> _listed = [];
    private Action<string>? _afterClone;
    private bool _cloneFails;

    public CloneRemovalLinkTests()
    {
        _teamId = _f.Team().Manager.TeamId;
        _repos = new TeamRepos(_f.AppRoot, _f.Db.ConnectionString, log: line => { lock (_f.Log) _f.Log.Add(line); })
        {
            CloneSeam = (url, target, ct) =>
            {
                Directory.CreateDirectory(target);
                AgentGit.Host(target, "init", "-q", "-b", "trunk");
                File.WriteAllText(Path.Combine(target, "README.md"), "# lib\n");
                AgentGit.Host(target, "add", "README.md");
                AgentGit.Host(target, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
                _afterClone?.Invoke(target);
                return Task.FromResult(_cloneFails ? new GitResult(128, "", "fatal: the remote end hung up") : new GitResult(0, "", ""));
            },
        };
    }

    /// <summary>The seams, set in the test's own flow (an AsyncLocal set in the constructor need not reach the test method).</summary>
    private void Arm()
    {
        PathLinks.SeenAsLink.Value = path => { lock (_links) return _links.Any(l => Same(l, path)); };
        TreeRemoval.Listing.Value = dir => { lock (_listed) _listed.Add(Path.GetFullPath(dir)); };
    }

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        TreeRemoval.Listing.Value = null;
        foreach (var f in Directory.EnumerateFiles(_f.Db.Dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        _f.Dispose();
    }

    private static bool Same(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private string Target => _repos.ExtraClonePathFor("Alpha", "lib");

    private void FailInsert()
    {
        using var c = new SqliteConnection(_f.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TRIGGER fail_940 BEFORE INSERT ON team_extra_repos BEGIN SELECT RAISE(ABORT, 'injected-940'); END;";
        cmd.ExecuteNonQuery();
    }

    private Task<ExtraRepo> AddAsync() => _repos.AddExtraAsync(_teamId, "Alpha", null, null, Url, writable: true, Ct);

    /// <summary>A fake folder link at <paramref name="link"/>: a read-only file, a writable file and a subfolder "behind" it.</summary>
    private void FolderLinkWithContent(string link)
    {
        Directory.CreateDirectory(Path.Combine(link, "sub"));
        File.WriteAllText(Path.Combine(link, "keep.txt"), "behind the link");
        File.SetAttributes(Path.Combine(link, "keep.txt"), FileAttributes.ReadOnly);
        File.WriteAllText(Path.Combine(link, "free.txt"), "also behind");
        File.WriteAllText(Path.Combine(link, "sub", "deep.txt"), "deep behind");
        lock (_links) _links.Add(link);
    }

    private static void AssertBehindIntact(string link)
    {
        var keep = Path.Combine(link, "keep.txt");
        Assert.True(File.Exists(keep), "a file behind the link was deleted: " + keep);
        Assert.Equal("behind the link", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute of a file behind the link was cleared");
        Assert.Equal("also behind", File.ReadAllText(Path.Combine(link, "free.txt")));
        Assert.Equal("deep behind", File.ReadAllText(Path.Combine(link, "sub", "deep.txt")));
    }

    /// <summary>The removal listed the clone (it walked it) but nothing at or below <paramref name="link"/>.</summary>
    private void AssertNotEntered(string link, string? walked = null)
    {
        var full = Path.GetFullPath(link);
        lock (_listed)
        {
            if (walked is not null) Assert.Contains(_listed, d => Same(d, walked));
            Assert.DoesNotContain(_listed, d => Same(d, full) || d.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Only the path down to <paramref name="link"/> is left in the clone (its folders, nothing else).</summary>
    private static void AssertOnlyTheLinkLeft(string clone, string link)
    {
        var keep = Path.GetFullPath(link);
        foreach (var entry in Directory.EnumerateFileSystemEntries(clone, "*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 }))
        {
            var full = Path.GetFullPath(entry);
            if (Same(full, keep)) continue;
            Assert.True(keep.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), "left in the clone: " + full);
            AssertOnlyTheLinkLeft(full, link);
        }
    }

    private void AssertLogged(string what)
    {
        lock (_f.Log) Assert.Contains(_f.Log, l => l.Contains("could not remove", StringComparison.Ordinal) && l.Contains(what, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- a folder link with content inside the clone

    [Theory]
    [InlineData(false, "vendor")]
    [InlineData(true, "vendor")]
    [InlineData(false, "a/b/vendor")]
    [InlineData(true, "a/b/vendor")]
    public async Task AFolderLinkInsideTheClone_IsNeverEntered_WhatIsBehindItStays_TheRestOfTheCloneGoes(bool emptyFolderBefore, string where)
    {
        Arm();
        if (emptyFolderBefore) Directory.CreateDirectory(Target);
        var link = Path.Combine(Target, where.Replace('/', Path.DirectorySeparatorChar));
        _afterClone = _ => FolderLinkWithContent(link);
        FailInsert();

        await Assert.ThrowsAsync<SqliteException>(AddAsync);

        AssertBehindIntact(link);
        AssertNotEntered(link, walked: Target);
        AssertOnlyTheLinkLeft(Target, link);
        Assert.False(Directory.Exists(Path.Combine(Target, ".git")), "the clone's .git (read-only objects) is left");
        AssertLogged("vendor");
    }

    [Theory]
    [InlineData(false, "vendor")]
    [InlineData(true, "vendor")]
    [InlineData(false, "a/b/vendor")]
    [InlineData(true, "a/b/vendor")]
    public async Task AnEmptyFolderLinkInsideTheClone_IsRemovedItself_TheCloneGoesOrIsEmptied(bool emptyFolderBefore, string where)
    {
        Arm();
        if (emptyFolderBefore) Directory.CreateDirectory(Target);
        var link = Path.Combine(Target, where.Replace('/', Path.DirectorySeparatorChar));
        _afterClone = _ =>
        {
            Directory.CreateDirectory(link);
            lock (_links) _links.Add(link);
        };
        FailInsert();

        await Assert.ThrowsAsync<SqliteException>(AddAsync);

        AssertNotEntered(link, walked: Target);
        if (emptyFolderBefore) Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        else Assert.False(Directory.Exists(Target), "the clone is left at " + Target);
    }

    // ---------------------------------------------------------------- a file link

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadOnlyFileLinkInsideTheClone_ItsAttributeIsNeverChanged(bool emptyFolderBefore)
    {
        Arm();
        if (emptyFolderBefore) Directory.CreateDirectory(Target);
        var link = Path.Combine(Target, "tool.cmd");
        _afterClone = _ =>
        {
            File.WriteAllText(link, "the file behind");
            File.SetAttributes(link, FileAttributes.ReadOnly);
            lock (_links) _links.Add(link);
        };
        FailInsert();
        var setAttributes = new List<string>();
        Yawble.Core.Ops.TreeRemoval.Files.Value = new Yawble.Core.Ops.TreeRemoval.FileOps
        {
            Windows = Yawble.Core.Ops.TreeRemoval.FileOps.Real.Windows,
            DeleteFile = Yawble.Core.Ops.TreeRemoval.FileOps.Real.DeleteFile,
            SetAttributes = (p, _) => { lock (setAttributes) setAttributes.Add(p); },
            DisposeIgnoringReadOnly = Yawble.Core.Ops.TreeRemoval.FileOps.Real.DisposeIgnoringReadOnly,
        };

        try { await Assert.ThrowsAsync<SqliteException>(AddAsync); }
        finally { Yawble.Core.Ops.TreeRemoval.Files.Value = null; }

        // A read-only link is removed itself through the handle delete that ignores ReadOnly (this stand-in is a read-only
        // plain file seen as a link): its attribute is never cleared to delete it.
        Assert.Empty(setAttributes);
        if (OperatingSystem.IsWindows()) Assert.False(File.Exists(link), "the read-only link was left: the handle delete was not used");
        if (File.Exists(link))
        {
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReadOnly), "the read-only attribute of a link was cleared");
            Assert.Equal("the file behind", File.ReadAllText(link));
            AssertOnlyTheLinkLeft(Target, link);
        }
        else if (emptyFolderBefore) Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        else Assert.False(Directory.Exists(Target));
        Assert.False(File.Exists(Path.Combine(Target, "README.md")), "the clone's own file is left");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWritableFileLinkInsideTheClone_IsRemovedItself_TheCloneGoesOrIsEmptied(bool emptyFolderBefore)
    {
        Arm();
        if (emptyFolderBefore) Directory.CreateDirectory(Target);
        var link = Path.Combine(Target, "a", "tool.cmd");
        _afterClone = _ =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            File.WriteAllText(link, "a link");
            lock (_links) _links.Add(link);
        };
        FailInsert();

        await Assert.ThrowsAsync<SqliteException>(AddAsync);

        if (emptyFolderBefore) Assert.Empty(Directory.EnumerateFileSystemEntries(Target));
        else Assert.False(Directory.Exists(Target), "the clone is left at " + Target);
    }

    // ---------------------------------------------------------------- the clone's own folder a link

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCloneFolderItselfSeenAsALink_IsNeitherEnteredNorChanged(bool emptyFolderBefore)
    {
        Arm();
        if (emptyFolderBefore) Directory.CreateDirectory(Target);
        var readme = Path.Combine(Target, "README.md");
        _afterClone = target =>
        {
            File.SetAttributes(readme, FileAttributes.ReadOnly);
            lock (_links) _links.Add(target);
        };
        FailInsert();

        await Assert.ThrowsAsync<SqliteException>(AddAsync);

        Assert.True(File.Exists(readme), "a file behind the linked root was deleted");
        Assert.True(File.GetAttributes(readme).HasFlag(FileAttributes.ReadOnly), "the read-only attribute of a file behind the linked root was cleared");
        Assert.True(Directory.Exists(Path.Combine(Target, ".git")), "a folder behind the linked root was deleted");
        AssertNotEntered(Target);
        AssertLogged("is a link");
    }

    [Fact]
    public async Task ACloneTargetThatIsALinkAlready_IsRefused_NoCloneRuns()
    {
        Arm();
        Directory.CreateDirectory(Target);
        lock (_links) _links.Add(Target);
        var ran = false;
        _afterClone = _ => ran = true;

        var e = await Assert.ThrowsAsync<ArgumentException>(AddAsync);
        Assert.Contains("link", e.Message, StringComparison.Ordinal);
        Assert.False(ran);
        Assert.True(Directory.Exists(Target));
    }

    // ---------------------------------------------------------------- the main clone and RemoveMade

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheMainCloneFailing_AFolderLinkInsideIsNeverEntered(bool emptyFolderBefore)
    {
        Arm();
        var main = _repos.ClonePathFor("Beta");
        if (emptyFolderBefore) Directory.CreateDirectory(main);
        var link = Path.Combine(main, "vendor");
        _afterClone = _ => FolderLinkWithContent(link);
        _cloneFails = true;

        await Assert.ThrowsAsync<ArgumentException>(() => _repos.CloneForTeamAsync("Beta", MainUrl, Ct));

        AssertBehindIntact(link);
        AssertNotEntered(link, walked: main);
        AssertOnlyTheLinkLeft(main, link);
    }

    [Fact]
    public void RemoveMade_ALinkNestedDeep_IsNeverEntered_ReadOnlyGitObjectsGo()
    {
        Arm();
        var made = Path.Combine(_f.Db.Dir, "made");
        Directory.CreateDirectory(made);
        AgentGit.Host(made, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(made, "x.txt"), "x");
        AgentGit.Host(made, "add", "x.txt");
        AgentGit.Host(made, "-c", "user.name=P", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "x");
        var link = Path.Combine(made, "a", "b", "c", "junction");
        FolderLinkWithContent(link);
        var left = new List<string>();

        TeamRepos.RemoveMade(made, left);

        AssertBehindIntact(link);
        AssertNotEntered(link, walked: made);
        AssertOnlyTheLinkLeft(made, link);
        Assert.Contains(left, l => l.Contains("junction", StringComparison.Ordinal));
    }
}
