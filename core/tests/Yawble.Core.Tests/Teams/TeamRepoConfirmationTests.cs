using Xunit;
using Yawble.Core.Connections;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Ops;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A program reads a Connection the person confirmed at the window together with the repository it runs in. When a repository name is
/// made to lead to another folder from anywhere but the window (adding one, or Make main), the confirmation of the Connections of the
/// programs that name it is taken away; the window keeps it. A repository's provider and link pattern change nothing a program runs.
/// </summary>
public sealed class TeamRepoConfirmationTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TeamsFixture _f = new();
    private readonly ConnectionService _svc;
    private readonly long _team;
    private static readonly Actor Viewer = Actor.CloudViewer("viewer");

    public TeamRepoConfirmationTests()
    {
        _svc = new ConnectionService(new MemoryCredentialStore(), _f.Db.ConnectionString);
        _team = _f.Team("Gamma").Ada.TeamId;
    }

    public void Dispose() => _f.Dispose();

    private static string PlainRepo(string under, string name)
    {
        var dir = Path.Combine(under, name);
        Directory.CreateDirectory(dir);
        AgentGit.Host(dir, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(dir, name + ".txt"), name);
        AgentGit.Host(dir, "add", name + ".txt");
        AgentGit.Host(dir, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial " + name);
        return dir;
    }

    /// <summary>A confirmed Connection read by the team's program "build", which runs in <paramref name="repo"/>.</summary>
    private long ConfirmedConnectionRead(string repo)
    {
        long id;
        using (Actor.Use(Actor.Window))
        {
            id = _svc.Save(null, "Twilio account", [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null)],
                new Dictionary<string, string> { ["token"] = "value-distinct-for-the-repo-test" }).Id;
            new HostTaskStore(_f.Db.ConnectionString, TimeProvider.System).Save(_team,
                new HostTaskDef("build", repo, "dotnet", [], "", 60, [], []) { EnvFromConnections = [new EnvBinding("TOK", id.ToString(), "token", "Twilio account")] }, "person");
        }
        Assert.True(_svc.IsConfirmed(id));
        return id;
    }

    private void Reconfirm(long id)
    {
        using var _ = Actor.Use(Actor.Window);
        _svc.Save(id, "Twilio account", [new("sid", "Account SID", false, "ACvalue"), new("token", "Auth token", true, null)], new Dictionary<string, string>(), takeOver: true);
        Assert.True(_svc.IsConfirmed(id));
    }

    [Fact]
    public async Task AddingARepositoryAProgramNames_OffTheWindow_ClearsTheConfirmation_AndRemoveThenAddDoesToo_TheWindowKeepsIt()
    {
        var id = ConfirmedConnectionRead("cloud");
        var cloud = PlainRepo(_f.Db.Dir, "cloud");
        var other = PlainRepo(_f.Db.Dir, "other");
        await _f.Repos.UseExistingRepoAsync(_team, "Gamma", PlainRepo(_f.Db.Dir, "service"), Ct);

        using (Actor.Use(Actor.Window)) await _f.Repos.AddExtraAsync(_team, "Gamma", "cloud", cloud, null, writable: true, Ct);
        Assert.True(_svc.IsConfirmed(id));

        // taken away and added again, the name leading to another folder
        using (Actor.Use(Actor.Window)) _f.Repos.RemoveExtra(_team, "Gamma", [], "cloud");
        Assert.True(_svc.IsConfirmed(id));
        using (Actor.Use(Viewer)) await _f.Repos.AddExtraAsync(_team, "Gamma", "cloud", other, null, writable: true, Ct);
        Assert.False(_svc.IsConfirmed(id));
    }

    [Fact]
    public async Task AddingARepositoryNoProgramNames_OffTheWindow_LeavesTheConfirmation()
    {
        var id = ConfirmedConnectionRead("cloud");
        await _f.Repos.UseExistingRepoAsync(_team, "Gamma", PlainRepo(_f.Db.Dir, "service"), Ct);
        using (Actor.Use(Viewer)) await _f.Repos.AddExtraAsync(_team, "Gamma", "docs", PlainRepo(_f.Db.Dir, "docs"), null, writable: true, Ct);
        Assert.True(_svc.IsConfirmed(id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MakeMain_OffTheWindow_ClearsTheConfirmationOfAProgramInTheMainRepository_TheWindowKeepsIt(bool atWindow)
    {
        var id = ConfirmedConnectionRead("main");
        await _f.Repos.UseExistingRepoAsync(_team, "Gamma", PlainRepo(_f.Db.Dir, "service"), Ct);
        using (Actor.Use(Actor.Window)) await _f.Repos.AddExtraAsync(_team, "Gamma", "cloud", PlainRepo(_f.Db.Dir, "cloud"), null, writable: true, Ct);
        Assert.True(_svc.IsConfirmed(id));

        using (Actor.Use(atWindow ? Actor.Window : Viewer))
            await _f.Repos.MakeMainAsync(_team, "Gamma", "cloud", _ => Task.FromResult<IReadOnlyList<string>>([]), Ct);
        Assert.Equal(atWindow, _svc.IsConfirmed(id));
    }

    [Fact]
    public async Task SetRepo_ProviderAndLinkPattern_OverTheLink_LeaveTheConfirmation()
    {
        var id = ConfirmedConnectionRead("cloud");
        await _f.Repos.UseExistingRepoAsync(_team, "Gamma", PlainRepo(_f.Db.Dir, "service"), Ct);
        using (Actor.Use(Actor.Window)) await _f.Repos.AddExtraAsync(_team, "Gamma", "cloud", PlainRepo(_f.Db.Dir, "cloud"), null, writable: true, Ct);
        using (Actor.Use(Viewer))
        {
            _f.Repos.SetHostSetting(_team, "cloud", RepoProviderKind.GitHub, "https://example.test/{commit}");
            _f.Repos.SetHostSetting(_team, null, RepoProviderKind.GitLab, null);
        }
        Assert.True(_svc.IsConfirmed(id));
    }
}
