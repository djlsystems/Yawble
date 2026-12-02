using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Make main: an added writable repository becomes the team's main one, every branch kept where it is; refused while a
/// member runs or while a member's clone has work the repository lacks. The unused app-made main is hidden from the Git
/// dialog, left out of the tidy plan, and removed (not kept as an added repository) when another one becomes main.
/// Only the test with member clones needs git's local transport; the others make their branches in the repositories.
/// </summary>
public class MakeMainTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Func<CancellationToken, Task<IReadOnlyList<string>>> Nobody => _ => Task.FromResult<IReadOnlyList<string>>([]);

    private static string Git(string cwd, string home, params string[] args)
    {
        var r = AgentGit.Run(cwd, home, args);
        Assert.True(r.ExitCode == 0, $"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout;
    }

    /// <summary>A person's repository with no origin, on branch trunk, one commit with <paramref name="file"/>.</summary>
    private static string PlainRepo(TeamsFixture f, string name, string file)
    {
        var dir = Path.Combine(f.Db.Dir, name);
        Directory.CreateDirectory(dir);
        AgentGit.Host(dir, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(dir, file), name);
        AgentGit.Host(dir, "add", file);
        AgentGit.Host(dir, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial " + name);
        return dir;
    }

    /// <summary>A branch with one commit of its own, made in the repository itself (as work fetched back leaves it).</summary>
    private static void Branch(string repo, string branch, string file)
    {
        AgentGit.Host(repo, "checkout", "-q", "-b", branch);
        File.WriteAllText(Path.Combine(repo, file), file);
        AgentGit.Host(repo, "add", file);
        AgentGit.Host(repo, "-c", "user.name=a", "-c", "user.email=a@x", "commit", "-q", "-m", file);
        AgentGit.Host(repo, "checkout", "-q", "trunk");
    }

    private static void Commit(string clone, string home, string file)
    {
        File.WriteAllText(Path.Combine(clone, file), file);
        Git(clone, home, "add", file);
        Git(clone, home, "-c", "user.name=a", "-c", "user.email=a@x", "commit", "-q", "-m", file);
    }

    private static string Refs(string repo) => AgentGit.Host(repo, "for-each-ref", "--format=%(refname) %(objectname)", "refs/heads/");

    [Fact]
    public async Task MakeMain_SwitchesTheMain_KeepsEveryBranch_AndCarriesItsSettings()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var main = PlainRepo(f, "service", "service.txt");
        var cloud = PlainRepo(f, "cloud", "cloud.txt");
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", main, Ct);
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        f.Repos.SetPullRequestMode(ada.TeamId, "cloud", "never");
        f.Repos.SetHostSetting(ada.TeamId, null, RepoProviderKind.None, "{base}/service/{commit}");
        foreach (var repo in new[] { main, cloud })
        {
            Branch(repo, "members/alpha/ada", "ada-" + Path.GetFileName(repo) + ".txt");
            Branch(repo, TeamRepos.TeamBranchFor("Alpha"), "team-" + Path.GetFileName(repo) + ".txt");
        }
        var (mainRefs, cloudRefs) = (Refs(main), Refs(cloud));

        var preview = await f.Repos.MakeMainPreviewAsync(ada.TeamId, "Alpha", "cloud", Ct);
        Assert.Contains(preview, l => l.StartsWith($"cloud ({cloud}) becomes the main repository", StringComparison.Ordinal) && l.Contains("base branch trunk", StringComparison.Ordinal));
        Assert.Contains(preview, l => l.StartsWith("The team branch team/alpha is the one in cloud", StringComparison.Ordinal));
        Assert.Contains(preview, l => l.Contains("pull request setting (never)", StringComparison.Ordinal));
        Assert.Contains(preview, l => l.Contains("stays as an added writable repository named service", StringComparison.Ordinal));
        Assert.Equal(main, f.Repos.RepoOf(ada.TeamId)!.Path); // a preview changes nothing

        var done = await f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "cloud", Nobody, Ct);
        Assert.Equal("service", done.OldName);
        Assert.False(done.OldRemoved);
        var now = f.Repos.RepoOf(ada.TeamId)!;
        Assert.Equal((cloud, "trunk", false), (now.Path, now.BaseBranch, now.Managed));
        var old = Assert.Single(f.Repos.ExtrasOf(ada.TeamId));
        Assert.Equal(("service", main, true, "trunk"), (old.Name, old.Path, old.Writable, old.BaseBranch));
        // Every branch where it was; each repository's settings moved with it.
        Assert.Equal(mainRefs, Refs(main));
        Assert.Equal(cloudRefs, Refs(cloud));
        Assert.True(f.Repos.NoPullRequests(ada.TeamId, "main"));
        Assert.False(f.Repos.NoPullRequests(ada.TeamId, "service"));
        Assert.Equal("{base}/service/{commit}", f.Repos.HostSettingOf(ada.TeamId, "service")?.LinkPattern);
        Assert.Null(f.Repos.HostSettingOf(ada.TeamId, "main"));
        // Runs, the team prompt and the Concierge read the main repository from here: it is cloud now.
        Assert.Equal(cloud, f.Repos.CheckoutOf(ada, now).TeamRepoPath);
        Assert.Equal(cloud, f.Repos.HostRepoPath(ada.TeamId, "main", out _));
    }

    [Fact]
    public async Task MakeMain_IsRefusedWhileAMemberRuns_AndForAnythingButAWritableAddedRepository()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var main = PlainRepo(f, "service", "service.txt");
        var cloud = PlainRepo(f, "cloud", "cloud.txt");
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", main, Ct);
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "docs", PlainRepo(f, "docs", "docs.txt"), null, writable: false, Ct);

        var running = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "cloud",
            _ => Task.FromResult<IReadOnlyList<string>>(["Ada", "Ben"]), Ct));
        Assert.Equal("running", running.Code);
        Assert.Contains("Ada, Ben are running", running.Message);
        Assert.Equal(main, f.Repos.RepoOf(ada.TeamId)!.Path);
        Assert.Equal(["cloud", "docs"], f.Repos.ExtrasOf(ada.TeamId).Select(e => e.Name).Order());

        await Assert.ThrowsAsync<ArgumentException>(() => f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "docs", Nobody, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Repos.MakeMainPreviewAsync(ada.TeamId, "Alpha", "nope", Ct));

        // A clone of cloud with a commit cloud does not have (or, where git's local transport cannot run, a clone that
        // cannot be read): refused, naming Ada; the clone stays as it is.
        var clone = f.Repos.ExtraClonePath("Alpha", "Ada", "cloud");
        Directory.CreateDirectory(clone);
        AgentGit.Host(clone, "init", "-q", "-b", "members/alpha/ada");
        AgentGit.Host(clone, "-c", "user.name=a", "-c", "user.email=a@x", "commit", "-q", "--allow-empty", "-m", "Ada's own");
        var unmerged = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "cloud", Nobody, Ct));
        Assert.Equal("unmerged", unmerged.Code);
        Assert.Contains(SandboxGit.LocalTransportWorks ? "Ada's clone of cloud has commits on members/alpha/ada" : "Ada's clone of cloud cannot be read", unmerged.Message);
        Assert.True(Directory.Exists(Path.Combine(clone, ".git")));
        Assert.Equal(main, f.Repos.RepoOf(ada.TeamId)!.Path);
    }

    [Fact]
    public async Task MakeMain_IsRefusedWhileACloneHasWorkTheRepositoryLacks_AndClonesAreMadeAgainFromTheNewMain()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var main = PlainRepo(f, "service", "service.txt");
        var cloud = PlainRepo(f, "cloud", "cloud.txt");
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", main, Ct);
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        var checkout = await f.Repos.PrepareAsync(ada, Ct);
        Commit(checkout.ClonePath, checkout.Workspace, "a-main.txt");
        Assert.Null((await f.Repos.FetchBackAsync(ada, Ct)).Error);

        // Ada committed in her clone of cloud and the commit has not come back yet.
        var cloudClone = checkout.Extras.Single().Path;
        Commit(cloudClone, checkout.Workspace, "a-cloud.txt");
        var unmerged = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "cloud", Nobody, Ct));
        Assert.Equal("unmerged", unmerged.Code);
        Assert.Contains("Ada's clone of cloud has commits on members/alpha/ada", unmerged.Message);
        Assert.Equal(main, f.Repos.RepoOf(ada.TeamId)!.Path);
        Assert.True(File.Exists(Path.Combine(cloudClone, "a-cloud.txt")));

        // Once it is back, the switch goes through; the clones are made again from the new main at the next run.
        Assert.Null((await f.Repos.FetchBackAsync(ada, Ct)).Error);
        var done = await f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "cloud", Nobody, Ct);
        Assert.Empty(done.Left);
        Assert.False(Directory.Exists(checkout.ClonePath));
        Assert.False(Directory.Exists(cloudClone));
        var next = await f.Repos.PrepareAsync(ada, Ct);
        Assert.Equal(cloud, next.TeamRepoPath);
        Assert.True(File.Exists(Path.Combine(next.ClonePath, "a-cloud.txt")));
        Assert.False(File.Exists(Path.Combine(next.ClonePath, "service.txt")));
        var extra = Assert.Single(next.Extras);
        Assert.Equal("service", extra.Name);
        Assert.True(File.Exists(Path.Combine(extra.Path, "a-main.txt")));
    }

    [Fact]
    public async Task TheUnusedAppMadeMain_IsHidden_LeftOutOfTheTidyPlan_AndRemovedByMakeMain()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct); // the app makes the team's repository
        var appMade = f.Repos.DefaultRepoPath("Alpha");
        Assert.Equal(appMade, f.Repos.RepoOf(ada.TeamId)!.Path);
        Assert.False(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct)); // no added repository yet
        var reference = PlainRepo(f, "docs", "docs.txt");
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "docs", reference, null, writable: false, Ct);
        Assert.False(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct)); // a reference is not where the team works

        var cloud = PlainRepo(f, "cloud", "cloud.txt");
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        Assert.True(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));

        // The team works in cloud: each branch is in the tidy plan once, under cloud only.
        Branch(cloud, "members/alpha/ada", "ada.txt");
        Branch(cloud, "members/alpha/ben", "ben.txt");
        var plan = await f.Repos.GitTidyPlanAsync(ada.TeamId, "Alpha", Ct);
        var repo = Assert.Single(plan.Repos);
        Assert.Equal("cloud", repo.Repo);
        var names = repo.Branches.Select(b => b.Name).ToList();
        Assert.Equal(names.Distinct().Count(), names.Count);
        Assert.Contains("members/alpha/ada", names);
        Assert.Contains("members/alpha/ben", names);

        var preview = await f.Repos.MakeMainPreviewAsync(ada.TeamId, "Alpha", "cloud", Ct);
        Assert.Contains(preview, l => l.Contains("is the empty one the app made, with no work of its own: it is removed", StringComparison.Ordinal));
        var done = await f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "cloud", Nobody, Ct);
        Assert.True(done.OldRemoved);
        Assert.Null(done.OldName);
        Assert.False(Directory.Exists(appMade));
        Assert.Equal("docs", Assert.Single(f.Repos.ExtrasOf(ada.TeamId)).Name);
        Assert.Equal(cloud, f.Repos.RepoOf(ada.TeamId)!.Path);
        Assert.False(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));
        var after = Assert.Single((await f.Repos.GitTidyPlanAsync(ada.TeamId, "Alpha", Ct)).Repos);
        Assert.Equal(("main", cloud), (after.Repo, after.Path));
    }

    [Fact]
    public async Task AnAppMadeMainWithWorkOfItsOwn_IsShown_AndKeptAsAnAddedRepository()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        await f.Repos.EnsureTeamRepoAsync(ada.TeamId, "Alpha", Ct);
        var appMade = f.Repos.DefaultRepoPath("Alpha");
        var cloud = PlainRepo(f, "cloud", "cloud.txt");
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        Assert.True(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));

        // A team branch alone makes it used; so does a file left in its folder, and a second commit.
        AgentGit.Host(appMade, "branch", TeamRepos.TeamBranchFor("Alpha"));
        Assert.False(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));
        AgentGit.Host(appMade, "branch", "-D", TeamRepos.TeamBranchFor("Alpha"));
        Assert.True(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));
        File.WriteAllText(Path.Combine(appMade, "notes.txt"), "mine");
        Assert.False(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));
        File.Delete(Path.Combine(appMade, "notes.txt"));
        AgentGit.Host(appMade, "-c", "user.name=p", "-c", "user.email=p@x", "commit", "-q", "--allow-empty", "-m", "notes");
        Assert.False(await f.Repos.MainIsUnusedAppMadeAsync(ada.TeamId, "Alpha", Ct));
        Assert.Equal(["main", "cloud"], (await f.Repos.GitTidyPlanAsync(ada.TeamId, "Alpha", Ct)).Repos.Select(r => r.Repo));

        var preview = await f.Repos.MakeMainPreviewAsync(ada.TeamId, "Alpha", "cloud", Ct);
        Assert.Contains(preview, l => l.Contains("stays as an added writable repository named alpha", StringComparison.Ordinal));
        var done = await f.Repos.MakeMainAsync(ada.TeamId, "Alpha", "cloud", Nobody, Ct);
        Assert.False(done.OldRemoved);
        Assert.Equal("alpha", done.OldName);
        Assert.True(Directory.Exists(Path.Combine(appMade, ".git")));
        var kept = Assert.Single(f.Repos.ExtrasOf(ada.TeamId));
        Assert.Equal(("alpha", appMade, true), (kept.Name, kept.Path, kept.Writable));
    }
}
