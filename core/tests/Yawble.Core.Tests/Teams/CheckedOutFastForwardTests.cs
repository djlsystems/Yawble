using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A branch that is checked out in the team repository is fast-forwarded in place (merge --ff-only in that worktree) when
/// the worktree is clean; a dirty worktree or a move that is not a fast-forward is left alone and the note says why.
/// Local repositories in temp dirs, no network.
/// </summary>
public class CheckedOutFastForwardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Staging = "refs/sandbox/fetch/trunk";

    /// <summary>A never-PR team whose picked repository has trunk checked out and clean.</summary>
    private static async Task<(TeamsFixture F, MemberRef Manager, string Picked, string Bare)> Team()
    {
        SandboxGit.RequireLocalTransport();
        var f = new TeamsFixture();
        var (manager, ada, _) = f.Team();
        var (picked, bare) = TeamReposTests.PersonsRepoWithOrigin(f);
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", picked, Ct);
        f.Repos.SetPullRequestMode(ada.TeamId, null, RepoPullRequests.Never);
        AgentGit.Host(picked, "checkout", "-q", "trunk");
        return (f, manager, picked, bare);
    }

    private static string MoveCloneBase(MemberCheckout clone, string file)
    {
        File.WriteAllText(Path.Combine(clone.ClonePath, file), file);
        AgentGit.Ok(clone, "add", file);
        AgentGit.Ok(clone, "commit", "-q", "-m", file);
        AgentGit.Ok(clone, "branch", "-f", "trunk", "HEAD");
        return AgentGit.Ok(clone, "rev-parse", "HEAD");
    }

    [Fact]
    public async Task ACleanCheckedOutBase_IsFastForwardedInPlace_AndPushed()
    {
        var (f, manager, picked, bare) = await Team();
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");

        var result = await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Null(result.Error);
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", "HEAD"));
        Assert.True(File.Exists(Path.Combine(picked, "m.txt")));
        Assert.Equal("", AgentGit.Host(picked, "status", "--porcelain"));
        Assert.Null(f.Repos.SyncNote(manager.TeamId));
        Assert.Equal(TeamPublishResult.Published, (await f.Repos.PublishAsync(manager, Ct)).Result);
        Assert.Equal(tip, AgentGit.Host(bare, "rev-parse", "refs/heads/trunk"));
    }

    [Fact]
    public async Task ADirtyCheckedOutBase_IsLeftAlone_AndTheNoteNamesTheDirtyFiles()
    {
        var (f, manager, picked, _) = await Team();
        using var _f = f;
        var before = AgentGit.Host(picked, "rev-parse", "refs/heads/trunk");
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");
        for (var i = 1; i <= 7; i++) File.WriteAllText(Path.Combine(picked, $"scratch{i}.txt"), "x");

        var result = await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Null(result.Error);
        Assert.Equal(before, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", Staging));
        Assert.True(File.Exists(Path.Combine(picked, "scratch1.txt")));
        var note = f.Repos.SyncNote(manager.TeamId)!;
        Assert.StartsWith("trunk is checked out in ", note);
        Assert.Contains("scratch1.txt", note);
        Assert.Contains("and 2 more", note);
        Assert.DoesNotContain("scratch7.txt", note);
    }

    [Fact]
    public async Task ADivergedCheckedOutBase_IsParkedAndAsks_AsBefore()
    {
        var (f, manager, picked, _) = await Team();
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");
        var moved = TeamSyncTests.Commit(picked, "p.txt", "team", "the person commits on trunk");

        var result = await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Null(result.Error);
        Assert.Equal(moved, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", Staging));
        var note = f.Repos.SyncNote(manager.TeamId);
        Assert.Equal($"trunk not landed: the base moved to {moved[..7]}; merge it into the team branch and move trunk again", note);
        Assert.Equal(note, Assert.Single(await f.Repos.SyncNotesAsync(Ct)).Note);
    }

    [Fact]
    public async Task ACleanCheckedOutTeamBranch_IsFastForwardedBySync_ADirtyOneIsNot()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var repo = (await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct)).Path;
        TeamSyncTests.Commit(repo, "one.txt", "1\n", "one");
        var main = TeamSyncTests.Commit(repo, "two.txt", "2\n", "two");
        AgentGit.Host(repo, "checkout", "-q", "-b", "team/alpha", "HEAD~1");
        File.WriteAllText(Path.Combine(repo, "mine.txt"), "mine");
        var dirty = await f.Repos.SyncBranchesAsync(ada.TeamId, "Alpha", "7", Ct);
        Assert.Equal("in-step", dirty.Outcome);
        Assert.NotEqual(main, AgentGit.Host(repo, "rev-parse", "refs/heads/team/alpha"));

        File.Delete(Path.Combine(repo, "mine.txt"));
        var clean = await f.Repos.SyncBranchesAsync(ada.TeamId, "Alpha", "8", Ct);

        Assert.Equal("synced", clean.Outcome);
        Assert.Contains("team/alpha", clean.Moved);
        Assert.Equal(main, AgentGit.Host(repo, "rev-parse", "refs/heads/team/alpha"));
        Assert.Equal(main, AgentGit.Host(repo, "rev-parse", "HEAD"));
        Assert.True(File.Exists(Path.Combine(repo, "two.txt")));
    }

    [Fact]
    public async Task ABranchThatIsNotCheckedOut_IsUpdatedAsToday()
    {
        var (f, manager, picked, _) = await Team();
        using var _f = f;
        AgentGit.Host(picked, "checkout", "-q", "--detach");
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");

        Assert.Null((await f.Repos.FetchBackAsync(manager, Ct)).Error);

        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Null(f.Repos.SyncNote(manager.TeamId));
    }
}
