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
    private readonly List<string> _cloned = [];

    public async ValueTask InitializeAsync()
    {
        // git clone stood in for (local transport cannot run in the sandbox): a real repository at the target, each target recorded.
        _repos = new TeamRepos(_db.Dir, _db.ConnectionString)
        {
            CloneSeam = (url, target, ct) =>
            {
                lock (_cloned) _cloned.Add(target);
                Directory.CreateDirectory(target);
                AgentGit.Host(target, "init", "-q", "-b", "trunk");
                File.WriteAllText(Path.Combine(target, "README.md"), "# " + url + "\n");
                AgentGit.Host(target, "add", "README.md");
                AgentGit.Host(target, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
                return Task.FromResult(new GitResult(0, "", ""));
            },
        };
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
        var id = (await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = title, ["type"] = "Feature" }, Ct))!["id"]!.GetValue<long>();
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

    private void Sql(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// teams.create from three addresses (main svc, extras lib and docs), each step after the team's row failing in turn,
    /// driven through the window's dispatcher with git ls-remote (<see cref="NewTeamRepos.ReachSeam"/>) and git clone
    /// (<see cref="TeamRepos.CloneSeam"/>) stood in for. Which call removes each clone:
    /// laterMember - the members fail inside BusEngine.CreatePlannedTeamAsync (which deletes the half-made team, whose
    /// folder holds no clone from an address), before any extra is cloned; the main clone is in made and goes with
    /// TeamRepos.RemoveMade. extraRepo - lib's insert fails inside AddExtraAsync, which removes its own clone
    /// (RemoveCloneQuietly) before it returns, so it is never in made; the main clone goes with RemoveMade.
    /// secondExtra - lib was added (in made), docs's insert fails and AddExtraAsync removes docs's clone; lib's and the main
    /// clone go with RemoveMade. In every step the team itself goes with DeleteTeamAsync.
    /// </summary>
    [Theory]
    [InlineData("laterMember")]
    [InlineData("extraRepo")]
    [InlineData("secondExtra")]
    public async Task TeamsCreate_FromAddresses_EachStepFailing_RemovesEveryCloneItMade(string step)
    {
        NewTeamRepos.ReachSeam.Value = (_, _) => Task.FromResult(new NewTeamRepoCheck(true, null));
        var urls = new[] { "https://git.example.invalid/owner/svc.git", "https://git.example.invalid/owner/lib.git", "https://git.example.invalid/owner/docs.git" };
        // The clones go by the team's folder, named after its key (PAY), chosen before the team's row exists.
        var main = _repos.ClonePathForFolder("PAY");
        var lib = _repos.ExtraClonePathForFolder("PAY", "lib");
        var docs = _repos.ExtraClonePathForFolder("PAY", "docs");
        Sql(step switch
        {
            "laterMember" => "CREATE TRIGGER fail_940 BEFORE INSERT ON members WHEN NEW.name LIKE '%Bob%' BEGIN SELECT RAISE(ABORT, 'injected-940'); END;",
            "extraRepo" => "CREATE TRIGGER fail_940 BEFORE INSERT ON team_extra_repos BEGIN SELECT RAISE(ABORT, 'injected-940'); END;",
            _ => "CREATE TRIGGER fail_940 BEFORE INSERT ON team_extra_repos WHEN NEW.name = 'docs' BEGIN SELECT RAISE(ABORT, 'injected-940'); END;",
        });
        JsonNode Repos() => new JsonArray(urls.Select(u => (JsonNode)new JsonObject { ["url"] = u }).ToArray());
        Task<JsonNode?> Create() => _rpc.DispatchAsync("teams.create", new JsonObject
        {
            ["name"] = "payments",
            ["managerCli"] = "claude",
            ["repos"] = Repos(),
            ["members"] = new JsonArray(new JsonObject { ["name"] = "Ada Byron", ["cli"] = "claude" }, new JsonObject { ["name"] = "Bob Stone", ["cli"] = "claude" }),
        }, Ct);

        await Assert.ThrowsAnyAsync<Exception>(Create);

        string[] expected = step switch { "laterMember" => [main], "extraRepo" => [main, lib], _ => [main, lib, docs] };
        lock (_cloned) Assert.Equal(expected, _cloned); // the clones really ran, at these folders
        foreach (var clone in new[] { main, lib, docs }) Assert.False(Directory.Exists(clone), "a clone is left at " + clone);
        Assert.Null(await TeamIdAsync("payments"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM team_extra_repos;"));
        Assert.False(Directory.Exists(_repos.TeamRoot("payments")), "the team's folder is left");

        Sql("DROP TRIGGER fail_940;");
        await Create();
        Assert.NotNull(await TeamIdAsync("payments"));
        foreach (var clone in new[] { main, lib, docs }) Assert.True(File.Exists(Path.Combine(clone, "README.md")), "no clone at " + clone);
        Assert.Equal(main, _repos.ClonePathFor("payments"));
        Assert.Equal(lib, _repos.ExtraClonePathFor("payments", "lib"));
    }

    /// <summary>
    /// The team delete a failed creation runs (BusEngine.DeleteTeamAsync, its folder through TreeRemoval) never follows a
    /// link in the team's folder: a plain folder seen as a link (PathLinks.SeenAsLink) holding a read-only file is not
    /// entered, its file keeps its bytes and attribute, and what is left is reported; the rest of the folder goes.
    /// </summary>
    [Fact]
    public async Task DeletingATeam_ALinkInItsFolder_IsNeverEntered()
    {
        SaveDefaultMembers("claude");
        await TeamsCreateAsync("payments", Dir("payments"), "claude");
        var root = _repos.TeamRoot("payments");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "plain")).FullName, "x.txt"), "x");
        var link = Path.Combine(root, "members", "Ada", "vendor");
        Directory.CreateDirectory(link);
        var keep = Path.Combine(link, "keep.txt");
        File.WriteAllText(keep, "behind");
        File.SetAttributes(keep, FileAttributes.ReadOnly);
        var listed = new List<string>();
        Yawble.Core.Ops.PathLinks.SeenAsLink.Value = p => string.Equals(Path.GetFullPath(p), link, StringComparison.OrdinalIgnoreCase);
        Yawble.Core.Ops.TreeRemoval.Listing.Value = d => { lock (listed) listed.Add(Path.GetFullPath(d)); };
        try
        {
            var left = await _bus.DeleteTeamAsync("payments", Ct);

            Assert.Equal("behind", File.ReadAllText(keep));
            Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only attribute behind the link was cleared");
            lock (listed)
            {
                Assert.Contains(listed, d => string.Equals(d, root, StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(listed, d => d.StartsWith(link, StringComparison.OrdinalIgnoreCase));
            }
            Assert.Contains(left, l => l.Contains("vendor", StringComparison.Ordinal));
            Assert.False(Directory.Exists(Path.Combine(root, "plain")));
            Assert.Null(await TeamIdAsync("payments"));
        }
        finally
        {
            Yawble.Core.Ops.PathLinks.SeenAsLink.Value = null;
            Yawble.Core.Ops.TreeRemoval.Listing.Value = null;
            File.SetAttributes(keep, FileAttributes.Normal);
        }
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
        Assert.Equal(await TeamIdAsync("payments"), await WireId.TeamNumberAsync(_bus, created["teamId"]!.GetValue<string>()));
        Assert.Equal(3, (await MembersOfAsync("payments")).Count); // the Manager and both members
        Assert.True(Directory.Exists(Path.Combine(payments, ".git")));
    }
}
