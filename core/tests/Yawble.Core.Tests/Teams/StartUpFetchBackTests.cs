using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The start-up fetch-back does only the work that is needed: archived teams wait for their next run.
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
}
