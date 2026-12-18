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
/// A new team made from an address gets its folder name once, before anything is made on disk: named after its key, a
/// digit added on a clash (ignoring case, with a team's folder or a folder on disk) or for a Windows device name. The
/// main clone, the extra clones, the "already there" check, the stored teams.folder and the clean-up of a team not made
/// whole all use that one name, and ClonePathFor finds the clone afterwards. A team that already has a stored folder is
/// never touched. Through the window's dispatcher (teams.create, teams.checkRepos) and the board (backlog.dispatchNew) on
/// the real bus. git clone and git ls-remote are seams (git's local transport cannot run in an agent's sandbox): the
/// clone stand-in makes a real repository with git init where the clone would go; nothing reaches a network.
/// </summary>
public sealed class NewTeamFolderChoiceTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string MainUrl = "https://git.example.invalid/owner/svc.git";
    private const string ExtraUrl = "https://git.example.invalid/owner/lib.git";
    private const string Injected = "injected-2232";

    private readonly TempDb _db = new();
    private readonly List<string> _clones = [];
    private BusEngine _bus = null!;
    private TeamRepos _repos = null!;
    private BoardService _board = null!;
    private RpcDispatcher _rpc = null!;

    private string ReposDir => Path.Combine(_db.Dir, "repos");
    private string TeamsDir => Path.Combine(_db.Dir, "teams");

    public async ValueTask InitializeAsync()
    {
        _repos = new TeamRepos(_db.Dir, _db.ConnectionString)
        {
            CloneSeam = (url, target, _) =>
            {
                lock (_clones) _clones.Add(target);
                Directory.CreateDirectory(target);
                AgentGit.Host(target, "init", "-q", "-b", "main");
                File.WriteAllText(Path.Combine(target, "README.md"), "# " + url + "\n");
                AgentGit.Host(target, "add", "README.md");
                AgentGit.Host(target, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
                AgentGit.Host(target, "remote", "add", "origin", url);
                return Task.FromResult(new GitResult(0, "", ""));
            },
        };
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = _repos });
        await _bus.StartAsync(Ct);
        _board = new BoardService(new BoardStore(_db.ConnectionString), _bus);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(Path.Combine(_db.Dir, "app"), _db.Dir, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        _rpc = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        _db.OpenStore().SetAppDefault(BusEngine.MembersKey, """[{"name":"Ada Byron","cli":"claude","onNewTeams":true},{"name":"Bob Stone","cli":"claude","onNewTeams":true}]""");
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    /// <summary>Every address answers (the ls-remote seam); set in the test's own flow so it reaches only this test.</summary>
    private static void AddressesAnswer() =>
        NewTeamRepos.ReachSeam.Value = (_, _) => Task.FromResult(new NewTeamRepoCheck(true, null));

    private Task<JsonNode?> TeamsCreateAsync(string name, params string[] urls) =>
        _rpc.DispatchAsync("teams.create", new JsonObject
        {
            ["name"] = name,
            ["managerCli"] = "claude",
            ["repos"] = new JsonArray(urls.Select(u => (JsonNode)new JsonObject { ["url"] = u }).ToArray()),
            ["members"] = new JsonArray(new JsonObject { ["name"] = "Ada Byron", ["cli"] = "claude" }, new JsonObject { ["name"] = "Bob Stone", ["cli"] = "claude" }),
        }, Ct);

    private void Sql(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private string? StoredFolder(string team)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT folder FROM teams WHERE name = $n;";
        cmd.Parameters.AddWithValue("$n", team);
        return cmd.ExecuteScalar() as string;
    }

    private async Task<TeamSummary?> TeamAsync(string name) =>
        (await _bus.TeamsAsync(Ct)).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The names of what is in a folder (none when it is not there), sorted.</summary>
    private static List<string> Entries(string dir) =>
        Directory.Exists(dir) ? Directory.EnumerateFileSystemEntries(dir).Select(e => Path.GetFileName(e)!).Order(StringComparer.OrdinalIgnoreCase).ToList() : [];

    /// <summary>The clone went to the chosen folder, the row stores it, ClonePathFor finds it and the team's repository is it.</summary>
    private async Task AssertOneFolderAsync(string team, string folder)
    {
        var clone = _repos.ClonePathForFolder(folder);
        Assert.Equal(clone, Assert.Single(_clones));
        Assert.Equal(folder, StoredFolder(team));
        Assert.Equal(clone, _repos.ClonePathFor(team));
        Assert.Equal(clone, (await TeamAsync(team))!.RepoPath);
        Assert.True(File.Exists(Path.Combine(clone, "README.md")));
        Assert.Equal(Path.Combine(TeamsDir, folder), _repos.TeamRoot(team));
    }

    [Fact]
    public async Task ANameWhoseKeyClashesIgnoringCase_WithAnotherTeamsFolder_ClonesWhereTheRowAndClonePathForSay()
    {
        AddressesAnswer();
        // An existing team whose stored folder is "web" (its old name-based folder), with work on disk.
        using (var store = _db.OpenStore()) store.CreateTeam("Legacy", folder: "web");
        var legacyClone = Directory.CreateDirectory(Path.Combine(ReposDir, "web")).FullName;
        File.WriteAllText(Path.Combine(legacyClone, "keep.txt"), "the legacy team's work");

        await TeamsCreateAsync("web", MainUrl);

        await AssertOneFolderAsync("web", "WEB2");
        Assert.Equal(["web", "WEB2"], Entries(ReposDir));
        // The existing team keeps its stored folder and what is in it.
        Assert.Equal("web", StoredFolder("Legacy"));
        Assert.Equal(legacyClone, _repos.ClonePathFor("Legacy"));
        Assert.Equal("the legacy team's work", File.ReadAllText(Path.Combine(legacyClone, "keep.txt")));
    }

    [Fact]
    public async Task ANameWhoseKeyClashesIgnoringCase_WithAFolderOnDisk_ClonesWhereTheRowAndClonePathForSay()
    {
        AddressesAnswer();
        // A folder by the key is on disk (in another letter case), belonging to no team.
        Directory.CreateDirectory(Path.Combine(TeamsDir, "bil"));

        var id = (await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = "Spin out billing", ["type"] = "Feature" }, Ct))!["id"]!.GetValue<long>();
        await _board.DispatchAsync("backlog.edit", new JsonObject { ["id"] = id, ["state"] = "ready" }, Ct);
        await _board.DispatchAsync("backlog.dispatchNew", new JsonObject { ["id"] = id, ["name"] = "billing", ["managerCli"] = "claude", ["repoUrl"] = MainUrl }, Ct);

        // On a case-insensitive disk "bil" is "BIL" already; on a case-sensitive one BIL is free.
        var expected = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? "BIL2" : "BIL";
        await AssertOneFolderAsync("billing", expected);
    }

    [Fact]
    public async Task ANameWhoseKeyIsADeviceName_GetsADigit_ForTheCloneTheRowAndClonePathFor()
    {
        AddressesAnswer();
        await TeamsCreateAsync("Con", MainUrl);
        await AssertOneFolderAsync("Con", "CON2");
        Assert.Equal(["CON2"], Entries(ReposDir));
    }

    [Fact]
    public async Task ATypedKey_NamesTheFolder_NotTheName()
    {
        AddressesAnswer();
        await _rpc.DispatchAsync("teams.create", new JsonObject
        {
            ["name"] = "web", ["managerCli"] = "claude", ["key"] = "frontend", ["members"] = new JsonArray(),
            ["repos"] = new JsonArray(new JsonObject { ["url"] = MainUrl }),
        }, Ct);
        await AssertOneFolderAsync("web", "FRONTEND");
    }

    [Fact]
    public async Task ExtraClones_GoUnderTheStoredFolder_NeverTheName()
    {
        AddressesAnswer();
        var r = (await TeamsCreateAsync("payments", MainUrl, ExtraUrl))!;

        Assert.Equal("PAY", StoredFolder("payments"));
        var extra = Assert.Single(_repos.ExtrasOf(await WireId.TeamNumberAsync(_bus, r["teamId"]!.GetValue<string>())));
        Assert.Equal(_repos.ExtraClonePathForFolder("PAY", "lib"), extra.Path);
        Assert.Equal(extra.Path, _repos.ExtraClonePathFor("payments", "lib"));
        Assert.Equal([_repos.ClonePathForFolder("PAY"), extra.Path], _clones);
        Assert.Equal(["PAY", "PAY - lib"], Entries(ReposDir));
    }

    [Fact]
    public async Task TheAlreadyThereCheck_LooksWhereTheCloneWouldGo_AndMakesNothing()
    {
        AddressesAnswer();
        var taken = Directory.CreateDirectory(Path.Combine(ReposDir, "PAY - lib")).FullName;
        File.WriteAllText(Path.Combine(taken, "x.txt"), "x");

        var check = (await _rpc.DispatchAsync("teams.checkRepos", new JsonObject
        {
            ["name"] = "payments", ["repos"] = new JsonArray(new JsonObject { ["url"] = MainUrl }, new JsonObject { ["url"] = ExtraUrl }),
        }, Ct))!["results"]!.AsArray();
        Assert.Equal([true, false], check.Select(x => x!["ok"]!.GetValue<bool>()));
        Assert.Contains(taken, check[1]!["reason"]!.GetValue<string>());

        var e = await Assert.ThrowsAsync<RpcException>(() => TeamsCreateAsync("payments", MainUrl, ExtraUrl));
        Assert.Equal("repo_refused", e.Code);
        Assert.Contains(taken, e.Message);
        Assert.Empty(_clones);
        Assert.Null(await TeamAsync("payments"));
        Assert.Equal(["PAY - lib"], Entries(ReposDir));
    }

    [Theory]
    [InlineData("BEFORE INSERT ON members WHEN NEW.name LIKE '%Bob%'")]
    [InlineData("BEFORE INSERT ON team_extra_repos")]
    public async Task AFailureAfterTheRowExists_RemovesExactlyWhatWasMade_AndTheNameWorksAgain(string when)
    {
        AddressesAnswer();
        // Something of the person's beside where the clones go, and an existing team with its own folder.
        using (var store = _db.OpenStore()) store.CreateTeam("Legacy", folder: "legacy");
        var mine = Directory.CreateDirectory(Path.Combine(ReposDir, "mine")).FullName;
        File.WriteAllText(Path.Combine(mine, "keep.txt"), "mine");
        Sql($"CREATE TRIGGER fail_2232 {when} BEGIN SELECT RAISE(ABORT, '{Injected}'); END;");

        var e = await Assert.ThrowsAnyAsync<Exception>(() => TeamsCreateAsync("payments", MainUrl, ExtraUrl));
        Assert.True(e.ToString().Contains(Injected, StringComparison.Ordinal) || e is RpcException { Code: "exists" }, e.ToString());

        // What was made went where the chosen folder says, and went again: nothing else was touched.
        var made = _clones.ToList();
        Assert.NotEmpty(made);
        Assert.All(made, m => Assert.StartsWith(_repos.ClonePathForFolder("PAY"), m, StringComparison.OrdinalIgnoreCase));
        Assert.All(made, m => Assert.False(Directory.Exists(m), m + " is left"));
        Assert.Null(await TeamAsync("payments"));
        Assert.Equal(["mine"], Entries(ReposDir));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(mine, "keep.txt")));
        Assert.DoesNotContain("PAY", Entries(TeamsDir), StringComparer.OrdinalIgnoreCase);
        Assert.Equal("legacy", StoredFolder("Legacy"));

        Sql("DROP TRIGGER fail_2232;");
        _clones.Clear();
        await TeamsCreateAsync("payments", MainUrl, ExtraUrl);
        Assert.Equal("PAY", StoredFolder("payments"));
        Assert.Equal(_repos.ClonePathForFolder("PAY"), (await TeamAsync("payments"))!.RepoPath);
        Assert.Equal([_repos.ClonePathForFolder("PAY"), _repos.ExtraClonePathForFolder("PAY", "lib")], _clones);
        Assert.Equal(["mine", "PAY", "PAY - lib"], Entries(ReposDir));
    }

    [Fact]
    public async Task DispatchNew_AFailureAfterTheRowExists_RemovesTheClone_AndTheNameWorksAgain()
    {
        AddressesAnswer();
        var id = (await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = "Spin out billing", ["type"] = "Feature" }, Ct))!["id"]!.GetValue<long>();
        await _board.DispatchAsync("backlog.edit", new JsonObject { ["id"] = id, ["state"] = "ready" }, Ct);
        var p = new JsonObject { ["id"] = id, ["name"] = "billing", ["managerCli"] = "claude", ["repoUrl"] = MainUrl };
        Sql($"CREATE TRIGGER fail_2232 BEFORE INSERT ON members WHEN NEW.name LIKE '%Bob%' BEGIN SELECT RAISE(ABORT, '{Injected}'); END;");

        await Assert.ThrowsAnyAsync<Exception>(() => _board.DispatchAsync("backlog.dispatchNew", p.DeepClone().AsObject(), Ct));

        Assert.Equal([_repos.ClonePathForFolder("BIL")], _clones);
        Assert.Empty(Entries(ReposDir));
        Assert.Null(await TeamAsync("billing"));

        Sql("DROP TRIGGER fail_2232;");
        _clones.Clear();
        await _board.DispatchAsync("backlog.dispatchNew", p, Ct);
        await AssertOneFolderAsync("billing", "BIL");
    }
}
