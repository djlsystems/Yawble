using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A writable extra repository goes by its own Pull requests setting, as the main one does: set to never, the Manager
/// clone's base comes back (fast-forward only), is written to the shared view and pushed; what cannot land is said with
/// the repository's name, apart from the main repository's line although both bases are called trunk. Local
/// repositories in temp dirs, no network.
/// </summary>
public class ExtraBaseBranchFetchBackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Staging = "refs/sandbox/fetch/trunk";

    private sealed record Setup(TeamsFixture F, MemberRef Manager, MemberRef Ada, string Main, string MainBare, string Extra, string ExtraBare);

    private static async Task<Setup> Team(bool mainNever, bool extraNever, bool writable = true)
    {
        SandboxGit.RequireLocalTransport();
        var f = new TeamsFixture();
        var (manager, ada, _) = f.Team();
        var (main, mainBare) = TeamReposTests.PersonsRepoWithOrigin(f);
        var dir = Path.Combine(f.Db.Dir, "extra");
        Directory.CreateDirectory(dir);
        var (extra, extraBare) = TeamReposTests.PersonsRepoWithOrigin(dir);
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", main, Ct);
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", extra, null, writable, Ct);
        if (mainNever) f.Repos.SetPullRequestMode(ada.TeamId, null, RepoPullRequests.Never);
        if (extraNever) f.Repos.SetPullRequestMode(ada.TeamId, "cloud", RepoPullRequests.Never);
        AgentGit.Host(main, "checkout", "-q", "--detach");
        AgentGit.Host(extra, "checkout", "-q", "--detach");
        return new Setup(f, manager, ada, main, mainBare, extra, extraBare);
    }

    private static string Git(MemberCheckout checkout, string clone, params string[] args)
    {
        var r = AgentGit.Run(clone, checkout.Workspace, args);
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>A commit that only the clone's trunk gets: the member's own branch stays where it was.</summary>
    private static string MoveBaseOnly(MemberCheckout checkout, string clone, string file, string? trailer = null)
    {
        var branch = Git(checkout, clone, "branch", "--show-current");
        Git(checkout, clone, "checkout", "-q", "--detach");
        File.WriteAllText(Path.Combine(clone, file), file);
        Git(checkout, clone, "add", file);
        string[] message = trailer is null ? ["-m", file] : ["-m", file, "-m", trailer];
        Git(checkout, clone, ["-c", "user.name=a", "-c", "user.email=a@x", "commit", "-q", .. message]);
        var tip = Git(checkout, clone, "rev-parse", "HEAD");
        Git(checkout, clone, "branch", "-f", "trunk", "HEAD");
        Git(checkout, clone, "checkout", "-q", branch);
        return tip;
    }

    /// <summary>The host repository's trunk moves on by the person's own commit: the clone's is then diverged from it.</summary>
    private static string MoveHostBase(string repo, string file)
    {
        AgentGit.Host(repo, "checkout", "-q", "trunk");
        var tip = TeamSyncTests.Commit(repo, file, "person\n", "the person's own");
        AgentGit.Host(repo, "checkout", "-q", "--detach");
        return tip;
    }

    private static string NotLanded(string moved) =>
        $"trunk not landed: the base moved to {moved[..7]}; merge it into the team branch and move trunk again";

    private static string Trunk(string repo) => AgentGit.Host(repo, "rev-parse", "refs/heads/trunk");

    [Fact]
    public async Task TheExtrasBase_ComesBack_AsAFastForward_AndTheMainOneOnAutoDoesNot()
    {
        var s = await Team(mainNever: false, extraNever: true);
        using var _f = s.F;
        var checkout = await s.F.Repos.PrepareAsync(s.Manager, Ct);
        var mainBefore = Trunk(s.Main);
        MoveBaseOnly(checkout, checkout.ClonePath, "main.txt");
        var tip = MoveBaseOnly(checkout, Assert.Single(checkout.Extras).Path, "api.txt");

        Assert.Null((await s.F.Repos.FetchBackAsync(s.Manager, Ct)).Error);

        Assert.Equal(tip, Trunk(s.Extra));
        Assert.Equal(mainBefore, Trunk(s.Main));
        Assert.Null(s.F.Repos.SyncNote(s.Manager.TeamId));
    }

    [Fact]
    public async Task TheExtrasBase_IsPushedToItsOrigin_AndTheReportNamesIt()
    {
        var s = await Team(mainNever: false, extraNever: true);
        using var _f = s.F;
        var checkout = await s.F.Repos.PrepareAsync(s.Manager, Ct);
        var tip = MoveBaseOnly(checkout, Assert.Single(checkout.Extras).Path, "api.txt");
        Assert.Null((await s.F.Repos.FetchBackAsync(s.Manager, Ct)).Error);

        var report = await s.F.Repos.PublishAsync(s.Manager, Ct);

        Assert.Equal(TeamPublishResult.Published, report.Result);
        Assert.Contains("cloud: trunk", report.Branches);
        Assert.DoesNotContain("trunk", report.Branches);
        Assert.Equal(tip, Trunk(s.ExtraBare));
        Assert.Equal(TeamPublishResult.NothingToPublish, (await s.F.Repos.PublishAsync(s.Manager, Ct)).Result);
    }

    [Fact]
    public async Task TheExtrasBase_IsNotPushed_WhenOriginsIsNotAnAncestorOfIt()
    {
        var s = await Team(mainNever: false, extraNever: true);
        using var _f = s.F;
        var checkout = await s.F.Repos.PrepareAsync(s.Manager, Ct);
        MoveBaseOnly(checkout, Assert.Single(checkout.Extras).Path, "api.txt");
        Assert.Null((await s.F.Repos.FetchBackAsync(s.Manager, Ct)).Error);
        // Origin moves on by someone else's commit, and the host repository has seen it.
        var theirs = AgentGit.Host(s.ExtraBare, "-c", "user.name=p", "-c", "user.email=p@x", "commit-tree", "trunk^{tree}", "-p", "trunk", "-m", "theirs");
        AgentGit.Host(s.ExtraBare, "update-ref", "refs/heads/trunk", theirs);
        AgentGit.Host(s.Extra, "fetch", "-q", "origin");

        await s.F.Repos.PublishAsync(s.Manager, Ct);

        Assert.Equal(theirs, Trunk(s.ExtraBare));
    }

    [Fact]
    public async Task TheSharedBundle_HoldsTheNewBase_WhenOnlyTheBaseMoved()
    {
        var s = await Team(mainNever: true, extraNever: true);
        using var _f = s.F;
        var checkout = await s.F.Repos.PrepareAsync(s.Manager, Ct);
        var clone = Assert.Single(checkout.Extras).Path;
        var tip = MoveBaseOnly(checkout, clone, "api.txt");
        var mainTip = MoveBaseOnly(checkout, checkout.ClonePath, "main.txt");

        Assert.Null((await s.F.Repos.FetchBackAsync(s.Manager, Ct)).Error);

        foreach (var (shared, expected) in new[] { (s.F.Repos.ExtraSharedPath("Alpha", "cloud"), tip), (s.F.Repos.SharedRepoPath("Alpha"), mainTip) })
            Assert.Contains($"{expected} refs/heads/trunk",
                AgentGit.Host(shared, "bundle", "list-heads", Path.Combine(shared, TeamRepos.SharedBundleFile)));
    }

    [Fact]
    public async Task EachRepositorysNotLandedLine_IsSetAndClearedOnItsOwn_AndSurvivesASync()
    {
        var s = await Team(mainNever: true, extraNever: true);
        using var _f = s.F;
        var teamId = s.Manager.TeamId;
        var checkout = await s.F.Repos.PrepareAsync(s.Manager, Ct);
        var mainOriginal = Trunk(s.Main);
        var extraOriginal = Trunk(s.Extra);
        var mainTip = MoveBaseOnly(checkout, checkout.ClonePath, "main.txt");
        var extraTip = MoveBaseOnly(checkout, Assert.Single(checkout.Extras).Path, "api.txt");
        var mainMoved = MoveHostBase(s.Main, "p.txt");
        var extraMoved = MoveHostBase(s.Extra, "q.txt");

        var result = await s.F.Repos.FetchBackAsync(s.Manager, Ct);

        Assert.Null(result.Error);
        Assert.Equal(extraMoved, Trunk(s.Extra));
        Assert.Equal(extraTip, AgentGit.Host(s.Extra, "rev-parse", Staging));
        var both = NotLanded(mainMoved) + "\n" + "cloud: " + NotLanded(extraMoved);
        Assert.Equal(both, s.F.Repos.SyncNote(teamId));

        await s.F.Repos.SyncNowAsync(teamId, "Alpha", Ct);
        Assert.Equal(both, s.F.Repos.SyncNote(teamId));

        // Only the main repository's base is put right: its line goes, the extra's stays.
        AgentGit.Host(s.Main, "update-ref", "refs/heads/trunk", mainOriginal);
        await s.F.Repos.FetchBackAsync(s.Manager, Ct);
        Assert.Equal(mainTip, Trunk(s.Main));
        Assert.Equal("cloud: " + NotLanded(extraMoved), s.F.Repos.SyncNote(teamId));

        AgentGit.Host(s.Extra, "update-ref", "refs/heads/trunk", extraOriginal);
        await s.F.Repos.FetchBackAsync(s.Manager, Ct);
        Assert.Equal(extraTip, Trunk(s.Extra));
        Assert.Null(s.F.Repos.SyncNote(teamId));
    }

    [Fact]
    public async Task ACheckedOutLine_OfAnExtra_StartsWithItsName()
    {
        var s = await Team(mainNever: false, extraNever: true);
        using var _f = s.F;
        var checkout = await s.F.Repos.PrepareAsync(s.Manager, Ct);
        MoveBaseOnly(checkout, Assert.Single(checkout.Extras).Path, "api.txt");
        AgentGit.Host(s.Extra, "checkout", "-q", "trunk");
        File.WriteAllText(Path.Combine(s.Extra, "README.md"), "uncommitted");

        Assert.Null((await s.F.Repos.FetchBackAsync(s.Manager, Ct)).Error);

        Assert.StartsWith("cloud: trunk is checked out in ", s.F.Repos.SyncNote(s.Manager.TeamId));
    }

    [Fact]
    public async Task AnErrorThatIsNotParked_IsReportedWithTheRepositorysName()
    {
        var s = await Team(mainNever: false, extraNever: true);
        using var _f = s.F;
        var checkout = await s.F.Repos.PrepareAsync(s.Manager, Ct);
        var before = Trunk(s.Extra);
        MoveBaseOnly(checkout, Assert.Single(checkout.Extras).Path, "api.txt", "Co-Authored-By: Claude <noreply@anthropic.com>");

        var result = await s.F.Repos.FetchBackAsync(s.Manager, Ct);

        Assert.StartsWith("cloud: ", result.Error);
        Assert.Contains("trunk", result.Error);
        Assert.Equal(before, Trunk(s.Extra));
    }

    [Theory]
    [InlineData(false, true, true)]   // the extra on auto, the main one on never
    [InlineData(true, false, true)]   // a member who is not the Manager
    [InlineData(true, true, false)]   // a read-only extra
    public async Task TheExtrasBase_IsLeftAlone(bool extraNever, bool byManager, bool writable)
    {
        var s = await Team(mainNever: true, extraNever, writable);
        using var _f = s.F;
        var member = byManager ? s.Manager : s.Ada;
        var checkout = await s.F.Repos.PrepareAsync(member, Ct);
        var before = Trunk(s.Extra);
        if (writable) MoveBaseOnly(checkout, Assert.Single(checkout.Extras).Path, "api.txt");

        Assert.Null((await s.F.Repos.FetchBackAsync(member, Ct)).Error);
        await s.F.Repos.PublishAsync(member, Ct);

        Assert.Equal(before, Trunk(s.Extra));
        Assert.Equal(before, Trunk(s.ExtraBare));
        Assert.Equal("", AgentGit.Host(s.Extra, "for-each-ref", Staging));
    }
}
