using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Make main on a team shaped like one that has worked for a while in an added repository: the app made an empty main,
/// and the added writable repository has an origin (with its remote-tracking branches), member branches and the team
/// branch. The empty main is hidden, the tidy plan lists each branch once, a running member refuses the switch by name,
/// and Make main switches, keeps every branch and the origin, and removes the empty app-made main.
/// No git transport is used: every branch and remote-tracking ref is made in the repository itself.
/// </summary>
public class MakeMainWorkedTeamTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Refs(string repo) =>
        AgentGit.Host(repo, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads/", "refs/remotes/");

    private static void Branch(string repo, string branch, string file)
    {
        AgentGit.Host(repo, "checkout", "-q", "-b", branch);
        File.WriteAllText(Path.Combine(repo, file), file);
        AgentGit.Host(repo, "add", file);
        AgentGit.Host(repo, "-c", "user.name=a", "-c", "user.email=a@x", "commit", "-q", "-m", file);
        AgentGit.Host(repo, "checkout", "-q", "main");
    }

    [Fact]
    public async Task AnAppMadeEmptyMain_BesideAWorkedAddedRepositoryWithAnOrigin_IsHidden_AndMakeMainKeepsEveryBranch()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct);
        var appMade = f.Repos.DefaultRepoPath("Alpha");

        // The added repository: the person's site, pushed to a git host, worked on by the team.
        var site = Path.Combine(f.Db.Dir, "site");
        Directory.CreateDirectory(site);
        AgentGit.Host(site, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(site, "index.html"), "<h1>site</h1>");
        AgentGit.Host(site, "add", "index.html");
        AgentGit.Host(site, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        AgentGit.Host(site, "remote", "add", "origin", "https://git.example.com/pat/site.git");
        var team = TeamRepos.TeamBranchFor("Alpha");
        Branch(site, "members/alpha/ada", "ada.txt");
        Branch(site, "members/alpha/ben", "ben.txt");
        Branch(site, team, "team.txt");
        // As the last fetch left them: origin has main, Ada's branch and the team branch.
        foreach (var b in new[] { "main", "members/alpha/ada", team })
            AgentGit.Host(site, "update-ref", "refs/remotes/origin/" + b, AgentGit.Host(site, "rev-parse", "refs/heads/" + b).Trim());
        AgentGit.Host(site, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "site", site, null, writable: true, Ct);
        var before = Refs(site);

        Assert.True(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));

        // The tidy plan: one repository (site), each branch once, origin's copy on the same row as the local one.
        var plan = Assert.Single((await f.Repos.GitTidyPlanAsync(ada.TeamId, "Alpha", Ct)).Repos);
        Assert.Equal("site", plan.Repo);
        var names = plan.Branches.Select(b => b.Name).ToList();
        Assert.Equal(names.Distinct(StringComparer.Ordinal).Count(), names.Count);
        Assert.Equal(["members/alpha/ada", "members/alpha/ben", team], names.Order(StringComparer.Ordinal));
        Assert.Equal(["local", "origin"], plan.Branches.Single(b => b.Name == "members/alpha/ada").Where);

        // Refused while members run, naming them; nothing changed.
        var running = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "site",
            _ => Task.FromResult<IReadOnlyList<string>>(["Ada", "Ben"]), Ct));
        Assert.Equal("running", running.Code);
        Assert.Contains("Ada, Ben are running", running.Message);
        Assert.Contains("Nothing changed", running.Message);
        var solo = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "site",
            _ => Task.FromResult<IReadOnlyList<string>>(["Ada"]), Ct));
        Assert.Contains("Ada is running", solo.Message);
        Assert.Equal(appMade, f.Repos.RepoOf(ada.TeamId)!.Path);
        Assert.True(Directory.Exists(Path.Combine(appMade, ".git")));

        var preview = await f.Repos.MakeMainPreviewAsync(ada.TeamId, "Alpha", "site", Ct);
        Assert.Contains(preview, l => l.StartsWith($"site ({site}) becomes the main repository", StringComparison.Ordinal));
        Assert.Contains(preview, l => l.StartsWith($"The team branch {team} is the one in site", StringComparison.Ordinal));
        Assert.Contains(preview, l => l.Contains("it is removed", StringComparison.Ordinal));

        var done = await f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "site", _ => Task.FromResult<IReadOnlyList<string>>([]), Ct);
        Assert.True(done.OldRemoved);
        Assert.False(Directory.Exists(appMade));
        var now = f.Repos.RepoOf(ada.TeamId)!;
        Assert.Equal((site, "main", false), (now.Path, now.BaseBranch, now.Managed));
        Assert.Empty(f.Repos.ExtrasOf(ada.TeamId));
        // Every branch and origin's remote-tracking refs where they were; the origin kept.
        Assert.Equal(before, Refs(site));
        Assert.Equal("https://git.example.com/pat/site.git", AgentGit.Host(site, "remote", "get-url", "origin").Trim());

        var after = Assert.Single((await f.Repos.GitTidyPlanAsync(ada.TeamId, "Alpha", Ct)).Repos);
        Assert.Equal(("main", site), (after.Repo, after.Path));
        Assert.Equal(names, after.Branches.Select(b => b.Name).ToList());
    }
}
