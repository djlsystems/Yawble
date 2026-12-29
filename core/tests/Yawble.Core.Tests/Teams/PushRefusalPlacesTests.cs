using Yawble.Core.Concierge;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A refused push says why in the three places that push for the person (the Concierge's push, landing the team branch on the
/// base, Realign): the reason of <see cref="PushRefusal.WhyOf"/>, never git's raw text, a found value or GitHub's unblock link,
/// and "fetch and try again" only when origin really moved. Git's answer is a stand-in, so no remote and no transport is needed,
/// except for Realign, which reads the member's clone through git's local transport (it skips inside an agent's sandbox).
/// </summary>
public class PushRefusalPlacesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Branch = "work";

    /// <summary>A value shaped like a GitHub token, made here so that no commit holds one.</summary>
    private static string Token() => string.Concat("gh", "p_", new string('a', 18), new string('7', 18));

    private static string Porcelain(string status, params string[] remote) => string.Join('\n',
        [.. remote.Select(l => "remote: " + l), "error: failed to push some refs to 'https://github.com/example/service.git'",
            "To https://github.com/example/service.git", $"!\trefs/heads/{Branch}:refs/heads/{Branch}\t{status}", "Done"]);

    private static string PushProtection() =>
        PushRefusalTests.Secrets(("8a3f1c2b4d5e6f708192a3b4c5d6e7f801234567", "src/config.txt:1"))
            .Replace("locations:", "locations: " + Token(), StringComparison.Ordinal);

    private static string RepositoryRule() => Porcelain("[remote rejected] (push declined due to repository rule violations)",
        $"error: GH013: Repository rule violations found for refs/heads/{Branch}.",
        "Review all repository rules at https://github.com/example/service/rules?ref=refs%2Fheads%2Fx", "", "- Changes must be made through a pull request.", "");

    private static string NotFastForward() => Porcelain("[rejected] (non-fast-forward)");

    private static string StaleInfo() => Porcelain("[rejected] (stale info)");

    private static string Unreachable() => "fatal: unable to access 'https://user:" + Token() + "@example.invalid/x.git/': Could not resolve host";

    private static void AssertNothingRaw(string said)
    {
        Assert.DoesNotContain(Token(), said);
        Assert.DoesNotContain("unblock-secret", said);
        Assert.DoesNotContain("http", said);
        Assert.DoesNotContain("git said", said);
        Assert.DoesNotContain("error: failed to push", said);
        Assert.DoesNotContain("\n", said);
    }

    private static void AssertReason(string said, string output)
    {
        AssertNothingRaw(said);
        if (output == NotFastForward()) return;
        if (output == PushProtection())
        {
            Assert.Contains("GitHub refused it because a commit holds something shaped like a secret: commit 8a3f1c2b4d at src/config.txt:1", said);
            Assert.DoesNotContain("Fetch and try again", said);
            Assert.DoesNotContain("moved", said);
        }
        else
        {
            Assert.Contains("a rule of the repository refused it: Changes must be made through a pull request", said);
            Assert.DoesNotContain("Fetch", said);
            Assert.DoesNotContain("moved", said);
        }
    }

    private static PersonGitPush Pusher(string output, int exit = 1) => new() { Seam = (_, _) => Task.FromResult(new GitResult(exit, "", output)) };

    private static string Commit(string repo, string file)
    {
        File.WriteAllText(Path.Combine(repo, file), file);
        AgentGit.Host(repo, "add", file);
        AgentGit.Host(repo, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", file);
        return AgentGit.Host(repo, "rev-parse", "HEAD");
    }

    public static TheoryData<string> Refusals => new() { "protection", "rule", "nonff" };

    private static string OutputOf(string kind) => kind switch { "protection" => PushProtection(), "rule" => RepositoryRule(), _ => NotFastForward() };

    // ------------------------------------------------------------------ the Concierge's push

    private static (string Repo, ActionRepo Action) ConciergeRepo(TeamsFixture f)
    {
        var repo = Path.Combine(f.Db.Dir, "concierge-repo");
        Directory.CreateDirectory(repo);
        AgentGit.Host(repo, "init", "-q", "-b", "trunk");
        Commit(repo, "README.md");
        AgentGit.Host(repo, "switch", "-q", "-c", Branch);
        Commit(repo, "work.txt");
        AgentGit.Host(repo, "remote", "add", "origin", Path.Combine(f.Db.Dir, "origin.git"));
        return (repo, new ActionRepo("main", repo, "trunk", []));
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task TheConciergesPush_GivesTheReasonOfTheRefusal(string kind)
    {
        using var f = new TeamsFixture();
        var (_, action) = ConciergeRepo(f);
        var output = OutputOf(kind);

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => new ConciergeGit(f.Repos.Git, Pusher(output)).PushBranchAsync(action, Branch, Ct));

        AssertReason(refused.Message, output);
        if (kind == "nonff") Assert.Equal($"origin has commits on {Branch} that this copy lacks, so the push is not a fast-forward (the app never forces). Nothing changed. Fetch and try again.", refused.Message);
        else Assert.StartsWith($"origin refused {Branch}: ", refused.Message);
    }

    [Fact]
    public async Task TheConciergesPush_ThatFailedWithoutARefusal_IsNotCalledOne_AndItsTextIsOneMaskedLine()
    {
        using var f = new TeamsFixture();
        var (_, action) = ConciergeRepo(f);

        var failed = await Assert.ThrowsAsync<ArgumentException>(() => new ConciergeGit(f.Repos.Git, Pusher(Unreachable() + "\nmore")).PushBranchAsync(action, Branch, Ct));

        Assert.StartsWith($"could not push {Branch}; nothing changed: fatal: unable to access", failed.Message);
        Assert.DoesNotContain("refused", failed.Message);
        Assert.DoesNotContain(Token(), failed.Message);
        Assert.DoesNotContain("\n", failed.Message);
    }

    // ------------------------------------------------------------------ landing the team branch on the base

    private static async Task<long> LandingRigAsync(TeamsFixture f)
    {
        var (_, ada, _) = f.Team();
        var repo = Path.Combine(f.Db.Dir, "person-repo");
        Directory.CreateDirectory(repo);
        AgentGit.Host(repo, "init", "-q", "-b", "trunk");
        AgentGit.Host(repo, "config", "core.autocrlf", "false");
        var root = Commit(repo, "README.md");
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", repo, Ct);
        AgentGit.Host(repo, "switch", "-q", "-c", "team/alpha");
        Commit(repo, "team.txt");
        AgentGit.Host(repo, "switch", "-q", "trunk");
        var bare = Path.Combine(f.Db.Dir, "origin.git");
        AgentGit.Host(f.Db.Dir, "init", "-q", "--bare", bare);
        AgentGit.Host(repo, "remote", "add", "origin", bare);
        AgentGit.Host(repo, "update-ref", "refs/remotes/origin/trunk", root);
        return ada.TeamId;
    }

    /// <summary>Git answers the fetch and refuses the push with <paramref name="output"/>.</summary>
    private static Func<IReadOnlyList<string>, CancellationToken, Task<GitResult>> FetchesThenPushes(string output, int exit = 1) =>
        (args, _) => Task.FromResult(args[0] == "push" ? new GitResult(exit, "", output) : new GitResult(0, "", ""));

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task LandingOnTheBase_GivesTheReasonOfTheRefusal(string kind)
    {
        using var f = new TeamsFixture();
        var team = await LandingRigAsync(f);
        var output = OutputOf(kind);
        f.Repos.Pusher.Seam = FetchesThenPushes(output);

        var landed = await f.Repos.GitMergeTeamToBaseAsync(team, "Alpha", Ct);

        Assert.Equal("push-rejected", landed.Outcome);
        Assert.False(landed.Changed);
        AssertReason(landed.Message, output);
        if (kind == "nonff") Assert.Equal("origin's trunk has moved on since it was fetched, so the push of the new trunk was refused; nothing changed. Fetch and try again.", landed.Message);
        else Assert.StartsWith("origin refused the new trunk: ", landed.Message);
    }

    [Fact]
    public async Task LandingOnTheBase_WhenThePushFailedWithoutARefusal_IsNotCalledOne()
    {
        using var f = new TeamsFixture();
        var team = await LandingRigAsync(f);
        f.Repos.Pusher.Seam = FetchesThenPushes(Unreachable() + "\nmore", 128);

        var landed = await f.Repos.GitMergeTeamToBaseAsync(team, "Alpha", Ct);

        Assert.Equal("push-failed", landed.Outcome);
        Assert.StartsWith("Could not push trunk to origin; nothing changed: fatal: unable to access", landed.Message);
        Assert.DoesNotContain("refused", landed.Message);
        Assert.DoesNotContain(Token(), landed.Message);
        Assert.DoesNotContain("\n", landed.Message);
    }

    // ------------------------------------------------------------------ Realign

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Realign_GivesTheReasonOfTheRefusal(string kind)
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f);
        var output = OutputOf(kind);
        f.Repos.Pusher.Seam = (_, _) => Task.FromResult(new GitResult(1, "", output));

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRealignAsync(r.Ada.TeamId, "Alpha", null, "Ada", BranchRestartActionTests.Idle, ct: Ct));

        Assert.Equal("push_rejected", refused.Code);
        AssertReason(refused.Message, output);
        if (kind == "nonff") Assert.Equal($"origin's copy of {r.AdaBranch} moved since the last fetch, so it was not changed; nothing changed. Fetch and look at the plan again.", refused.Message);
        else Assert.StartsWith($"origin refused to change {r.AdaBranch}: ", refused.Message);
        Assert.Equal(r.Old, BranchRestartActionTests.TeamRef(r));
    }

    [Fact]
    public async Task Realign_WhenOriginsCopyMovedSinceTheLastFetch_SaysSo_AndToLookAtThePlanAgain()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f);
        f.Repos.Pusher.Seam = (_, _) => Task.FromResult(new GitResult(1, "", StaleInfo()));

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRealignAsync(r.Ada.TeamId, "Alpha", null, "Ada", BranchRestartActionTests.Idle, ct: Ct));

        Assert.Equal("push_rejected", refused.Code);
        Assert.Equal($"origin's copy of {r.AdaBranch} moved since the last fetch, so it was not changed; nothing changed. Fetch and look at the plan again.", refused.Message);
        AssertNothingRaw(refused.Message);
        Assert.DoesNotContain("stale", refused.Message);
        Assert.Equal(r.Old, BranchRestartActionTests.TeamRef(r));
    }

    [Fact]
    public async Task Realign_WhenThePushFailedWithoutARefusal_IsNotCalledOne()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f);
        f.Repos.Pusher.Seam = (_, _) => Task.FromResult(new GitResult(128, "", Unreachable() + "\nmore"));

        var failed = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRealignAsync(r.Ada.TeamId, "Alpha", null, "Ada", BranchRestartActionTests.Idle, ct: Ct));

        Assert.Equal("push_failed", failed.Code);
        Assert.StartsWith($"origin's {r.AdaBranch} was not changed (fatal: unable to access", failed.Message);
        Assert.DoesNotContain("refused", failed.Message);
        Assert.DoesNotContain(Token(), failed.Message);
        Assert.DoesNotContain("\n", failed.Message);
    }
}
