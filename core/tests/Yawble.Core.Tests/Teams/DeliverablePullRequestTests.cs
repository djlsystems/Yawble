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
        public int Merges { get; private set; }

        public RepoProviderKind Kind => RepoProviderKind.GitHub;
        public string Cli => "gh";

        public Task<string> OpenAsync(string repoPath, string head, string baseBranch, string title, string body, CancellationToken ct)
        {
            if (Refuse is not null) throw Refuse;
            Opened.Add((head, baseBranch, title, body));
            return Task.FromResult("https://github.com/example/service/pull/12\n");
        }

        public Task<IReadOnlyDictionary<string, string>?> OpenListAsync(string repoPath, CancellationToken ct) => Task.FromResult(Open);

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
        var picked = Path.Combine(f.Db.Dir, "persons-repo");
        Directory.CreateDirectory(picked);
        AgentGit.Host(picked, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(picked, "README.md"), "# service\n");
        AgentGit.Host(picked, "add", "README.md");
        AgentGit.Host(picked, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        AgentGit.Host(picked, "remote", "add", "origin", Origin);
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
        await f.Repos.UseExistingRepoAsync(manager.TeamId, "Alpha", picked, Ct);
        return (f, manager, picked);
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
            Assert.Empty(fake.Opened);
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

            AgentGit.Host(picked, "remote", "remove", "origin");
            var noOrigin = Assert.Single(await With(f, new FakePullRequests()).OpenPullRequestsAsync(manager, 41, "t", "b", null, Ct));
            Assert.Equal(DeliverablePullRequest.None, noOrigin.State);
            Assert.Contains("no origin", noOrigin.Reason);
            // The newer outcome replaces the older one for the same repository.
            Assert.Contains("no origin", Assert.Single(f.Repos.PullRequestsOf(41)).Reason);
        }
    }

    [Theory]
    [InlineData("https://gitlab.com/g/p/-/merge_requests/5.", "https://gitlab.com/g/p/-/merge_requests/5")]
    [InlineData("pull request 9", "https://github.com/example/service/pull/9")]
    [InlineData("#7 Title", "https://github.com/example/service/pull/7")]
    [InlineData("created", "created")]
    public void TheAddressIsTheClisLink_OrMadeFromTheNumber(string answer, string expected) =>
        Assert.Equal(expected, TeamRepos.AddressOf(Origin, null, answer));
}
