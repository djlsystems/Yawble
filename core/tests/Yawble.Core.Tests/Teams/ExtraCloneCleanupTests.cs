using Microsoft.Data.Sqlite;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// AddExtraAsync from an address removes the clone it made when a later step fails (the
/// team_extra_repos insert, a cancel), so teams.create's retry with the same list is not refused with "already there".
/// A folder the person already had, or an empty folder that was there before the clone, is never removed. git clone is
/// stood in for by <see cref="TeamRepos.CloneSeam"/> (git's local transport cannot run in the sandbox); the stand-in makes
/// a real repository with git init, so every later step (CurrentBranchAsync, the insert) is the real one.
/// </summary>
public sealed class ExtraCloneCleanupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Url = "https://git.example.invalid/owner/lib.git";
    private const string Injected = "injected-904";

    private sealed class Rig : IDisposable
    {
        public TeamsFixture F { get; } = new();
        public TeamRepos Repos { get; }
        public long TeamId { get; }
        public int Clones;
        /// <summary>Run inside the stand-in clone once its repository exists (to cancel or throw there).</summary>
        public Action<string>? AfterClone;
        /// <summary>The stand-in clone fails with git's exit code after writing part of the clone.</summary>
        public bool CloneFails;

        public Rig()
        {
            TeamId = F.Team().Manager.TeamId;
            Repos = new TeamRepos(F.AppRoot, F.Db.ConnectionString, log: line => { lock (F.Log) F.Log.Add(line); })
            {
                CloneSeam = (url, target, ct) =>
                {
                    Interlocked.Increment(ref Clones);
                    Directory.CreateDirectory(target);
                    AgentGit.Host(target, "init", "-q", "-b", "trunk");
                    File.WriteAllText(Path.Combine(target, "README.md"), "# lib\n");
                    if (CloneFails) return Task.FromResult(new GitResult(128, "", "fatal: the remote end hung up"));
                    AgentGit.Host(target, "add", "README.md");
                    AgentGit.Host(target, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
                    AfterClone?.Invoke(target);
                    ct.ThrowIfCancellationRequested();
                    return Task.FromResult(new GitResult(0, "", ""));
                },
            };
        }

        public string Target => Repos.ExtraClonePathFor("Alpha", "lib");

        public Task<ExtraRepo> AddAsync(CancellationToken? ct = null) =>
            Repos.AddExtraAsync(TeamId, "Alpha", null, null, Url, writable: true, ct ?? Ct);

        public void Sql(string sql)
        {
            using var c = new SqliteConnection(F.Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public long Rows()
        {
            using var c = new SqliteConnection(F.Db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM team_extra_repos;";
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        public void FailInsert() => Sql($"CREATE TRIGGER fail_904 BEFORE INSERT ON team_extra_repos BEGIN SELECT RAISE(ABORT, '{Injected}'); END;");
        public void Heal() => Sql("DROP TRIGGER IF EXISTS fail_904;");

        public void Dispose() => F.Dispose();
    }

    private static async Task AssertRetryWorksAsync(Rig rig)
    {
        rig.Heal();
        rig.AfterClone = null;
        rig.CloneFails = false;
        var added = await rig.AddAsync();
        Assert.Equal("lib", added.Name);
        Assert.Equal(rig.Target, added.Path);
        Assert.Equal("trunk", added.BaseBranch);
        Assert.Equal(1, rig.Rows());
        Assert.True(File.Exists(Path.Combine(rig.Target, "README.md")));
    }

    [Fact]
    public async Task TheInsertFailingAfterTheClone_RemovesTheClone_AndTheSameAddressWorksAgain()
    {
        using var rig = new Rig();
        rig.FailInsert();

        var e = await Assert.ThrowsAsync<SqliteException>(() => rig.AddAsync());
        Assert.Contains(Injected, e.Message, StringComparison.Ordinal);
        Assert.Equal(1, rig.Clones);
        Assert.False(Directory.Exists(rig.Target), "the clone is left at " + rig.Target);
        Assert.Equal(0, rig.Rows());

        await AssertRetryWorksAsync(rig);
        Assert.Equal(2, rig.Clones);
    }

    [Fact]
    public async Task ACancelAfterTheClone_RemovesTheClone_AndTheSameAddressWorksAgain()
    {
        using var rig = new Rig();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        // The clone itself finishes; the token is cancelled as it returns, so the next step (CurrentBranchAsync) sees it.
        var real = rig.Repos.CloneSeam!;
        var repos = new TeamRepos(rig.F.AppRoot, rig.F.Db.ConnectionString)
        {
            CloneSeam = async (url, target, ct) =>
            {
                var r = await real(url, target, CancellationToken.None);
                await cancel.CancelAsync();
                return r;
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            repos.AddExtraAsync(rig.TeamId, "Alpha", null, null, Url, writable: true, cancel.Token));
        Assert.False(Directory.Exists(rig.Target), "the clone is left at " + rig.Target);
        Assert.Equal(0, rig.Rows());

        await AssertRetryWorksAsync(rig);
    }

    [Fact]
    public async Task ACancelDuringTheClone_RemovesWhatItWrote()
    {
        using var rig = new Rig();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        rig.AfterClone = _ => cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.AddAsync(cancel.Token));
        Assert.False(Directory.Exists(rig.Target), "the clone is left at " + rig.Target);
        Assert.Equal(0, rig.Rows());

        await AssertRetryWorksAsync(rig);
    }

    [Fact]
    public async Task AFolderThatWasThereEmpty_IsKept_OnlyWhatTheCloneWroteGoes()
    {
        using var rig = new Rig();
        Directory.CreateDirectory(rig.Target);
        rig.FailInsert();

        await Assert.ThrowsAsync<SqliteException>(() => rig.AddAsync());
        Assert.True(Directory.Exists(rig.Target), "the folder that was there before the clone was removed");
        Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Target));

        // A clone git refuses part-way leaves the folder that was there too, emptied.
        rig.Heal();
        rig.CloneFails = true;
        await Assert.ThrowsAsync<ArgumentException>(() => rig.AddAsync());
        Assert.True(Directory.Exists(rig.Target), "the folder that was there before the clone was removed");
        Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Target));

        await AssertRetryWorksAsync(rig);
    }

    [Fact]
    public async Task AFailedCloneWithNoFolderBefore_LeavesNoFolder()
    {
        using var rig = new Rig();
        rig.CloneFails = true;

        var e = await Assert.ThrowsAsync<ArgumentException>(() => rig.AddAsync());
        Assert.Contains("git could not clone it", e.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(rig.Target), "the failed clone is left at " + rig.Target);

        await AssertRetryWorksAsync(rig);
    }

    [Fact]
    public async Task AFolderThePersonPicked_IsNeverRemoved_WhenTheInsertFails()
    {
        using var rig = new Rig();
        var mine = Directory.CreateDirectory(Path.Combine(rig.F.Db.Dir, "src", "mine")).FullName;
        AgentGit.Host(mine, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(mine, "README.md"), "# mine\n");
        AgentGit.Host(mine, "add", "README.md");
        AgentGit.Host(mine, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        rig.FailInsert();

        await Assert.ThrowsAsync<SqliteException>(() => rig.Repos.AddExtraAsync(rig.TeamId, "Alpha", "mine", mine, null, writable: true, Ct));
        Assert.Equal(0, rig.Clones);
        Assert.True(File.Exists(Path.Combine(mine, "README.md")), "the person's folder was touched");
        Assert.True(Directory.Exists(Path.Combine(mine, ".git")), "the person's .git was removed");
        Assert.Equal(0, rig.Rows());

        rig.Heal();
        var added = await rig.Repos.AddExtraAsync(rig.TeamId, "Alpha", "mine", mine, null, writable: true, Ct);
        Assert.Equal(mine, added.Path);
    }
}
