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

    // ------------------------------------------------------------------ an extra repository with the same base name

    /// <summary>
    /// <see cref="DivergedAsync"/> with a writable extra "cloud" set to never, its main also parked and diverged, and the
    /// main repository set to never too. Returns the extra's folder, its parked tip and its main's.
    /// </summary>
    private static async Task<(TeamsFixture F, MemberRef Ada, string Repo, string Parked, string Main, string Extra, string ExtraParked, string ExtraMain)> BothDivergedAsync()
    {
        var (f, ada, repo, parked, main) = await DivergedAsync();
        var extra = Path.Combine(f.Db.Dir, "cloud");
        Directory.CreateDirectory(extra);
        AgentGit.Host(extra, "init", "-q", "-b", "main");
        TeamSyncTests.Commit(extra, "a.txt", "a\n", "base");
        var extraParked = TeamSyncTests.BranchWithWork(extra, "park/tmp", "m.txt", "cloud manager's\n");
        AgentGit.Host(extra, "update-ref", Staging("main"), extraParked);
        AgentGit.Host(extra, "update-ref", "-d", "refs/heads/park/tmp");
        var extraMain = TeamSyncTests.Commit(extra, "p.txt", "cloud person's\n", "the person's own");
        AgentGit.Host(extra, "checkout", "-q", "--detach");
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", extra, null, writable: true, Ct);
        using (var c = Db.Open(f.Db.ConnectionString))
            c.Exec("UPDATE team_extra_repos SET base_branch = 'main' WHERE team_id = $t;", ("$t", ada.TeamId));
        f.Repos.SetPullRequestMode(ada.TeamId, null, RepoPullRequests.Never);
        f.Repos.SetPullRequestMode(ada.TeamId, "cloud", RepoPullRequests.Never);
        return (f, ada, repo, parked, main, extra, extraParked, extraMain);
    }

    private static string Both(string main, string extraMain) =>
        TeamRepos.BaseNotLandedText("main", main) + "\ncloud: " + TeamRepos.BaseNotLandedText("main", extraMain);

    [Fact]
    public async Task ASync_WritesEachRepositorysNotLandedLine_AndEachGoesOnItsOwn()
    {
        var (f, ada, repo, parked, main, extra, extraParked, extraMain) = await BothDivergedAsync();
        using var _f = f;

        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);
        Assert.Equal(Both(main, extraMain), f.Repos.SyncNote(ada.TeamId));
        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);
        Assert.Equal(Both(main, extraMain), f.Repos.SyncNote(ada.TeamId));

        // The main repository's main takes the parked tip: its line goes, the extra's stays.
        AgentGit.Host(repo, "update-ref", "refs/heads/main", parked);
        Assert.Equal("cloud: " + TeamRepos.BaseNotLandedText("main", extraMain), (await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Note);

        AgentGit.Host(extra, "update-ref", "refs/heads/main", extraParked);
        Assert.Null((await f.Repos.SyncStateAsync(ada.TeamId, Ct)).Note);
    }

    [Fact]
    public async Task AnExtrasParkedTip_DoesNotKeepTheMainRepositorysLines()
    {
        var (f, ada, repo, parked, main, _, _, extraMain) = await BothDivergedAsync();
        using var _f = f;
        SeedNote(f, ada.TeamId, TeamRepos.BaseNotLandedText("main", main) + "\n" + CheckedOut("main", repo)
            + "\ncloud: " + TeamRepos.BaseNotLandedText("main", "0123456789abcdef0123456789abcdef01234567"));
        AgentGit.Host(repo, "update-ref", "refs/heads/main", parked);

        await f.Repos.ReconcileSyncNoteAsync(ada.TeamId, repo, Ct);

        // The extra's line takes its own base's sha.
        Assert.Equal("cloud: " + TeamRepos.BaseNotLandedText("main", extraMain), f.Repos.SyncNote(ada.TeamId));
    }

    [Fact]
    public async Task ASync_LeavesNoLine_ForAnExtraOnAuto_AndTheMainOnesLineStays()
    {
        var (f, ada, _, _, main, _, _, extraMain) = await BothDivergedAsync();
        using var _f = f;
        SeedNote(f, ada.TeamId, Both(main, extraMain));
        f.Repos.SetPullRequestMode(ada.TeamId, "cloud", RepoPullRequests.Auto);

        await f.Repos.SyncNowAsync(ada.TeamId, "Alpha", Ct);

        Assert.Equal(TeamRepos.BaseNotLandedText("main", main), f.Repos.SyncNote(ada.TeamId));
    }

    [Fact]
    public void TheMainRepositorysLine_IsAdded_WhenAnExtrasLineEndsWithTheSameText()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var main = $"main moved while the Manager's was being brought in; it is at {Staging("main")}";
        var extra = "cloud: " + main;

        f.Repos.AddSyncNote(ada.TeamId, extra);
        f.Repos.AddSyncNote(ada.TeamId, main);
        Assert.Equal(extra + "\n" + main, f.Repos.SyncNote(ada.TeamId));

        f.Repos.AddSyncNote(ada.TeamId, extra);
        f.Repos.AddSyncNote(ada.TeamId, main);
        Assert.Equal(extra + "\n" + main, f.Repos.SyncNote(ada.TeamId));
    }

    [Fact]
    public void ATextOfSeveralLines_IsAddedOnce_AlsoAfterItsEmptyLineWasDropped()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        // Git's own error text is part of some lines, and it has line breaks.
        var text = "main is checked out in x and the fast-forward failed (error: it would be overwritten\n\nAborting), so the app did not update it";
        var extra = "cloud: " + text;

        f.Repos.AddSyncNote(ada.TeamId, extra);
        f.Repos.AddSyncNote(ada.TeamId, text);
        f.Repos.AddSyncNote(ada.TeamId, extra);
        f.Repos.AddSyncNote(ada.TeamId, text);
        Assert.Equal(extra + "\n" + text, f.Repos.SyncNote(ada.TeamId));

        // Replacing a base's line rewrites the note without its empty lines.
        var rewritten = (extra + "\n" + text).Replace("\n\n", "\n");
        SeedNote(f, ada.TeamId, rewritten);
        f.Repos.AddSyncNote(ada.TeamId, text);
        Assert.Equal(rewritten, f.Repos.SyncNote(ada.TeamId));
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
