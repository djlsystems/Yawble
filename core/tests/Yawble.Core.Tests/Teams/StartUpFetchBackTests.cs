using Yawble.Core.Bus;
using Yawble.Core.Logs;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The start-up fetch-back does only the work that is needed: archived teams wait for their next run, a clone with
/// nothing new costs no fetch, and teams are worked on side by side unless they share a host repository.
/// </summary>
public class StartUpFetchBackTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Commit(MemberCheckout checkout, string file, string message)
    {
        File.WriteAllText(Path.Combine(checkout.ClonePath, file), message);
        AgentGit.Ok(checkout, "add", file);
        AgentGit.Ok(checkout, "commit", "-q", "-m", message);
    }

    /// <summary>Every git the host runs from here on, as "subcommand ..." lines.</summary>
    private static List<string> GitCalls(TeamRepos repos)
    {
        var calls = new List<string>();
        repos.Git.OnRun = (_, args) => { lock (calls) calls.Add(string.Join(' ', args)); };
        return calls;
    }

    private static void AddRemote(MemberCheckout checkout) =>
        File.AppendAllText(Path.Combine(checkout.ClonePath, ".git", "config"), "[remote \"leak\"]\n\turl = https://example.invalid/x.git\n");

    // ---------------------------------------------------------------- archived teams

    [Fact]
    public async Task AnArchivedTeamsMembers_RunNoGitAtStartUp_AndAreCheckedAndFetchedBackWhenAsked()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        Commit(checkout, "half.txt", "half");
        AddRemote(checkout);
        var team = f.Repos.RepoOf(ada.TeamId)!.Path;
        using (var store = f.Db.OpenStore()) store.SetArchived(ada.TeamId, true);
        var calls = GitCalls(f.Repos);

        await f.Repos.FetchBackAllAsync([ada], Ct);

        Assert.Empty(calls);
        Assert.DoesNotContain("members/alpha/ada", AgentGit.Host(team, "branch", "--list"));
        Assert.Contains("[remote", File.ReadAllText(Path.Combine(checkout.ClonePath, ".git", "config")));

        // Before the member's next run: the check and the fetch-back it did not get.
        await f.Repos.FetchBackHeldAsync(ada, Ct);
        Assert.Equal("half", AgentGit.Host(team, "show", "members/alpha/ada:half.txt"));
        Assert.DoesNotContain("[remote", File.ReadAllText(Path.Combine(checkout.ClonePath, ".git", "config")));

        // Once only.
        lock (calls) calls.Clear();
        await f.Repos.FetchBackHeldAsync(ada, Ct);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task AMemberThatWasNotLeftOut_IsNotFetchedBackBeforeItsRun()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        await f.Repos.PrepareAsync(ada, Ct);
        await f.Repos.FetchBackAllAsync([ada], Ct);
        var calls = GitCalls(f.Repos);

        await f.Repos.FetchBackHeldAsync(ada, Ct);

        Assert.Empty(calls);
    }

    /// <summary>Stands in for the launcher: notes what the team repository and the clone hold when the run starts.</summary>
    private sealed class NotingRunner(Func<string> teamRepo) : IAgentRunner
    {
        public string? BranchesAtStart, CloneConfigAtStart;

        public async Task<RunResult> RunAsync(RunContext run, CancellationToken ct)
        {
            BranchesAtStart = AgentGit.Host(teamRepo(), "branch", "--list");
            CloneConfigAtStart = File.ReadAllText(Path.Combine(run.Checkout!.ClonePath, ".git", "config"));
            if (run.Member.Role == MemberRole.Member) await run.HandbackAsync("done", ct);
            return RunResult.Ok;
        }
    }

    [Fact]
    public async Task AfterUnarchiving_TheMembersFirstRunStartsOnACheckedAndFetchedBackClone()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        Commit(checkout, "half.txt", "half");
        AddRemote(checkout);
        var team = f.Repos.RepoOf(ada.TeamId)!.Path;
        using (var store = f.Db.OpenStore()) store.SetArchived(ada.TeamId, true);
        var runner = new NotingRunner(() => team);

        await using var engine = await BusHost.StartAsync(f.Db.ConnectionString, _ => null, log: null, launcher: runner, runner: null,
            maxConcurrentAgents: () => 4, appDataRoot: f.AppRoot);
        Assert.DoesNotContain("members/alpha/ada", AgentGit.Host(team, "branch", "--list"));

        await engine.UnarchiveTeamAsync("Alpha", Ct);
        await engine.ResumeTeamAsync("Alpha", Ct);
        await engine.PersonTellAsync("Alpha", "Ada", "carry on", ct: Ct);
        await Bus.Wait.UntilAsync(() => Task.FromResult(runner.BranchesAtStart is not null), "Ada's run started");

        Assert.Contains("members/alpha/ada", runner.BranchesAtStart);
        Assert.DoesNotContain("[remote", runner.CloneConfigAtStart);
        await Bus.Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiescent");
    }

    // ---------------------------------------------------------------- nothing new in a clone

    [Fact]
    public async Task ACloneWithNothingNew_IsCheckedButNotFetched_AndOneWithNewWorkIs()
    {
        SandboxGit.RequireLocalTransport();
        var seen = new List<DiagEntry>();
        using var capture = Diag.Capture(e => { lock (seen) seen.Add(e); });
        using var f = new TeamsFixture();
        var (_, ada, ben) = f.Team();
        var adaCheckout = await f.Repos.PrepareAsync(ada, Ct);
        var benCheckout = await f.Repos.PrepareAsync(ben, Ct);
        Commit(adaCheckout, "a.txt", "a");
        Commit(benCheckout, "b.txt", "b");
        await f.Repos.FetchBackAllAsync([ada, ben], Ct);
        var team = f.Repos.RepoOf(ada.TeamId)!.Path;

        // The next start: nothing changed. The git check still runs (it removes the remote); no branch is read or fetched.
        AddRemote(adaCheckout);
        var calls = GitCalls(f.Repos);
        lock (seen) seen.Clear();
        await f.Repos.FetchBackAllAsync([ada, ben], Ct);

        lock (calls) Assert.DoesNotContain(calls, c => c.StartsWith("ls-remote", StringComparison.Ordinal) || c.StartsWith("fetch", StringComparison.Ordinal));
        Assert.DoesNotContain("[remote", File.ReadAllText(Path.Combine(adaCheckout.ClonePath, ".git", "config")));
        List<DiagEntry> summaries;
        lock (seen) summaries = [.. seen.Where(e => e.Text.StartsWith("start-up fetch-back", StringComparison.Ordinal))];
        var summary = Assert.Single(summaries);
        Assert.Equal("start-up fetch-back: fetched 0 clones, 0 behind, 2 unchanged", summary.Text);
        Assert.Equal(("0", "0", "2"), (summary.Field("fetched"), summary.Field("behind"), summary.Field("unchanged")));

        // Ada commits (a run the core did not see end): hers is fetched, Ben's is still left alone.
        Commit(adaCheckout, "a2.txt", "a2");
        lock (seen) seen.Clear();
        await f.Repos.FetchBackAllAsync([ada, ben], Ct);

        Assert.Equal("a2", AgentGit.Host(team, "show", "members/alpha/ada:a2.txt"));
        lock (seen) Assert.Equal("start-up fetch-back: fetched 1 clone, 0 behind, 1 unchanged",
            Assert.Single(seen, e => e.Text.StartsWith("start-up fetch-back", StringComparison.Ordinal)).Text);
    }

    [Fact]
    public async Task ARunsOwnFetchBack_AlwaysAsksGit()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        Commit(checkout, "a.txt", "a");
        Assert.True((await f.Repos.FetchBackAsync(ada, Ct)).Fetched);
        var calls = GitCalls(f.Repos);

        // Git is asked for the clone's tip; that commit is the one already fetched, so nothing more is done.
        Assert.Equal(FetchResult.Nothing, await f.Repos.FetchBackAsync(ada, Ct));

        lock (calls) Assert.Contains(calls, c => c.StartsWith("ls-remote", StringComparison.Ordinal));
        lock (calls) Assert.DoesNotContain(calls, c => c.StartsWith("fetch ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkThatWasFetchedButNotBroughtOntoItsBranch_IsTriedAgainAtTheNextStart()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        Commit(checkout, "a.txt", "a");
        Assert.True((await f.Repos.FetchBackAsync(ada, Ct)).Fetched);
        var landed = f.Repos.Row(ada.Id)!.FetchedSha;
        // A commit the app refuses to bring in: it stays at the staging ref, and the branch does not move.
        File.WriteAllText(Path.Combine(checkout.ClonePath, "b.txt"), "b");
        AgentGit.Ok(checkout, "add", "b.txt");
        AgentGit.Ok(checkout, "commit", "-q", "-m", "b\n\nCo-Authored-By: Claude <noreply@anthropic.com>");
        var refused = await f.Repos.FetchBackAsync(ada, Ct);
        Assert.NotNull(refused.Error);

        // The commit that is recorded as fetched is the one on the branch, not the refused one.
        Assert.Equal(landed, f.Repos.Row(ada.Id)!.FetchedSha);
        Assert.NotEqual(landed, TeamRepos.CloneBranchTip(checkout.ClonePath, checkout.Branch));

        var calls = GitCalls(f.Repos);
        await f.Repos.FetchBackAllAsync([ada], Ct);
        lock (calls) Assert.Contains(calls, c => c.StartsWith("ls-remote", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACloneWithALeftOverError_IsFetchedAgainAtStartUp_EvenAtTheSameCommit()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        Commit(checkout, "a.txt", "a");
        Assert.True((await f.Repos.FetchBackAsync(ada, Ct)).Fetched);
        // A later fetch-back fails (the .git is out of place for a while) and leaves its error on the clone's row.
        var gitDir = Path.Combine(checkout.ClonePath, ".git");
        Directory.Move(gitDir, gitDir + ".aside");
        Assert.NotNull((await f.Repos.FetchBackAsync(ada, Ct)).Error);
        Directory.Move(gitDir + ".aside", gitDir);
        Assert.NotNull(f.Repos.Row(ada.Id)!.LastError);

        var calls = GitCalls(f.Repos);
        await f.Repos.FetchBackAllAsync([ada], Ct);

        lock (calls) Assert.Contains(calls, c => c.StartsWith("ls-remote", StringComparison.Ordinal));
        Assert.Null(f.Repos.Row(ada.Id)!.LastError);
    }

    [Fact]
    public async Task TheClonesBranchTip_IsReadFromItsRefFiles_LooseOrPacked_AndNeverGuessed()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        Commit(checkout, "a.txt", "a");
        var head = AgentGit.Ok(checkout, "rev-parse", "HEAD");

        Assert.Equal(head, TeamRepos.CloneBranchTip(checkout.ClonePath, checkout.Branch));

        AgentGit.Ok(checkout, "pack-refs", "--all");
        Assert.False(File.Exists(Path.Combine(checkout.ClonePath, ".git", "refs", "heads", "members", "alpha", "ada")));
        Assert.Equal(head, TeamRepos.CloneBranchTip(checkout.ClonePath, checkout.Branch));

        // A loose ref wins over the packed one, as in git.
        Commit(checkout, "a2.txt", "a2");
        var next = AgentGit.Ok(checkout, "rev-parse", "HEAD");
        Assert.NotEqual(head, next);
        Assert.Equal(next, TeamRepos.CloneBranchTip(checkout.ClonePath, checkout.Branch));

        // Not a plain commit id (a symbolic ref): unknown, so the caller asks git.
        var loose = Path.Combine(checkout.ClonePath, ".git", "refs", "heads", "members", "alpha", "ada");
        File.WriteAllText(loose, "ref: refs/heads/other\n");
        Assert.Null(TeamRepos.CloneBranchTip(checkout.ClonePath, checkout.Branch));
        File.WriteAllText(loose, next + "\n");

        // No such branch, an unsafe name, a .git the host must not read: unknown.
        Assert.Null(TeamRepos.CloneBranchTip(checkout.ClonePath, "members/alpha/nobody"));
        Assert.Null(TeamRepos.CloneBranchTip(checkout.ClonePath, "members/../../config"));
        File.WriteAllText(Path.Combine(checkout.ClonePath, ".git", "objects", "info", "alternates"), "/elsewhere\n");
        Assert.Null(TeamRepos.CloneBranchTip(checkout.ClonePath, checkout.Branch));
    }

    // ---------------------------------------------------------------- teams side by side

    [Fact]
    public async Task TwoTeams_AreWorkedOnAtTheSameTime()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, alphaAda, _) = f.Team();
        var (_, betaAda, _) = f.Team("Beta");
        Commit(await f.Repos.PrepareAsync(alphaAda, Ct), "a.txt", "a");
        Commit(await f.Repos.PrepareAsync(betaAda, Ct), "b.txt", "b");

        // Each team's first git waits until the other team's has begun: that happens only when both are under way at once.
        using var alphaBegan = new ManualResetEventSlim();
        using var betaBegan = new ManualResetEventSlim();
        var met = 0;
        var alphaFolder = f.Repos.TeamRoot("Alpha").Replace('\\', '/');
        var betaFolder = f.Repos.TeamRoot("Beta").Replace('\\', '/');
        f.Repos.Git.OnRun = (cwd, args) =>
        {
            var text = (cwd + " " + string.Join(' ', args)).Replace('\\', '/');
            var (mine, other) = text.Contains(alphaFolder, StringComparison.OrdinalIgnoreCase) ? (alphaBegan, betaBegan)
                : text.Contains(betaFolder, StringComparison.OrdinalIgnoreCase) ? (betaBegan, alphaBegan) : (null, null);
            if (mine is null || mine.IsSet) return;
            mine.Set();
            if (other!.Wait(TimeSpan.FromSeconds(20))) Interlocked.Increment(ref met);
        };

        await f.Repos.FetchBackAllAsync([alphaAda, betaAda], Ct);

        Assert.Equal(2, met);
        Assert.Equal("a", AgentGit.Host(f.Repos.RepoOf(alphaAda.TeamId)!.Path, "show", "members/alpha/ada:a.txt"));
        Assert.Equal("b", AgentGit.Host(f.Repos.RepoOf(betaAda.TeamId)!.Path, "show", "members/beta/ada:b.txt"));
    }

    [Fact]
    public async Task TeamsThatShareAHostRepository_AreOneGroup_AndMembersKeepTheirOrder()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, alphaAda, alphaBen) = f.Team();
        var (_, betaAda, _) = f.Team("Beta");
        var (_, gammaAda, _) = f.Team("Gamma");
        var (picked, _) = TeamReposTests.PersonsRepoWithOrigin(f);
        using (var store = f.Db.OpenStore())
        {
            store.SetTeamRepo(alphaAda.TeamId, picked);
            store.SetTeamRepo(betaAda.TeamId, picked);
        }
        foreach (var m in new[] { alphaAda, betaAda, gammaAda }) await f.Repos.PrepareAsync(m, Ct);
        Assert.Equal(f.Repos.RepoOf(alphaAda.TeamId)!.Path, f.Repos.RepoOf(betaAda.TeamId)!.Path);

        var groups = f.Repos.StartUpGroups([alphaAda, gammaAda, betaAda, alphaBen]);

        Assert.Equal(2, groups.Count);
        Assert.Contains(groups, g => g.SequenceEqual([alphaAda, betaAda, alphaBen]));
        Assert.Contains(groups, g => g.SequenceEqual([gammaAda]));
    }
}
