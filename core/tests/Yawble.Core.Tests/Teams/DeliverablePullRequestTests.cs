using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The pull request the app opens for a finished deliverable's team branch once it is on origin: one already open for
/// the head is reused, a refusal is recorded with the CLI's words and never thrown, and the app never merges. No
/// network and no git transport: origin is a GitHub address never contacted, and "pushed" is origin's remote-tracking
/// ref as a push leaves it.
/// </summary>
public class DeliverablePullRequestTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Origin = "https://github.com/example/service.git";

    private sealed class FakePullRequests : IPullRequestProvider
    {
        public IReadOnlyDictionary<string, string>? Open { get; init; } = new Dictionary<string, string>();
        public Exception? Refuse { get; init; }
        public List<(string Head, string Base, string Title, string Body)> Opened { get; } = [];
        public List<string> OpenedIn { get; } = [];
        public int Lists { get; private set; }
        public int Merges { get; private set; }

        public RepoProviderKind Kind => RepoProviderKind.GitHub;
        public string Cli => "gh";

        public Task<string> OpenAsync(string repoPath, string head, string baseBranch, string title, string body, CancellationToken ct)
        {
            if (Refuse is not null) throw Refuse;
            Opened.Add((head, baseBranch, title, body));
            OpenedIn.Add(repoPath);
            return Task.FromResult("https://github.com/example/service/pull/12\n");
        }

        public Task<IReadOnlyDictionary<string, string>?> OpenListAsync(string repoPath, CancellationToken ct)
        {
            Lists++;
            return Task.FromResult(Open);
        }

        public Task<string> MergeAsync(string repoPath, long number, CancellationToken ct)
        {
            Merges++;
            return Task.FromResult("merged");
        }

        public Task<PullRequestInfo> ViewAsync(string repoPath, long number, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<string> OpenArgs(string head, string baseBranch, string title, string body) => [];
        public IReadOnlyList<string> StatusArgs(string head) => [];
    }

    /// <summary>
    /// A team whose repository's origin is on GitHub, with a team branch holding one commit the base lacks. With
    /// <paramref name="pushed"/>, origin has the team branch (as the run's publish leaves it).
    /// </summary>
    private static async Task<(TeamsFixture F, MemberRef Manager, string Picked)> TeamWithFinishedBranch(bool pushed = true, bool work = true)
    {
        var f = new TeamsFixture();
        var (manager, _, _) = f.Team();
        var picked = RepoWithTeamBranch(Path.Combine(f.Db.Dir, "persons-repo"), Origin, pushed, work);
        await f.Repos.UseExistingRepoAsync(manager.TeamId, "Alpha", picked, Ct);
        return (f, manager, picked);
    }

    /// <summary>A repository on base trunk with origin <paramref name="origin"/> (never contacted) and team/alpha.</summary>
    private static string RepoWithTeamBranch(string picked, string origin, bool pushed = true, bool work = true)
    {
        Directory.CreateDirectory(picked);
        AgentGit.Host(picked, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(picked, "README.md"), "# service\n");
        AgentGit.Host(picked, "add", "README.md");
        AgentGit.Host(picked, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        AgentGit.Host(picked, "remote", "add", "origin", origin);
        AgentGit.Host(picked, "update-ref", "refs/remotes/origin/trunk", "refs/heads/trunk");
        AgentGit.Host(picked, "branch", "team/alpha");
        if (work)
        {
            AgentGit.Host(picked, "checkout", "-q", "team/alpha");
            File.WriteAllText(Path.Combine(picked, "feature.txt"), "done\n");
            AgentGit.Host(picked, "add", "feature.txt");
            AgentGit.Host(picked, "-c", "user.name=Manager", "-c", "user.email=m@example.invalid", "commit", "-q", "-m", "the feature");
            AgentGit.Host(picked, "checkout", "-q", "trunk");
        }
        if (pushed) AgentGit.Host(picked, "update-ref", "refs/remotes/origin/team/alpha", "refs/heads/team/alpha");
        return picked;
    }

    private static TeamRepos With(TeamsFixture f, IPullRequestProvider? prs) =>
        new(f.AppRoot, f.Db.ConnectionString) { PullRequestsFor = _ => prs };

    [Fact]
    public async Task AfterThePush_APullRequestIsOpenedFromTheTeamBranchIntoTheBase_AndRecordedOnTheDeliverable()
    {
        var (f, manager, _) = await TeamWithFinishedBranch();
        using (f)
        {
            var fake = new FakePullRequests();
            var repos = With(f, fake);
            var push = new TeamPublishReport(TeamPublishResult.Published, ["team/alpha"]);

            var result = Assert.Single(await repos.OpenPullRequestsAsync(manager, 41, "Add the feature", "Delivered: the feature.", push, Ct));

            Assert.Equal([("team/alpha", "trunk", "Add the feature", "Delivered: the feature.")], fake.Opened);
            Assert.Equal(0, fake.Merges);
            Assert.Equal(DeliverablePullRequest.Opened, result.State);
            Assert.Equal("https://github.com/example/service/pull/12", result.Url);
            Assert.Null(result.Reason);
            var recorded = Assert.Single(repos.PullRequestsOf(41));
            Assert.Equal((TeamRepos.MainRepoName, "team/alpha", "trunk", DeliverablePullRequest.Opened, "https://github.com/example/service/pull/12"),
                (recorded.Repo, recorded.Head, recorded.Base, recorded.State, recorded.Url));
            // What became of the push rides with the run end, read from git (origin has the team's tip); it is not stored.
            Assert.Equal(DeliverablePullRequest.Pushed, result.Push);
            Assert.Null(recorded.Push);
            Assert.Empty(repos.PullRequestsOf(42));
        }
    }

    [Fact]
    public async Task APullRequestAlreadyOpenForTheTeamBranch_IsReusedWithItsAddress_AndNoSecondIsOpened()
    {
        var (f, manager, _) = await TeamWithFinishedBranch();
        using (f)
        {
            var fake = new FakePullRequests { Open = new Dictionary<string, string> { ["team/alpha"] = "#7 Add the feature", ["other"] = "#3 Other" } };
            var repos = With(f, fake);

            var result = Assert.Single(await repos.OpenPullRequestsAsync(manager, 41, "Add the feature", "body", TeamPublishReport.Nothing, Ct));

            Assert.Empty(fake.Opened);
            Assert.Equal(DeliverablePullRequest.Existing, result.State);
            Assert.Equal("https://github.com/example/service/pull/7", result.Url);
            Assert.Equal(DeliverablePullRequest.Existing, Assert.Single(repos.PullRequestsOf(41)).State);
        }
    }

    [Fact]
    public async Task ARefusedOpen_IsRecordedWithTheClisWords_AndNeverThrown()
    {
        var (f, manager, _) = await TeamWithFinishedBranch();
        using (f)
        {
            var fake = new FakePullRequests { Open = null, Refuse = new ArgumentException("gh refused: HTTP 401: Bad credentials (if gh is not signed in on this computer: gh auth login)") };
            var repos = With(f, fake);

            var result = Assert.Single(await repos.OpenPullRequestsAsync(manager, 41, "t", "b", TeamPublishReport.Nothing, Ct));

            Assert.Equal(DeliverablePullRequest.None, result.State);
            Assert.Null(result.Url);
            Assert.Contains("HTTP 401: Bad credentials", result.Reason);
            Assert.Contains("gh auth login", result.Reason);
            Assert.Equal(result.Reason, Assert.Single(repos.PullRequestsOf(41)).Reason);
        }
    }

    [Fact]
    public async Task AnUnexpectedFailureOfTheCli_IsRecordedToo()
    {
        var (f, manager, _) = await TeamWithFinishedBranch();
        using (f)
        {
            var repos = With(f, new FakePullRequests { Refuse = new InvalidOperationException("gh could not be started") });
            var result = Assert.Single(await repos.OpenPullRequestsAsync(manager, 41, "t", "b", null, Ct));
            Assert.Equal(DeliverablePullRequest.None, result.State);
            Assert.Contains("gh could not be started", result.Reason);
        }
    }

    [Fact]
    public async Task ABranchNotOnOrigin_OrAddingNothingToTheBase_OpensNone_AndSaysWhy()
    {
        var (f, manager, _) = await TeamWithFinishedBranch(pushed: false);
        using (f)
        {
            var fake = new FakePullRequests();
            var push = new TeamPublishReport(TeamPublishResult.PushFailed, ["team/alpha"], "fatal: unable to access the origin");
            var result = Assert.Single(await With(f, fake).OpenPullRequestsAsync(manager, 41, "t", "b", push, Ct));
            Assert.Equal(DeliverablePullRequest.None, result.State);
            Assert.Contains("team/alpha is not on main's origin", result.Reason);
            Assert.Contains("unable to access the origin", result.Reason);
            Assert.Equal(DeliverablePullRequest.PushFailed, result.Push);
            Assert.Empty(fake.Opened);
            // A refused push: the short reason, as the publish reports it.
            var refused = new TeamPublishReport(TeamPublishResult.Rejected, ["team/alpha"], PushRefusal.ReasonOf([("team/alpha", PushRefusal.Rewritten)]), []);
            Assert.Equal("team/alpha is not on main's origin (the push did not go: team/alpha: rewritten after it was pushed), so no pull request was opened",
                Assert.Single(await With(f, fake).OpenPullRequestsAsync(manager, 41, "t", "b", refused, Ct)).Reason);
            // The same branch not on origin with a publish that did not fail: not pushed, never "failed".
            Assert.Equal(DeliverablePullRequest.NotPushed,
                Assert.Single(await With(f, fake).OpenPullRequestsAsync(manager, 41, "t", "b", TeamPublishReport.Nothing, Ct)).Push);
        }

        var (g, manager2, _) = await TeamWithFinishedBranch(work: false);
        using (g)
        {
            var fake = new FakePullRequests();
            var result = Assert.Single(await With(g, fake).OpenPullRequestsAsync(manager2, 41, "t", "b", null, Ct));
            Assert.Equal(DeliverablePullRequest.None, result.State);
            Assert.Contains("adds nothing to trunk", result.Reason);
            Assert.Empty(fake.Opened);
        }
    }

    [Fact]
    public async Task ARepositoryWithNoOrigin_OrNoProvider_OpensNone_AndSaysWhy()
    {
        var (f, manager, picked) = await TeamWithFinishedBranch();
        using (f)
        {
            var noProvider = Assert.Single(await With(f, null).OpenPullRequestsAsync(manager, 41, "t", "b", null, Ct));
            Assert.Equal(DeliverablePullRequest.None, noProvider.State);
            Assert.Contains("cannot be opened from here", noProvider.Reason);
            Assert.Equal(DeliverablePullRequest.Pushed, noProvider.Push);

            f.Repos.SetPushesToOrigin(manager.TeamId, false);
            Assert.Equal(DeliverablePullRequest.PushOff, Assert.Single(await With(f, null).OpenPullRequestsAsync(manager, 41, "t", "b", null, Ct)).Push);
            f.Repos.SetPushesToOrigin(manager.TeamId, true);

            AgentGit.Host(picked, "remote", "remove", "origin");
            var noOrigin = Assert.Single(await With(f, new FakePullRequests()).OpenPullRequestsAsync(manager, 41, "t", "b", null, Ct));
            Assert.Equal(DeliverablePullRequest.None, noOrigin.State);
            Assert.Contains("no origin", noOrigin.Reason);
            Assert.Equal(DeliverablePullRequest.NoOrigin, noOrigin.Push);
            // The newer outcome replaces the older one for the same repository.
            Assert.Contains("no origin", Assert.Single(f.Repos.PullRequestsOf(41)).Reason);
        }
    }

    // ------------------------------------------------------------------ a repository set to never

    /// <summary>
    /// TeamRepos with a counting provider and a stand-in for the fetch of origin's base (no git transport): it runs
    /// <paramref name="onFetch"/> in the repository, as a fetch that finds origin moved would, or fails when it is null
    /// and <paramref name="fetchFails"/>.
    /// </summary>
    private static TeamRepos Never(TeamsFixture f, FakePullRequests fake, List<RepoProviderKind> asked, Action<string>? onFetch = null, bool fetchFails = false) =>
        new(f.AppRoot, f.Db.ConnectionString, log: line => { lock (f.Log) f.Log.Add(line); })
        {
            PullRequestsFor = kind => { asked.Add(kind); return fake; },
            FetchOriginSeam = (path, _) =>
            {
                onFetch?.Invoke(path);
                return Task.FromResult(fetchFails ? new GitResult(128, "", "fatal: unable to access the origin") : new GitResult(0, "", ""));
            },
        };

    private static string Sha7(string repo, string reference) => AgentGit.Host(repo, "rev-parse", reference)[..7];

    [Fact]
    public async Task SetToNever_WorkMergedAndOnOriginsBase_NoProviderIsAsked_AndTheRowSaysOriginHasIt()
    {
        var (f, manager, picked) = await TeamWithFinishedBranch();
        using (f)
        {
            f.Repos.SetPullRequestMode(manager.TeamId, "main", RepoPullRequests.Never);
            // The team merged into trunk and pushed it: origin's trunk is seen only after the fetch.
            AgentGit.Host(picked, "merge", "-q", "--ff-only", "team/alpha");
            var fake = new FakePullRequests();
            var asked = new List<RepoProviderKind>();
            var fetched = new List<string>();
            var repos = Never(f, fake, asked, path => { fetched.Add(path); AgentGit.Host(path, "update-ref", "refs/remotes/origin/trunk", "refs/heads/trunk"); });

            var row = Assert.Single(await repos.OpenPullRequestsAsync(manager, 40, "t", "b", TeamPublishReport.Nothing, Ct));

            Assert.Empty(asked);
            Assert.Equal(0, fake.Lists);
            Assert.Empty(fake.Opened);
            Assert.Single(fetched);
            Assert.Equal(DeliverablePullRequest.Direct, row.State);
            Assert.Null(row.Url);
            Assert.Equal($"merged into trunk at {Sha7(picked, "trunk")}, origin/trunk has it", row.Reason);
            var recorded = Assert.Single(repos.PullRequestsOf(40));
            Assert.Equal((TeamRepos.MainRepoName, "team/alpha", "trunk", DeliverablePullRequest.Direct, (string?)null, row.Reason),
                (recorded.Repo, recorded.Head, recorded.Base, recorded.State, recorded.Url, recorded.Reason));
        }
    }

    [Fact]
    public async Task SetToNever_MergedOnlyIntoTheLocalBase_SaysNotPushed_EvenWhenTheFetchFails()
    {
        var (f, manager, picked) = await TeamWithFinishedBranch();
        using (f)
        {
            f.Repos.SetPullRequestMode(manager.TeamId, null, RepoPullRequests.Never);
            AgentGit.Host(picked, "merge", "-q", "--ff-only", "team/alpha");
            var fake = new FakePullRequests();
            var asked = new List<RepoProviderKind>();

            var row = Assert.Single(await Never(f, fake, asked, fetchFails: true).OpenPullRequestsAsync(manager, 40, "t", "b", null, Ct));

            Assert.Empty(asked);
            Assert.Equal(DeliverablePullRequest.Direct, row.State);
            Assert.Equal($"merged into trunk at {Sha7(picked, "trunk")}, but origin/trunk does not have it (not pushed)", row.Reason);
            Assert.Contains(f.Log, l => l.Contains("could not fetch origin's trunk") && l.Contains("unable to access the origin"));
        }
    }

    [Fact]
    public async Task SetToNever_WorkOnlyOnTheTeamBranch_OrNoTeamBranch_SaysSo()
    {
        var (f, manager, picked) = await TeamWithFinishedBranch();
        using (f)
        {
            f.Repos.SetPullRequestMode(manager.TeamId, "MAIN", RepoPullRequests.Never);
            var fake = new FakePullRequests();
            var asked = new List<RepoProviderKind>();
            var repos = Never(f, fake, asked);

            var only = Assert.Single(await repos.OpenPullRequestsAsync(manager, 40, "t", "b", null, Ct));
            Assert.Equal((DeliverablePullRequest.Direct, "only on team/alpha, trunk not updated"), (only.State, only.Reason));

            AgentGit.Host(picked, "branch", "-D", "team/alpha");
            var none = Assert.Single(await repos.OpenPullRequestsAsync(manager, 41, "t", "b", null, Ct));
            Assert.Equal((DeliverablePullRequest.Direct, "main has no branch team/alpha, so there is nothing to report"), (none.State, none.Reason));

            Assert.Empty(asked);
            Assert.Equal(0, fake.Lists);
            Assert.Empty(fake.Opened);
        }
    }

    [Fact]
    public async Task NoSetting_OrSetBackToAuto_TheProviderIsAskedAsBefore()
    {
        var (f, manager, _) = await TeamWithFinishedBranch();
        using (f)
        {
            Assert.False(f.Repos.NoPullRequests(manager.TeamId, null));
            var fake = new FakePullRequests();
            var asked = new List<RepoProviderKind>();
            var fetched = 0;
            var repos = Never(f, fake, asked, _ => fetched++);

            var row = Assert.Single(await repos.OpenPullRequestsAsync(manager, 40, "Add the feature", "body", null, Ct));
            Assert.Equal([RepoProviderKind.GitHub], asked);
            Assert.Equal(1, fake.Lists);
            Assert.Equal([("team/alpha", "trunk", "Add the feature", "body")], fake.Opened);
            Assert.Equal((DeliverablePullRequest.Opened, "https://github.com/example/service/pull/12"), (row.State, row.Url));
            Assert.Equal(0, fetched); // the auto path fetches nothing

            f.Repos.SetPullRequestMode(manager.TeamId, "main", RepoPullRequests.Never);
            Assert.True(f.Repos.NoPullRequests(manager.TeamId, "Main"));
            f.Repos.SetPullRequestMode(manager.TeamId, "main", " AUTO ");
            Assert.False(f.Repos.NoPullRequests(manager.TeamId, "main"));
            Assert.Equal(DeliverablePullRequest.Opened, Assert.Single(await repos.OpenPullRequestsAsync(manager, 41, "t", "b", null, Ct)).State);
            Assert.Equal(2, asked.Count);
        }
    }

    [Fact]
    public async Task AMixedTeam_MainSetToNever_AnExtraOnAuto_GetsAPullRequestOnlyForTheExtra()
    {
        var (f, manager, picked) = await TeamWithFinishedBranch();
        using (f)
        {
            var site = RepoWithTeamBranch(Path.Combine(f.Db.Dir, "site-repo"), "https://github.com/example/site.git");
            await f.Repos.AddExtraAsync(manager.TeamId, "Alpha", "site", site, null, writable: true, Ct);
            f.Repos.SetPullRequestMode(manager.TeamId, "main", RepoPullRequests.Never);
            Assert.True(f.Repos.NoPullRequests("alpha", null));
            Assert.False(f.Repos.NoPullRequests("Alpha", "SITE"));
            Assert.False(f.Repos.NoPullRequests("nosuchteam", null));
            var fake = new FakePullRequests();
            var asked = new List<RepoProviderKind>();

            var rows = await Never(f, fake, asked).OpenPullRequestsAsync(manager, 40, "t", "b", null, Ct);

            Assert.Equal([(TeamRepos.MainRepoName, DeliverablePullRequest.Direct), ("site", DeliverablePullRequest.Opened)], rows.Select(r => (r.Repo, r.State)));
            Assert.Equal("only on team/alpha, trunk not updated", rows[0].Reason);
            Assert.Equal([RepoProviderKind.GitHub], asked);
            Assert.Equal(Path.GetFullPath(site), Path.GetFullPath(Assert.Single(fake.OpenedIn)));
            Assert.Equal([TeamRepos.MainRepoName, "site"], f.Repos.PullRequestsOf(40).Select(r => r.Repo));
            Assert.NotEqual(picked, site);
        }
    }

    [Fact]
    public async Task AMixedTeam_MainOnAuto_AWritableExtraSetToNever_AReadOnlyExtra_SkipsAndNamesOnlyTheWritableExtra()
    {
        var (f, manager, picked) = await TeamWithFinishedBranch();
        using (f)
        {
            var site = RepoWithTeamBranch(Path.Combine(f.Db.Dir, "site-repo"), "https://github.com/example/site.git");
            var docs = RepoWithTeamBranch(Path.Combine(f.Db.Dir, "docs-repo"), "https://github.com/example/docs.git");
            await f.Repos.AddExtraAsync(manager.TeamId, "Alpha", "site", site, null, writable: true, Ct);
            await f.Repos.AddExtraAsync(manager.TeamId, "Alpha", "docs", docs, null, writable: false, Ct);
            f.Repos.SetPullRequestMode(manager.TeamId, "site", RepoPullRequests.Never);
            var fake = new FakePullRequests();
            var asked = new List<RepoProviderKind>();

            var rows = await Never(f, fake, asked).OpenPullRequestsAsync(manager, 43, "t", "b", null, Ct);

            // Main gets its pull request as before; the writable extra is skipped and says where the work landed; the
            // read-only reference gets no row at all.
            Assert.Equal([(TeamRepos.MainRepoName, DeliverablePullRequest.Opened), ("site", DeliverablePullRequest.Direct)], rows.Select(r => (r.Repo, r.State)));
            Assert.Equal("only on team/alpha, trunk not updated", rows[1].Reason);
            Assert.Equal([RepoProviderKind.GitHub], asked);
            Assert.Equal(Path.GetFullPath(picked), Path.GetFullPath(Assert.Single(fake.OpenedIn)));

            // The words agents read name only the writable extra as never; the read-only one is in neither list.
            var (auto, never) = f.Repos.PullRequestModesOf(manager.TeamId);
            Assert.Equal(["the main repository"], auto);
            Assert.Equal(["site"], never);
            var answer = RepoPullRequests.DeclaredNext("(auto words)", auto, never);
            Assert.Contains("for the main repository (on auto)", answer);
            Assert.Contains("it opens none for site (set to Pull requests: never)", answer);
            Assert.DoesNotContain("docs", answer);
            Assert.DoesNotContain("docs", RepoPullRequests.ReminderNote(auto, never));
        }
    }

    [Fact]
    public void SetPullRequestMode_RefusesAnUnknownModeOrRepository_AndChangesNothing()
    {
        using var f = new TeamsFixture();
        var (manager, _, _) = f.Team();
        var mode = Assert.Throws<ArgumentException>(() => f.Repos.SetPullRequestMode(manager.TeamId, null, "sometimes"));
        Assert.Contains("use auto or never", mode.Message);
        Assert.Throws<ArgumentException>(() => f.Repos.SetPullRequestMode(manager.TeamId, null, ""));
        var repo = Assert.Throws<ArgumentException>(() => f.Repos.SetPullRequestMode(manager.TeamId, "nosuch", RepoPullRequests.Never));
        Assert.Equal("the team has no repository named nosuch", repo.Message);
        Assert.False(f.Repos.NoPullRequests(manager.TeamId, null));
        Assert.False(f.Repos.NoPullRequests(manager.TeamId, "nosuch"));
        // Setting it never touches the provider override, and clearing the override leaves it.
        f.Repos.SetPullRequestMode(manager.TeamId, null, RepoPullRequests.Never);
        f.Repos.SetHostSetting(manager.TeamId, null, RepoProviderKind.GitLab, null);
        f.Repos.SetHostSetting(manager.TeamId, null, null, null);
        Assert.Null(f.Repos.HostSettingOf(manager.TeamId, null));
        Assert.True(f.Repos.NoPullRequests(manager.TeamId, null));
    }

    [Theory]
    [InlineData("https://gitlab.com/g/p/-/merge_requests/5.", "https://gitlab.com/g/p/-/merge_requests/5")]
    [InlineData("pull request 9", "https://github.com/example/service/pull/9")]
    [InlineData("#7 Title", "https://github.com/example/service/pull/7")]
    [InlineData("created", "created")]
    public void TheAddressIsTheClisLink_OrMadeFromTheNumber(string answer, string expected) =>
        Assert.Equal(expected, TeamRepos.AddressOf(Origin, null, answer));
}
