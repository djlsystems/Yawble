using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// backlog.dispatchNew (and the Concierge's backlog_dispatch with new_team) checks a picked folder as teams.create does
/// (NewTeamReposTests), before the team is made: a folder that is neither a git repository nor empty is refused in
/// words and no team is made; an empty folder becomes a repository and its team_repos row is recorded at creation; a git
/// repository works as before. On the real bus and board; git runs only on temp folders.
/// </summary>
public sealed class DispatchNewRepoTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private TeamRepos _repos = null!;
    private BoardService _board = null!;

    public async ValueTask InitializeAsync()
    {
        _repos = new TeamRepos(_db.Dir, _db.ConnectionString);
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = _repos });
        await _bus.StartAsync(Ct);
        _board = new BoardService(new BoardStore(_db.ConnectionString), _bus);
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<long> ReadyItemAsync(string title)
    {
        var id = (await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = title, ["type"] = "Feature" }, Ct))!["id"]!.GetValue<long>();
        await _board.DispatchAsync("backlog.edit", new JsonObject { ["id"] = id, ["state"] = "ready" }, Ct);
        return id;
    }

    private Task<JsonNode?> DispatchNewAsync(long id, string name, string repoPath) =>
        _board.DispatchAsync("backlog.dispatchNew", new JsonObject { ["id"] = id, ["name"] = name, ["managerCli"] = "claude", ["repoPath"] = repoPath }, Ct);

    private async Task<long?> TeamIdAsync(string name) =>
        (await _bus.TeamsAsync(Ct)).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))?.Id;

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_db.Dir, "src", name)).FullName;

    [Fact]
    public async Task AFolderThatIsNotARepository_IsRefusedInWords_AndNoTeamIsMade()
    {
        var plain = Dir("plain");
        File.WriteAllText(Path.Combine(plain, "notes.txt"), "not a repository");
        var id = await ReadyItemAsync("Spin out billing");

        var e = await Assert.ThrowsAsync<RpcException>(() => DispatchNewAsync(id, "billing", plain));
        Assert.Equal("repo_refused", e.Code);
        Assert.Contains("is not a git repository: choose a repository's folder, or an empty one", e.Message);
        Assert.Null(await TeamIdAsync("billing"));
        Assert.False(Directory.Exists(Path.Combine(plain, ".git")));
        // The item was not dispatched: it can be dispatched again once a good folder is picked.
        var item = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Null(item["dispatchedTeam"]?.GetValue<string>());

        // A folder that is not there is refused the same way.
        var gone = await Assert.ThrowsAsync<RpcException>(() => DispatchNewAsync(id, "billing", Path.Combine(_db.Dir, "src", "missing")));
        Assert.Equal("repo_refused", gone.Code);
        Assert.Contains("there is no folder", gone.Message);
        Assert.Null(await TeamIdAsync("billing"));
    }

    [Fact]
    public async Task AnEmptyFolder_BecomesARepository_AndTheTeamGetsItsRowAtCreation()
    {
        var empty = Dir("empty");
        var id = await ReadyItemAsync("Spin out billing");

        await DispatchNewAsync(id, "billing", empty);
        var teamId = await TeamIdAsync("billing");
        Assert.NotNull(teamId);
        Assert.True(Directory.Exists(Path.Combine(empty, ".git")));
        var row = _repos.RepoOf(teamId!.Value);
        Assert.NotNull(row);
        Assert.Equal(empty, row!.Path);
        Assert.False(row.Managed);
        Assert.Equal("main", row.BaseBranch);
    }

    [Fact]
    public async Task AGitRepository_StillWorks()
    {
        var repo = Dir("repo");
        AgentGit.Host(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "# repo\n");
        AgentGit.Host(repo, "add", "README.md");
        AgentGit.Host(repo, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        var id = await ReadyItemAsync("Spin out billing");

        await DispatchNewAsync(id, "billing", repo);
        var teamId = await TeamIdAsync("billing");
        Assert.NotNull(teamId);
        var row = _repos.RepoOf(teamId!.Value);
        Assert.NotNull(row);
        Assert.Equal(repo, row!.Path);
        Assert.False(row.Managed);
    }
}
