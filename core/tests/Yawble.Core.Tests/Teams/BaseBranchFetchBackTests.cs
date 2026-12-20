using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The Manager clone's base branch comes back with the run only for a repository set to never open pull requests, and
/// only as a fast-forward of the team repository's own; a base that is not a fast-forward stays parked at the staging
/// ref and the team repository's base is untouched. Pull requests on auto, and members' clones, never bring it.
/// Local repositories in temp dirs, no network.
/// </summary>
public class BaseBranchFetchBackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Staging = "refs/sandbox/fetch/trunk";

    private static async Task<(TeamsFixture F, MemberRef Manager, MemberRef Ada, string Picked, string Bare)> Team(bool never)
    {
        SandboxGit.RequireLocalTransport();
        var f = new TeamsFixture();
        var (manager, ada, _) = f.Team();
        var (picked, bare) = TeamReposTests.PersonsRepoWithOrigin(f);
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", picked, Ct);
        if (never) f.Repos.SetPullRequestMode(ada.TeamId, null, RepoPullRequests.Never);
        // Nobody has the base branch checked out in the team repository, so the app may move it.
        AgentGit.Host(picked, "checkout", "-q", "--detach");
        return (f, manager, ada, picked, bare);
    }

    /// <summary>A commit in the member's clone, then its base branch moved onto it (as the Manager does when merging).</summary>
    private static string MoveCloneBase(MemberCheckout clone, string file)
    {
        File.WriteAllText(Path.Combine(clone.ClonePath, file), file);
        AgentGit.Ok(clone, "add", file);
        AgentGit.Ok(clone, "commit", "-q", "-m", file);
        AgentGit.Ok(clone, "branch", "-f", "trunk", "HEAD");
        return AgentGit.Ok(clone, "rev-parse", "HEAD");
    }

    [Fact]
    public async Task NeverPullRequests_AFastForwardOfTheManagersBase_LandsInTheTeamRepository()
    {
        var (f, manager, _, picked, _) = await Team(never: true);
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");

        var result = await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Null(result.Error);
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Null(f.Repos.SyncNote(manager.TeamId));
    }

    [Fact]
    public async Task NeverPullRequests_TheLandedBase_IsPushedToOrigin_Unforced()
    {
        var (f, manager, _, picked, bare) = await Team(never: true);
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");
        Assert.Null((await f.Repos.FetchBackAsync(manager, Ct)).Error);

        var report = await f.Repos.PublishAsync(manager, Ct);

        Assert.Equal(TeamPublishResult.Published, report.Result);
        Assert.Contains("trunk", report.Branches);
        Assert.Equal(tip, AgentGit.Host(bare, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(TeamPublishResult.NothingToPublish, (await f.Repos.PublishAsync(manager, Ct)).Result);
    }

    [Fact]
    public async Task PullRequestsAuto_TheManagersBase_IsNeverBroughtBackNorPushed()
    {
        var (f, manager, _, picked, bare) = await Team(never: false);
        using var _f = f;
        var trunk = AgentGit.Host(picked, "rev-parse", "refs/heads/trunk");
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        MoveCloneBase(clone, "m.txt");

        Assert.Null((await f.Repos.FetchBackAsync(manager, Ct)).Error);
        await f.Repos.PublishAsync(manager, Ct);

        Assert.Equal(trunk, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(trunk, AgentGit.Host(bare, "rev-parse", "refs/heads/trunk"));
        Assert.Equal("", AgentGit.Host(picked, "for-each-ref", Staging));
    }

    [Fact]
    public async Task AMemberClonesBase_IsIgnored_EvenWhenNeverPullRequests()
    {
        var (f, _, ada, picked, _) = await Team(never: true);
        using var _f = f;
        var trunk = AgentGit.Host(picked, "rev-parse", "refs/heads/trunk");
        var clone = await f.Repos.PrepareAsync(ada, Ct);
        MoveCloneBase(clone, "a.txt");

        Assert.True((await f.Repos.FetchBackAsync(ada, Ct)).Fetched);

        Assert.Equal(trunk, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal("", AgentGit.Host(picked, "for-each-ref", Staging));
    }

    [Fact]
    public async Task ABaseThatIsNotAFastForward_IsParkedAtTheStagingRef_AndTheTeamBaseIsUntouched()
    {
        var (f, manager, _, picked, _) = await Team(never: true);
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");
        // The team repository's base moved on its own after the clone was made.
        AgentGit.Host(picked, "checkout", "-q", "trunk");
        File.WriteAllText(Path.Combine(picked, "p.txt"), "p");
        AgentGit.Host(picked, "add", "p.txt");
        AgentGit.Host(picked, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "-m", "p");
        AgentGit.Host(picked, "checkout", "-q", "--detach");
        var moved = AgentGit.Host(picked, "rev-parse", "refs/heads/trunk");

        var result = await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Equal(moved, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", Staging));
        Assert.Contains("not a fast-forward", f.Repos.SyncNote(manager.TeamId));
        Assert.Null(result.Error);
    }
}
