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

    /// <summary>The team repository's base moves on by its own commit (as the person's push does) after the clone was made.</summary>
    private static string MoveTeamBase(string picked, string file)
    {
        AgentGit.Host(picked, "checkout", "-q", "trunk");
        File.WriteAllText(Path.Combine(picked, file), "team");
        AgentGit.Host(picked, "add", file);
        AgentGit.Host(picked, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "-m", "p");
        AgentGit.Host(picked, "checkout", "-q", "--detach");
        return AgentGit.Host(picked, "rev-parse", "refs/heads/trunk");
    }

    private static string NotLanded(string moved) =>
        $"trunk not landed: the base moved to {moved[..7]}; merge it into the team branch and move trunk again";

    // The clean case (the two bases touch different files) is parked too, not merged: a merge the Manager did not make
    // would put a commit on the base that nobody reviewed, so the Manager merges it into the team branch and moves the base again.
    [Fact]
    public async Task ABaseThatMovedCleanly_IsParkedAtTheStagingRef_AndTheTeamBaseIsUntouched_AndNeedsYouAsks()
    {
        var (f, manager, _, picked, bare) = await Team(never: true);
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");
        var moved = MoveTeamBase(picked, "p.txt");

        var result = await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Null(result.Error);
        Assert.Equal(moved, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", Staging));
        Assert.Equal(NotLanded(moved), f.Repos.SyncNote(manager.TeamId));
        var ask = Assert.Single(await f.Repos.SyncNotesAsync(Ct));
        Assert.Equal(manager.TeamId, ask.TeamId);
        Assert.Equal(NotLanded(moved), ask.Note);
        // Nothing is pushed for it.
        var before = AgentGit.Host(bare, "rev-parse", "refs/heads/trunk");
        await f.Repos.PublishAsync(manager, Ct);
        Assert.Equal(before, AgentGit.Host(bare, "rev-parse", "refs/heads/trunk"));
    }

    [Fact]
    public async Task ABaseThatMovedAndConflicts_KeepsTheWorkAtTheStagingRef_AndTheTeamBaseIsUntouched()
    {
        var (f, manager, _, picked, _) = await Team(never: true);
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "same.txt");
        var moved = MoveTeamBase(picked, "same.txt");

        var result = await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Null(result.Error);
        Assert.Equal(moved, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", Staging));
        Assert.Equal(NotLanded(moved), Assert.Single(await f.Repos.SyncNotesAsync(Ct)).Note);
    }

    [Fact]
    public async Task TheNotLandedAsk_SurvivesTheNextSync_AndEndsWhenTheBaseLands()
    {
        var (f, manager, _, picked, _) = await Team(never: true);
        using var _f = f;
        var original = AgentGit.Host(picked, "rev-parse", "refs/heads/trunk");
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        var tip = MoveCloneBase(clone, "m.txt");
        var moved = MoveTeamBase(picked, "p.txt");
        await f.Repos.FetchBackAsync(manager, Ct);

        var sync = await f.Repos.SyncNowAsync(manager.TeamId, manager.Team, Ct);

        Assert.Contains(NotLanded(moved), sync.Note);
        Assert.Equal(NotLanded(moved), f.Repos.SyncNote(manager.TeamId));
        // The base is merged and moved again: the clone's base then contains the team's, and it lands.
        AgentGit.Host(picked, "update-ref", "refs/heads/trunk", original);
        await f.Repos.FetchBackAsync(manager, Ct);
        Assert.Equal(tip, AgentGit.Host(picked, "rev-parse", "refs/heads/trunk"));
        Assert.Null(f.Repos.SyncNote(manager.TeamId));
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
    }

    [Fact]
    public async Task WhenTheBaseWasNotLanded_TheCompletionSaysOnlyOnTheTeamBranch_AndNeverThatMainWasPushed()
    {
        var (f, manager, _, picked, _) = await Team(never: true);
        using var _f = f;
        var clone = await f.Repos.PrepareAsync(manager, Ct);
        MoveCloneBase(clone, "m.txt");
        MoveTeamBase(picked, "p.txt");
        await f.Repos.FetchBackAsync(manager, Ct);
        // The team branch has the delivered work; the base does not.
        AgentGit.Host(picked, "branch", "team/alpha", "trunk");
        AgentGit.Host(picked, "update-ref", "refs/heads/team/alpha", AgentGit.Host(picked, "rev-parse", Staging));

        var row = Assert.Single(await f.Repos.OpenPullRequestsAsync(manager, 40, "t", "b", TeamPublishReport.Nothing, Ct));

        Assert.Equal(DeliverablePullRequest.Direct, row.State);
        Assert.Equal("only on team/alpha, trunk not updated", row.Reason);
        Assert.DoesNotContain("pushed", row.Reason);
        Assert.DoesNotContain("has it", row.Reason);
    }
}
