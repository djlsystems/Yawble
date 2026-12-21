using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The team's note lines about parked work ("&lt;branch&gt; not landed: ", "&lt;branch&gt; is checked out in ",
/// "&lt;branch&gt; moved while ") are looked at again on every fetch-back, sync and Git dialog read: a line whose branch
/// now equals or contains its parked tip, or with nothing parked, goes without a sync; one whose state holds stays.
/// Local repositories in temp dirs, no network.
/// </summary>
public class SyncNoteReconcileTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Staging(string branch) => TeamRepos.FetchStagingPrefix + branch;

    private static string CheckedOut(string branch, string repo) =>
        $"{branch} is checked out in {repo}, so the app did not update it; the Manager's {branch} is at {Staging(branch)}";

    private static void SeedNote(TeamsFixture f, long teamId, string note)
    {
        using var c = Db.Open(f.Db.ConnectionString);
        c.Exec("UPDATE teams SET sync_note = $n, sync_note_at = $a WHERE id = $t;",
            ("$n", note), ("$a", DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture)), ("$t", teamId));
    }

    /// <summary>
    /// The app-made team repository with main's tip parked at the staging ref (the Manager's main) and main moved on by
    /// its own commit: the two diverged. Returns the parked tip and main's.
    /// </summary>
    private static async Task<(TeamsFixture F, MemberRef Ada, string Repo, string Parked, string Main)> DivergedAsync()
    {
        var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var repo = (await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct)).Path;
        TeamSyncTests.Commit(repo, "a.txt", "a\n", "base");
        var parked = TeamSyncTests.BranchWithWork(repo, "park/tmp", "m.txt", "manager's\n");
        AgentGit.Host(repo, "update-ref", Staging("main"), parked);
        AgentGit.Host(repo, "update-ref", "-d", "refs/heads/park/tmp");
        var main = TeamSyncTests.Commit(repo, "p.txt", "person's\n", "the person's own");
        return (f, ada, repo, parked, main);
    }

    [Fact]
    public async Task BothMainLines_AreDropped_ByTheNextRead_OnceMainIsLevelWithTheParkedTip()
    {
        var (f, ada, repo, parked, main) = await DivergedAsync();
        using var _f = f;
        var lines = TeamRepos.BaseNotLandedText("main", main) + "\n" + CheckedOut("main", repo);
        SeedNote(f, ada.TeamId, lines);
        Assert.Equal(lines, (await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Note); // both still hold

        // The person moves main to the Manager's by hand.
        AgentGit.Host(repo, "reset", "-q", "--hard", parked);
        var changed = 0;
        f.Repos.SyncNotesChanged = () => changed++;

        Assert.Null((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Note);
        Assert.Null(f.Repos.SyncNote(ada.TeamId));
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
        Assert.True(changed > 0, "the bell hears the note went");
    }

    [Fact]
    public async Task ALineWhoseStateHolds_IsKept_AStaleOneGoes_AndOtherLinesAreLeftAlone()
    {
        var (f, ada, repo, _, main) = await DivergedAsync();
        using var _f = f;
        var other = "could not read the clone's main: something else";
        var stale = "members/alpha/ada moved while its work was being brought in; the clone's work is at " + Staging("members/alpha/ada");
        SeedNote(f, ada.TeamId, string.Join('\n', TeamRepos.BaseNotLandedText("main", main), stale, CheckedOut("main", repo), other));

        await f.Repos.ReconcileSyncNoteAsync(ada.TeamId, repo, Ct);

        // Nothing is parked for Ada's branch; main still lacks its parked tip.
        Assert.Equal(string.Join('\n', TeamRepos.BaseNotLandedText("main", main), CheckedOut("main", repo), other), f.Repos.SyncNote(ada.TeamId));
    }

    [Fact]
    public async Task ANotLandedLine_TakesTheBasesShaAsItIsNow()
    {
        var (f, ada, repo, _, main) = await DivergedAsync();
        using var _f = f;
        SeedNote(f, ada.TeamId, TeamRepos.BaseNotLandedText("main", "0123456789abcdef0123456789abcdef01234567"));

        await f.Repos.ReconcileSyncNoteAsync(ada.TeamId, repo, Ct);

        Assert.Equal(TeamRepos.BaseNotLandedText("main", main), f.Repos.SyncNote(ada.TeamId));
    }

    [Fact]
    public async Task ASync_KeepsACheckedOutLineThatHolds_AndDropsOneWhoseBranchHasItsParkedTip()
    {
        var f = new TeamsFixture();
        using var _f = f;
        var (_, ada, ben) = f.Team();
        var repo = (await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct)).Path;
        TeamSyncTests.Commit(repo, "a.txt", "a\n", "base");
        var adaBranch = TeamRepos.BranchFor("Alpha", ada.Name);
        var benBranch = TeamRepos.BranchFor("Alpha", ben.Name);
        // Ada's clone work is parked (her branch lacks it); Ben's branch already has his.
        TeamSyncTests.BranchWithWork(repo, adaBranch, "ada.txt", "branch\n");
        AgentGit.Host(repo, "update-ref", Staging(adaBranch), TeamSyncTests.BranchWithWork(repo, "park/tmp", "ada-clone.txt", "clone\n"));
        AgentGit.Host(repo, "update-ref", "-d", "refs/heads/park/tmp");
        AgentGit.Host(repo, "update-ref", Staging(benBranch), TeamSyncTests.BranchWithWork(repo, benBranch, "ben.txt", "ben\n"));
        var adaLine = $"{adaBranch} is checked out in {repo}, so the app did not update it; the clone's work is at {Staging(adaBranch)}";
        var benLine = $"{benBranch} is checked out in {repo}, so the app did not update it; the clone's work is at {Staging(benBranch)}";
        SeedNote(f, ada.TeamId, adaLine + "\n" + benLine);

        var sync = await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);

        Assert.NotEqual("conflict", sync.Outcome);
        Assert.Equal(adaLine, f.Repos.SyncNote(ada.TeamId));
        Assert.Equal(adaLine, Assert.Single(await f.Repos.SyncNotesAsync(Ct)).Note);
    }

    // ------------------------------------------------------------------ through a real fetch-back (git's local transport)

    private static async Task<(TeamsFixture F, MemberRef Manager, MemberRef Ada, string Picked)> NeverPullRequestsTeamAsync()
    {
        SandboxGit.RequireLocalTransport();
        var f = new TeamsFixture();
        var (manager, ada, _) = f.Team();
        var (picked, _) = TeamReposTests.PersonsRepoWithOrigin(f);
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", picked, Ct);
        f.Repos.SetPullRequestMode(ada.TeamId, null, RepoPullRequests.Never);
        AgentGit.Host(picked, "checkout", "-q", "--detach");
        return (f, manager, ada, picked);
    }

    [Fact]
    public async Task AFetchBack_DropsBothLines_WhenItFindsTheBaseLevelWithTheManagers()
    {
        var (f, manager, _, picked) = await NeverPullRequestsTeamAsync();
        using var _f = f;
        var clone = await f.PrepareAsync(manager, Ct);
        File.WriteAllText(Path.Combine(clone.ClonePath, "m.txt"), "m");
        AgentGit.Ok(clone, "add", "m.txt");
        AgentGit.Ok(clone, "commit", "-q", "-m", "m");
        AgentGit.Ok(clone, "branch", "-f", "trunk", "HEAD");
        var tip = AgentGit.Ok(clone, "rev-parse", "HEAD");
        // The team repository's base moves on by the person's own commit: the Manager's trunk is parked, not landed.
        AgentGit.Host(picked, "checkout", "-q", "trunk");
        File.WriteAllText(Path.Combine(picked, "p.txt"), "p");
        AgentGit.Host(picked, "add", "p.txt");
        AgentGit.Host(picked, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "-m", "p");
        AgentGit.Host(picked, "checkout", "-q", "--detach");
        await f.Repos.FetchBackAsync(manager, Ct);
        Assert.StartsWith("trunk not landed: ", f.Repos.SyncNote(manager.TeamId));
        SeedNote(f, manager.TeamId, f.Repos.SyncNote(manager.TeamId) + "\n" + CheckedOut("trunk", picked));

        // The person moves trunk to the Manager's by hand; the next fetch-back finds it level.
        AgentGit.Host(picked, "update-ref", "refs/heads/trunk", tip);
        await f.Repos.FetchBackAsync(manager, Ct);

        Assert.Null(f.Repos.SyncNote(manager.TeamId));
        Assert.Empty(await f.Repos.SyncNotesAsync(Ct));
    }

    [Fact]
    public async Task AMembersFetchBack_DropsAStaleLine_AboutItsBranch()
    {
        var (f, _, ada, _) = await NeverPullRequestsTeamAsync();
        using var _f = f;
        await f.PrepareAsync(ada, Ct);
        var branch = TeamRepos.BranchFor("Alpha", ada.Name);
        SeedNote(f, ada.TeamId, $"{branch} moved while its work was being brought in; the clone's work is at {Staging(branch)}");

        await f.Repos.FetchBackAsync(ada, Ct);

        Assert.Null(f.Repos.SyncNote(ada.TeamId)); // nothing is parked for it
    }
}
