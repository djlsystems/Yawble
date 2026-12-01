using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What the agents read about a repository set to Pull requests: never: the Manager's prompt line, what
/// deliverable_complete answers, the idle reminder, and the setting leaving with a removed repository. A team on auto
/// reads exactly what it read before.
/// </summary>
public class PullRequestsNeverWordsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MemberCheckout Checkout() => new("/c/repo", "/c/home", "/c/tmp", "team/alpha", "trunk", "/team")
    {
        Extras =
        [
            new ExtraCheckout("cloud", "/c/repos/cloud", true, "team/alpha", "main", "/t/shared/cloud.git"),
            new ExtraCheckout("old", "/t/reference/old", false, null, "develop", null),
        ],
    };

    private const string MainLine =
        "This team merges team/alpha into trunk directly and pushes trunk itself for the main repository: the app opens no pull request there and pr_open is refused, " +
        "so never open one. Finish only when origin/trunk contains the work; the Concierge's Update reports where it landed.";

    private const string CloudLine =
        "This team merges team/alpha into main directly and pushes main itself for cloud: the app opens no pull request there and pr_open is refused, " +
        "so never open one. Finish only when origin/main contains the work; the Concierge's Update reports where it landed.";

    [Fact]
    public void TheManagersPrompt_HasALineForTheMainRepositorySetToNever()
    {
        var lines = TeamPrompt.NoPullRequestLines(MemberRole.Manager, Checkout(), r => r == TeamRepos.MainRepoName);
        Assert.Equal([MainLine], lines);
    }

    [Fact]
    public void TheManagersPrompt_HasALineForAnExtraSetToNever_ButNoneForAReadOnlyOne()
    {
        Assert.Equal([CloudLine], TeamPrompt.NoPullRequestLines(MemberRole.Manager, Checkout(), r => r is "cloud" or "old"));
        Assert.Equal([MainLine, CloudLine], TeamPrompt.NoPullRequestLines(MemberRole.Manager, Checkout(), _ => true));
    }

    [Fact]
    public void OnAuto_OrForAMember_ThereIsNoLine()
    {
        Assert.Empty(TeamPrompt.NoPullRequestLines(MemberRole.Manager, Checkout(), _ => false));
        Assert.Empty(TeamPrompt.NoPullRequestLines(MemberRole.Member, Checkout(), _ => true));
    }

    private const string AllNeverNext = ". After this run ends the app pushes the team branch; it opens no pull request (this team is set to Pull requests: never), " +
                                        "and the Concierge's Update reports where the work landed. End your turn.";

    private const string AllNeverReminder = "(the branch and its commit; the app opens no pull request for this team, so say where the work landed: origin/<base> or only the team branch)";

    [Fact]
    public void TheWords_OnAuto_AllNever_AndMixed()
    {
        // None set to never (or no repositories known): today's words, exactly.
        Assert.Equal(McpBusServer.DeclaredNext, RepoPullRequests.DeclaredNext(McpBusServer.DeclaredNext, ["the main repository", "cloud"], []));
        Assert.Equal(McpBusServer.DeclaredNext, RepoPullRequests.DeclaredNext(McpBusServer.DeclaredNext, [], []));
        Assert.Equal("(the branch and its commit; after the push the app tries to open its pull request, so promise none)",
            RepoPullRequests.ReminderNote(["the main repository"], []));

        Assert.Equal(AllNeverNext, RepoPullRequests.DeclaredNext(McpBusServer.DeclaredNext, [], ["the main repository", "cloud"]));
        Assert.Equal(AllNeverReminder, RepoPullRequests.ReminderNote([], ["the main repository"]));

        var next = RepoPullRequests.DeclaredNext(McpBusServer.DeclaredNext, ["cloud"], ["the main repository", "site"]);
        Assert.Contains("tries to open its pull request into the base for cloud (on auto)", next);
        Assert.Contains("it opens none for the main repository and site (set to Pull requests: never)", next);
        Assert.EndsWith("End your turn.", next);
        var reminder = RepoPullRequests.ReminderNote(["cloud"], ["the main repository"]);
        Assert.Contains("tries to open the pull request for cloud (on auto), so promise none", reminder);
        Assert.Contains("opens none for the main repository (set to never), so say where that work landed", reminder);
    }

    private static string WritableRepo(TeamsFixture f, string name)
    {
        var path = Path.Combine(f.Db.Dir, name);
        Directory.CreateDirectory(path);
        AgentGit.Host(path, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(path, "README.md"), "# x\n");
        AgentGit.Host(path, "add", "README.md");
        AgentGit.Host(path, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        return path;
    }

    [Fact]
    public async Task DeliverableComplete_AnswersByTheTeamsSettings()
    {
        using var f = new TeamsFixture();
        var (manager, _, _) = f.Team();
        await f.Repos.AddExtraAsync(manager.TeamId, "Alpha", "cloud", WritableRepo(f, "cloud"), null, writable: true, Ct);
        await f.Repos.AddExtraAsync(manager.TeamId, "Alpha", "old", WritableRepo(f, "old"), null, writable: false, Ct);
        await using var engine = new BusEngine(f.Db.OpenStore(), new ScriptedRunner(), new BusOptions { Repos = f.Repos, IdleOffer = false });

        Assert.Equal(McpBusServer.DeclaredNext, McpBusServer.DeclaredNextFor(engine, manager.TeamId));

        f.Repos.SetPullRequestMode(manager.TeamId, "main", RepoPullRequests.Never);
        var (auto, never) = f.Repos.PullRequestModesOf(manager.TeamId);
        Assert.Equal(["cloud"], auto);
        Assert.Equal(["the main repository"], never);
        var mixed = McpBusServer.DeclaredNextFor(engine, manager.TeamId);
        Assert.Contains("for cloud (on auto); it opens none for the main repository (set to Pull requests: never)", mixed);

        // The read-only reference counts for neither.
        f.Repos.SetPullRequestMode(manager.TeamId, "cloud", RepoPullRequests.Never);
        Assert.Equal(AllNeverNext, McpBusServer.DeclaredNextFor(engine, manager.TeamId));

        // Without team repositories: today's words.
        await using var bare = new BusEngine(f.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        Assert.Equal(McpBusServer.DeclaredNext, McpBusServer.DeclaredNextFor(bare, manager.TeamId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheIdleReminder_SaysNoPullRequestComesForATeamSetToNever_AndIsUnchangedOnAuto(bool never)
    {
        using var db = new TempDb();
        var repos = new TeamRepos(db.Dir, db.ConnectionString);
        var runner = new ScriptedRunner();
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), Repos = repos });
        var teamId = await engine.CreateTeamAsync("Alpha", ct: Ct);
        if (never) repos.SetPullRequestMode(teamId, "main", RepoPullRequests.Never);
        await engine.StartAsync(Ct);

        var root = await engine.PersonTellAsync("Alpha", "Manager", "deploy it", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

        using var store = db.OpenStore();
        var offer = Assert.Single(store.Deliverable(root.Seq), m => m.Payload.Contains(BusEngine.IdleOfferMarker));
        var text = Payload.Field(offer, "text");
        Assert.Contains("call deliverable_complete with what was delivered " +
            (never ? AllNeverReminder : "(the branch and its commit; after the push the app tries to open its pull request, so promise none)") + ";\n", text);
    }

    [Fact]
    public async Task RemovingAnExtra_DropsItsSetting_SoOneReAddedUnderTheSameNameStartsAtAuto()
    {
        using var f = new TeamsFixture();
        var (manager, _, _) = f.Team();
        var cloud = WritableRepo(f, "cloud");
        await f.Repos.AddExtraAsync(manager.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        f.Repos.SetPullRequestMode(manager.TeamId, "cloud", RepoPullRequests.Never);
        f.Repos.SetPullRequestMode(manager.TeamId, "main", RepoPullRequests.Never);
        Assert.True(f.Repos.NoPullRequests(manager.TeamId, "cloud"));

        f.Repos.RemoveExtra(manager.TeamId, "Alpha", ["Manager", "Ada", "Ben"], "CLOUD");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection(f.Db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM team_repo_pull_requests WHERE team_id = $t AND repo = 'cloud' COLLATE NOCASE;";
            cmd.Parameters.AddWithValue("$t", manager.TeamId);
            Assert.Equal(0L, (long)cmd.ExecuteScalar()!);
        }

        await f.Repos.AddExtraAsync(manager.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        Assert.False(f.Repos.NoPullRequests(manager.TeamId, "cloud"));
        Assert.True(f.Repos.NoPullRequests(manager.TeamId, "main")); // the main repository's setting stays
    }
}
