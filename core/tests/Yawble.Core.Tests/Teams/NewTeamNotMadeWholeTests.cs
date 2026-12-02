using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A new team whose row is made but whose members are not (a member add refused after the team's row exists) is
/// deleted again by BusEngine.CreatePlannedTeamAsync, so neither backlog.dispatchNew nor teams.create leaves a half-made
/// team, its team_repos row or the .git it made in a picked empty folder. The member add is made to fail with a member
/// whose agent is no agent: the plan does not check a member's agent, the add does. On the real bus, board and window
/// dispatcher; every folder is under TestTemp (TempDb), git runs only there.
/// </summary>
public sealed class NewTeamNotMadeWholeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private TeamRepos _repos = null!;
    private BoardService _board = null!;
    private RpcDispatcher _rpc = null!;

    public async ValueTask InitializeAsync()
    {
        _repos = new TeamRepos(_db.Dir, _db.ConnectionString);
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = _repos });
        await _bus.StartAsync(Ct);
        _board = new BoardService(new BoardStore(_db.ConnectionString), _bus);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(Path.Combine(_db.Dir, "app"), _db.Dir, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        _rpc = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    /// <summary>The default members (Settings > Teams) written as saved: the second one's agent is no agent, so its add throws.</summary>
    private void SaveDefaultMembers(string secondCli) =>
        _db.OpenStore().SetAppDefault(BusEngine.MembersKey,
            $$"""[{"name":"Ada Byron","cli":"claude","onNewTeams":true},{"name":"Bob Stone","cli":"{{secondCli}}","onNewTeams":true}]""");

    private async Task<long> ReadyItemAsync(string title)
    {
        var id = (await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = title }, Ct))!["id"]!.GetValue<long>();
        await _board.DispatchAsync("backlog.edit", new JsonObject { ["id"] = id, ["state"] = "ready" }, Ct);
        return id;
    }

    private Task<JsonNode?> DispatchNewAsync(long id, string name, string repoPath) =>
        _board.DispatchAsync("backlog.dispatchNew", new JsonObject { ["id"] = id, ["name"] = name, ["managerCli"] = "claude", ["repoPath"] = repoPath }, Ct);

    private Task<JsonNode?> TeamsCreateAsync(string name, string repoPath, string secondCli) =>
        _rpc.DispatchAsync("teams.create", new JsonObject
        {
            ["name"] = name,
            ["managerCli"] = "claude",
            ["repoPath"] = repoPath,
            ["members"] = new JsonArray(
                new JsonObject { ["name"] = "Ada Byron", ["cli"] = "claude" },
                new JsonObject { ["name"] = "Bob Stone", ["cli"] = secondCli }),
        }, Ct);

    private async Task<long?> TeamIdAsync(string name) =>
        (await _bus.TeamsAsync(Ct)).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))?.Id;

    private async Task<List<string>> MembersOfAsync(string team) =>
        (await _bus.AllMemberRowsAsync(Ct)).Where(m => string.Equals(m.Team, team, StringComparison.OrdinalIgnoreCase)).Select(m => m.Name).ToList();

    private long Count(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_db.Dir, "src", name)).FullName;

    [Fact]
    public async Task DispatchNew_AMemberAddFails_LeavesNoTeamNoRepoRowAnEmptyFolder_AndTheItemNotDispatched()
    {
        SaveDefaultMembers("nosuchagent");
        var empty = Dir("billing");
        var id = await ReadyItemAsync("Spin out billing");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => DispatchNewAsync(id, "billing", empty));
        Assert.Contains("nosuchagent", e.Message);

        Assert.Null(await TeamIdAsync("billing"));
        Assert.Empty(await MembersOfAsync("billing")); // Ada Byron was added before Bob Stone failed: she went with the team
        Assert.Equal(0, Count("SELECT COUNT(*) FROM teams;"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM team_repos;"));
        Assert.False(Directory.Exists(Path.Combine(empty, ".git")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
        var item = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Null(item["dispatchedTeam"]?.GetValue<string>());

        // Fixed, the same name and folder work at once.
        SaveDefaultMembers("claude");
        await DispatchNewAsync(id, "billing", empty);
        Assert.NotNull(await TeamIdAsync("billing"));
    }

    [Fact]
    public async Task TeamsCreate_AMemberAddFails_LeavesNoTeam_AndRemovesTheGitItMade()
    {
        var empty = Dir("payments");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => TeamsCreateAsync("payments", empty, "nosuchagent"));
        Assert.Contains("nosuchagent", e.Message);

        Assert.Null(await TeamIdAsync("payments"));
        Assert.Empty(await MembersOfAsync("payments"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM teams;"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM team_repos;"));
        Assert.False(Directory.Exists(Path.Combine(empty, ".git")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
    }

    [Fact]
    public async Task TheHappyPath_StillMakesTheTeam_ThroughBothRoutes()
    {
        SaveDefaultMembers("claude");
        var billing = Dir("billing");
        var id = await ReadyItemAsync("Spin out billing");

        await DispatchNewAsync(id, "billing", billing);
        var billingId = await TeamIdAsync("billing");
        Assert.NotNull(billingId);
        Assert.Contains(await MembersOfAsync("billing"), n => n.Contains("Bob", StringComparison.OrdinalIgnoreCase));
        Assert.True(Directory.Exists(Path.Combine(billing, ".git")));
        Assert.NotNull(_repos.RepoOf(billingId!.Value));
        var item = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Equal("billing", item["dispatchedTeam"]?.GetValue<string>());

        var payments = Dir("payments");
        var created = (await TeamsCreateAsync("payments", payments, "claude"))!;
        Assert.Equal(await TeamIdAsync("payments"), created["teamId"]!.GetValue<long>());
        Assert.Equal(3, (await MembersOfAsync("payments")).Count); // the Manager and both members
        Assert.True(Directory.Exists(Path.Combine(payments, ".git")));
    }
}
