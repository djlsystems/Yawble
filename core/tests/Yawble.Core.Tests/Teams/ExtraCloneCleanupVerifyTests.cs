using Microsoft.Data.Sqlite;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A clone the app made from an address is removed again when a later step of
/// adding it fails or is cancelled, and nothing the person had is ever removed.
///
/// Bypass inputs, up front:
/// - the team_extra_repos insert refused (trigger), as teams.create calls AddExtraAsync (NameOf, writable), one of two
///   extras failing (only its own clone goes);
/// - the main-repository check throwing after the clone (the team's main repository recorded at the clone's folder);
/// - a cancel as the clone returns (CurrentBranchAsync sees it), a cancel and an IOException inside the clone step,
///   git refusing part-way; for AddExtraAsync and for CloneForTeamAsync (the main clone);
/// - never removed: a folder the person picked (files and .git) when the insert fails or it is the main repository;
///   a non-empty folder at the clone target (a file, a .git alone, a hidden file): the clone is refused, no clone runs;
///   an empty folder at the target (kept, emptied); the target a junction to a folder with content (refused, the
///   content stays) or to an empty folder (the junction and the folder stay); a junction the clone wrote inside the
///   target pointing outside (the outside content stays, read-only attribute too).
/// After each failure the retry with the same address works, and teams.create's own check
/// (<see cref="NewTeamRepos.CheckAsync"/>) does not refuse it as "already there". teams.create itself cannot be driven
/// here with an address: its <c>git ls-remote</c> check needs git's local transport (msys sh), which the sandbox refuses.
/// git clone is stood in for by <see cref="TeamRepos.CloneSeam"/>; everything runs under TestTemp (TempDb).
/// </summary>
public sealed class ExtraCloneCleanupVerifyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Team = "Alpha";
    private const string Url = "https://git.example.invalid/owner/lib.git";
    private const string Url2 = "https://git.example.invalid/owner/docs.git";
    private const string MainUrl = "https://git.example.invalid/owner/svc.git";
    private const string Injected = "injected-899v";

    private readonly TeamsFixture _f = new();
    private readonly TeamRepos _repos;
    private readonly long _teamId;
    private int _clones;

    /// <summary>What the stand-in clone does once it wrote a repository at the target (cancel, throw, link).</summary>
    private Action<string, CancellationToken>? _afterClone;
    private bool _cloneFails;

    public ExtraCloneCleanupVerifyTests()
    {
        _teamId = _f.Team(Team).Manager.TeamId;
        _repos = new TeamRepos(_f.AppRoot, _f.Db.ConnectionString, log: line => { lock (_f.Log) _f.Log.Add(line); })
        {
            CloneSeam = (url, target, ct) =>
            {
                Interlocked.Increment(ref _clones);
                Directory.CreateDirectory(target);
                AgentGit.Host(target, "init", "-q", "-b", "trunk");
                File.WriteAllText(Path.Combine(target, "README.md"), "# " + url + "\n");
                if (_cloneFails) return Task.FromResult(new GitResult(128, "", "fatal: the remote end hung up"));
                AgentGit.Host(target, "add", "README.md");
                AgentGit.Host(target, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
                _afterClone?.Invoke(target, ct);
                return Task.FromResult(new GitResult(0, "", ""));
            },
        };
    }

    public void Dispose() => _f.Dispose();

    // ---------------------------------------------------------------- helpers

    private string Target => _repos.ExtraClonePathFor(Team, "lib");

    /// <summary>As teams.create calls it: the name from NewTeamRepos.NameOf, writable.</summary>
    private Task<ExtraRepo> AddAsTeamsCreateAsync(string url = Url, CancellationToken? ct = null) =>
        _repos.AddExtraAsync(_teamId, Team, NewTeamRepos.NameOf(new NewTeamRepo(url, null)), null, url, writable: true, ct ?? Ct);

    private void Sql(string sql)
    {
        using var c = new SqliteConnection(_f.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Rows(string where = "1=1")
    {
        using var c = new SqliteConnection(_f.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM team_extra_repos WHERE {where};";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void FailInsert(string when = "") =>
        Sql($"CREATE TRIGGER fail_899v BEFORE INSERT ON team_extra_repos {when} BEGIN SELECT RAISE(ABORT, '{Injected}'); END;");

    private void Heal() => Sql("DROP TRIGGER IF EXISTS fail_899v;");

    private void MainRepositoryAt(string path) =>
        Sql($"INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ({_teamId}, '{path.Replace("'", "''")}', 1, 'main', '2026-12-02T00:00:00Z');");

    private void Reset()
    {
        Heal();
        _afterClone = null;
        _cloneFails = false;
    }

    /// <summary>teams.create's check of the same list does not refuse the address as "already there".</summary>
    private async Task AssertNotAlreadyThereAsync(string url = Url)
    {
        var checks = await NewTeamRepos.CheckAsync([new NewTeamRepo(MainUrl, null), new NewTeamRepo(url, null)], Team, _repos, Ct);
        Assert.DoesNotContain("already there", checks[1].Reason ?? "", StringComparison.Ordinal);
    }

    private async Task AssertRetryWorksAsync()
    {
        Reset();
        await AssertNotAlreadyThereAsync();
        var added = await AddAsTeamsCreateAsync();
        Assert.Equal("lib", added.Name);
        Assert.Equal(Target, added.Path);
        Assert.Equal("trunk", added.BaseBranch);
        Assert.Equal(1, Rows());
        Assert.True(File.Exists(Path.Combine(Target, "README.md")));
    }

    private static void AssertEmptyFolder(string folder)
    {
        Assert.True(Directory.Exists(folder), "the folder that was there before the clone was removed: " + folder);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    /// <summary>A folder with content: a file, a hidden file, a .git with a file in it.</summary>
    private string FolderWithContent(string name)
    {
        var d = Directory.CreateDirectory(Path.Combine(_f.Db.Dir, "outside", name)).FullName;
        File.WriteAllText(Path.Combine(d, "keep.txt"), "the person's");
        Directory.CreateDirectory(Path.Combine(d, ".git"));
        File.WriteAllText(Path.Combine(d, ".git", "HEAD"), "ref: refs/heads/main\n");
        return d;
    }

    private static void AssertContentIntact(string d)
    {
        Assert.Equal("the person's", File.ReadAllText(Path.Combine(d, "keep.txt")));
        Assert.Equal("ref: refs/heads/main\n", File.ReadAllText(Path.Combine(d, ".git", "HEAD")));
    }

    private static bool Junction(string link, string target) => OperatingSystem.IsWindows() && TestFiles.TryCreateJunction(link, target);

    private static bool IsLink(string path) => new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);

    // ---------------------------------------------------------------- 1. a later step failing after the clone

    [Fact]
    public async Task InsertRefused_AsTeamsCreateCallsIt_RemovesTheClone_NotAlreadyThere_RetryWorks()
    {
        FailInsert();

        var e = await Assert.ThrowsAsync<SqliteException>(() => AddAsTeamsCreateAsync());
        Assert.Contains(Injected, e.Message, StringComparison.Ordinal);
        Assert.Equal(1, _clones);
        Assert.False(Directory.Exists(Target), "the clone is left at " + Target);
        Assert.Equal(0, Rows());

        await AssertRetryWorksAsync();
    }

    [Fact]
    public async Task TheSecondOfTwoExtrasRefused_RemovesOnlyItsOwnClone()
    {
        FailInsert("WHEN NEW.name = 'docs'");
        var lib = await AddAsTeamsCreateAsync();
        var docs = _repos.ExtraClonePathFor(Team, "docs");

        await Assert.ThrowsAsync<SqliteException>(() => AddAsTeamsCreateAsync(Url2));
        Assert.False(Directory.Exists(docs), "the failed extra's clone is left at " + docs);
        Assert.True(File.Exists(Path.Combine(lib.Path, "README.md")), "the first extra's clone was removed by the second's failure");
        Assert.Equal(1, Rows());

        Heal();
        await AssertNotAlreadyThereAsync(Url2);
        Assert.Equal(docs, (await AddAsTeamsCreateAsync(Url2)).Path);
    }

    [Fact]
    public async Task TheMainRepositoryCheckThrowing_RemovesTheClone()
    {
        MainRepositoryAt(Target); // the team's main repository recorded at the clone's folder: the check throws after the clone

        var e = await Assert.ThrowsAsync<ArgumentException>(() => AddAsTeamsCreateAsync());
        Assert.Contains("main repository", e.Message, StringComparison.Ordinal);
        Assert.Equal(1, _clones);
        Assert.False(Directory.Exists(Target), "the clone is left at " + Target);
        Assert.Equal(0, Rows());
    }

    [Fact]
    public async Task TheMainRepositoryCheckThrowing_OnAnEmptyFolderThatWasThere_KeepsTheFolder()
    {
        Directory.CreateDirectory(Target);
        MainRepositoryAt(Target);

        await Assert.ThrowsAsync<ArgumentException>(() => AddAsTeamsCreateAsync());
        AssertEmptyFolder(Target);
    }

    [Fact]
    public async Task ACancelAsTheCloneReturns_CurrentBranchSeesIt_RemovesTheClone_RetryWorks()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _afterClone = (_, _) => cancel.Cancel(); // the clone step itself returns 0; the next step sees the cancel

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AddAsTeamsCreateAsync(ct: cancel.Token));
        Assert.Equal(1, _clones);
        Assert.False(Directory.Exists(Target), "the clone is left at " + Target);
        Assert.Equal(0, Rows());

        await AssertRetryWorksAsync();
    }

    // ---------------------------------------------------------------- 2. the clone step itself throwing or cancelled

    [Theory]
    [InlineData("cancel")]
    [InlineData("io")]
    [InlineData("gitRefuses")]
    public async Task TheCloneStepFailingPartWay_LeavesNothing_RetryWorks(string how)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        if (how == "gitRefuses") _cloneFails = true;
        else _afterClone = (_, ct) =>
        {
            if (how == "io") throw new IOException("disk went away part-way");
            cancel.Cancel();
            ct.ThrowIfCancellationRequested();
        };

        var e = await Assert.ThrowsAnyAsync<Exception>(() => AddAsTeamsCreateAsync(ct: cancel.Token));
        Assert.True(how switch { "cancel" => e is OperationCanceledException, "io" => e is IOException, _ => e is ArgumentException }, e.ToString());
        Assert.False(Directory.Exists(Target), "what the clone wrote is left at " + Target);
        Assert.Equal(0, Rows());

        await AssertRetryWorksAsync();
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("io")]
    [InlineData("gitRefuses")]
    public async Task TheMainClone_FailingPartWay_LeavesNothing_AnEmptyFolderThereIsKept(string how)
    {
        var main = _repos.ClonePathFor("Beta");
        foreach (var emptyBefore in new[] { false, true })
        {
            Reset();
            if (emptyBefore) Directory.CreateDirectory(main);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            if (how == "gitRefuses") _cloneFails = true;
            else _afterClone = (_, ct) =>
            {
                if (how == "io") throw new IOException("disk went away part-way");
                cancel.Cancel();
                ct.ThrowIfCancellationRequested();
            };

            await Assert.ThrowsAnyAsync<Exception>(() => _repos.CloneForTeamAsync("Beta", MainUrl, cancel.Token));
            if (emptyBefore) AssertEmptyFolder(main);
            else Assert.False(Directory.Exists(main), "what the clone wrote is left at " + main);
            var checks = await NewTeamRepos.CheckAsync([new NewTeamRepo(MainUrl, null)], "Beta", _repos, Ct);
            Assert.DoesNotContain("already there", checks[0].Reason ?? "", StringComparison.Ordinal);
            if (Directory.Exists(main)) Directory.Delete(main);
        }

        Reset();
        Assert.Equal(main, await _repos.CloneForTeamAsync("Beta", MainUrl, Ct));
        Assert.True(File.Exists(Path.Combine(main, "README.md")));
    }

    // ---------------------------------------------------------------- 3. what is never removed

    [Theory]
    [InlineData("insert")]
    [InlineData("mainCheck")]
    public async Task AFolderThePersonPicked_IsNeverRemoved(string how)
    {
        var mine = Directory.CreateDirectory(Path.Combine(_f.Db.Dir, "src", "mine")).FullName;
        AgentGit.Host(mine, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(mine, "README.md"), "# mine\n");
        AgentGit.Host(mine, "add", "README.md");
        AgentGit.Host(mine, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        if (how == "insert") FailInsert(); else MainRepositoryAt(mine);

        await Assert.ThrowsAnyAsync<Exception>(() => _repos.AddExtraAsync(_teamId, Team, NewTeamRepos.NameOf(new NewTeamRepo(null, mine)), mine, null, writable: true, Ct));
        Assert.Equal(0, _clones);
        Assert.True(File.Exists(Path.Combine(mine, "README.md")), "the person's file is gone");
        Assert.Contains("initial", AgentGit.Host(mine, "log", "--oneline", "-1"));
        Assert.Equal(0, Rows());
    }

    [Theory]
    [InlineData("file")]
    [InlineData("gitOnly")]
    [InlineData("hidden")]
    public async Task ANonEmptyFolderAtTheTarget_IsRefused_NoCloneRuns_NothingRemoved(string what)
    {
        Directory.CreateDirectory(Target);
        var file = what switch
        {
            "gitOnly" => Path.Combine(Directory.CreateDirectory(Path.Combine(Target, ".git")).FullName, "HEAD"),
            "hidden" => Path.Combine(Target, ".hidden"),
            _ => Path.Combine(Target, "notes.txt"),
        };
        File.WriteAllText(file, "the person's");
        if (what == "hidden") File.SetAttributes(file, FileAttributes.Hidden);
        FailInsert(); // even with a later step that would fail

        var e = await Assert.ThrowsAsync<ArgumentException>(() => AddAsTeamsCreateAsync());
        Assert.Contains("already there", e.Message, StringComparison.Ordinal);
        Assert.Equal(0, _clones);
        Assert.Equal("the person's", File.ReadAllText(file));

        // The main clone's target too.
        var main = _repos.ClonePathFor("Beta");
        Directory.CreateDirectory(main);
        File.WriteAllText(Path.Combine(main, "notes.txt"), "the person's");
        await Assert.ThrowsAsync<ArgumentException>(() => _repos.CloneForTeamAsync("Beta", MainUrl, Ct));
        Assert.Equal(0, _clones);
        Assert.Equal("the person's", File.ReadAllText(Path.Combine(main, "notes.txt")));
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("cancelAfter")]
    [InlineData("cancelDuring")]
    [InlineData("gitRefuses")]
    public async Task AnEmptyFolderAtTheTarget_IsKept(string how)
    {
        Directory.CreateDirectory(Target);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        switch (how)
        {
            case "insert": FailInsert(); break;
            case "cancelAfter": _afterClone = (_, _) => cancel.Cancel(); break;
            case "cancelDuring": _afterClone = (_, ct) => { cancel.Cancel(); ct.ThrowIfCancellationRequested(); }; break;
            default: _cloneFails = true; break;
        }

        await Assert.ThrowsAnyAsync<Exception>(() => AddAsTeamsCreateAsync(ct: cancel.Token));
        AssertEmptyFolder(Target);
        Assert.Equal(0, Rows());

        await AssertRetryWorksAsync();
    }

    [Fact]
    public async Task TheTargetAJunctionToAFolderWithContent_IsRefused_TheContentStays()
    {
        var outside = FolderWithContent("linked");
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        if (!Junction(Target, outside)) Assert.Skip("no junctions on this file system");

        await Assert.ThrowsAsync<ArgumentException>(() => AddAsTeamsCreateAsync());
        Assert.Equal(0, _clones);
        Assert.True(IsLink(Target), "the junction was removed");
        AssertContentIntact(outside);
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("cancelDuring")]
    [InlineData("gitRefuses")]
    public async Task TheTargetAJunctionToAnEmptyFolder_TheJunctionAndTheFolderStay(string how)
    {
        var outside = Directory.CreateDirectory(Path.Combine(_f.Db.Dir, "outside", "empty")).FullName;
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        if (!Junction(Target, outside)) Assert.Skip("no junctions on this file system");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        switch (how)
        {
            case "insert": FailInsert(); break;
            case "cancelDuring": _afterClone = (_, ct) => { cancel.Cancel(); ct.ThrowIfCancellationRequested(); }; break;
            default: _cloneFails = true; break;
        }

        await Assert.ThrowsAnyAsync<Exception>(() => AddAsTeamsCreateAsync(ct: cancel.Token));
        Assert.True(Directory.Exists(Target) && IsLink(Target), "the junction at the target was removed");
        AssertEmptyFolder(outside);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AJunctionTheCloneWroteInside_PointingOutside_TheOutsideContentStays(bool emptyFolderBefore)
    {
        var outside = FolderWithContent("behind");
        var keep = Path.Combine(outside, "keep.txt");
        File.SetAttributes(keep, FileAttributes.ReadOnly);
        if (emptyFolderBefore) Directory.CreateDirectory(Target);
        var linked = false;
        _afterClone = (target, _) => linked = Junction(Path.Combine(target, "vendor"), outside);
        FailInsert();

        try
        {
            await Assert.ThrowsAsync<SqliteException>(() => AddAsTeamsCreateAsync());
            if (!linked) Assert.Skip("no junctions on this file system");
            AssertContentIntact(outside);
            Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute of a file behind the link was cleared");
            if (emptyFolderBefore) AssertEmptyFolder(Target);
            else Assert.False(Directory.Exists(Target), "the clone is left at " + Target);
        }
        finally
        {
            File.SetAttributes(keep, FileAttributes.Normal);
        }
    }
}
