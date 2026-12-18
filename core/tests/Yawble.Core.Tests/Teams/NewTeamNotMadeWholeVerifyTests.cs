using System.Collections.Concurrent;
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
/// A new team that fails after its row exists leaves nothing half-made. Each step after the
/// team's row (the hire list, the first default member, a later member, a role member, an extra repository, recording
/// the main repository) is made to fail in turn with a SQLite trigger that aborts that step's own write, on the real
/// bus, board and window dispatcher. After each: no team of that name, no team_repos / hire list / member row, no .git
/// left in a picked empty folder, no clone left, the backlog item still ready and not dispatched, and the same name
/// works again at once. Also: a cancel in the middle, a clone from an address, a folder the person already had (never
/// deleted), and a delete that itself fails (the original error is still the one raised). Every folder is under
/// TestTemp (TempDb); git runs only there.
/// </summary>
public sealed class NewTeamNotMadeWholeVerifyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly ConcurrentQueue<string> _log = new();
    private BusEngine _bus = null!;
    private TeamRepos _repos = null!;
    private BoardService _board = null!;
    private RpcDispatcher _rpc = null!;
    private CancellationTokenSource? _cancel;
    private string? _cancelOn;

    public async ValueTask InitializeAsync()
    {
        _repos = new TeamRepos(_db.Dir, _db.ConnectionString, log: OnLog);
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = _repos, Log = OnLog });
        await _bus.StartAsync(Ct);
        _board = new BoardService(new BoardStore(_db.ConnectionString), _bus);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(Path.Combine(_db.Dir, "app"), _db.Dir, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        _rpc = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        SaveDefaultMembers();
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _cancel?.Dispose();
        _db.Dispose();
    }

    private void OnLog(string line)
    {
        _log.Enqueue(line);
        if (_cancelOn is { } on && line.Contains(on, StringComparison.Ordinal)) _cancel?.Cancel();
    }

    // ---------------------------------------------------------------- the failures

    private const string Injected = "injected-899";

    /// <summary>Each step after the team's row, as the trigger that makes only that step's write abort.</summary>
    private static string FailAt(string step) => step switch
    {
        "hireList" => Trigger("BEFORE INSERT ON team_hire_list"),
        "firstMember" => Trigger("BEFORE INSERT ON members WHEN NEW.name LIKE '%Ada%'"),
        "laterMember" => Trigger("BEFORE INSERT ON members WHEN NEW.name LIKE '%Bob%'"),
        "roleMember" => Trigger("BEFORE UPDATE OF hire_role ON members WHEN NEW.hire_role IS NOT NULL"),
        "extraRepo" => Trigger("BEFORE INSERT ON team_extra_repos"),
        "recordRepo" => Trigger("BEFORE INSERT ON team_repos"),
        "delete" => Trigger("BEFORE DELETE ON teams", "fail_delete_899", DeleteRefused),
        _ => throw new ArgumentException(step),
    };

    /// <summary>What the failing delete raises: never the error a caller sees.</summary>
    private const string DeleteRefused = "delete-refused-899";

    private static string Trigger(string when, string name = "fail_899", string message = Injected) =>
        $"CREATE TRIGGER {name} {when} BEGIN SELECT RAISE(ABORT, '{message}'); END;";

    private void Sql(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void Heal() => Sql("DROP TRIGGER IF EXISTS fail_899; DROP TRIGGER IF EXISTS fail_delete_899;");

    private long Count(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // ---------------------------------------------------------------- the routes

    private void SaveDefaultMembers(string bobCli = "claude") =>
        _db.OpenStore().SetAppDefault(BusEngine.MembersKey,
            $$"""[{"name":"Ada Byron","cli":"claude","onNewTeams":true},{"name":"Bob Stone","cli":"{{bobCli}}","onNewTeams":true}]""");

    private Task SaveDefaultHireListAsync() =>
        _rpc.DispatchAsync("teams.setDefaults", new JsonObject { ["hireList"] = HireList() }, Ct);

    private static JsonArray HireList() => new(new JsonObject { ["role"] = "Tester", ["agent"] = "claude", ["model"] = "" });

    private async Task<long> ReadyItemAsync(string title)
    {
        var id = (await _board.DispatchAsync("backlog.add", new JsonObject { ["title"] = title, ["type"] = "Feature" }, Ct))!["id"]!.GetValue<long>();
        await _board.DispatchAsync("backlog.edit", new JsonObject { ["id"] = id, ["state"] = "ready" }, Ct);
        return id;
    }

    private Task<JsonNode?> DispatchNewAsync(long id, string name, string? repoPath = null, string? repoUrl = null, CancellationToken? ct = null)
    {
        var p = new JsonObject { ["id"] = id, ["name"] = name, ["managerCli"] = "claude" };
        if (repoPath is not null) p["repoPath"] = repoPath;
        if (repoUrl is not null) p["repoUrl"] = repoUrl;
        return _board.DispatchAsync("backlog.dispatchNew", p, ct ?? Ct);
    }

    private Task<JsonNode?> TeamsCreateAsync(string name, JsonArray repos, bool roles = false, bool hireList = false, CancellationToken? ct = null, string bobCli = "claude")
    {
        var bob = new JsonObject { ["name"] = "Bob Stone", ["cli"] = bobCli };
        if (roles) bob["role"] = "Tester";
        var p = new JsonObject
        {
            ["name"] = name,
            ["managerCli"] = "claude",
            ["repos"] = repos,
            ["members"] = new JsonArray(new JsonObject { ["name"] = "Ada Byron", ["cli"] = "claude" }, bob),
        };
        if (hireList) p["hireList"] = HireList();
        return _rpc.DispatchAsync("teams.create", p, ct ?? Ct);
    }

    private static JsonArray Paths(params string[] paths) => new(paths.Select(p => (JsonNode)new JsonObject { ["path"] = p }).ToArray());

    private static JsonArray Urls(params string[] urls) => new(urls.Select(u => (JsonNode)new JsonObject { ["url"] = u }).ToArray());

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_db.Dir, "src", name)).FullName;

    /// <summary>A bare repository with one commit on trunk (its HEAD too) and its file:// address.</summary>
    private string Origin(string name)
    {
        var (_, bare) = TeamReposTests.PersonsRepoWithOrigin(Directory.CreateDirectory(Path.Combine(_db.Dir, "host-" + name)).FullName);
        AgentGit.Host(_db.Dir, "--git-dir", bare, "symbolic-ref", "HEAD", "refs/heads/trunk");
        return new Uri(bare).AbsoluteUri;
    }

    /// <summary>A repository the person already has: one commit, no origin (no local transport needed).</summary>
    private string PersonsRepo(string name)
    {
        var folder = Dir(name);
        AgentGit.Host(folder, "init", "-q", "-b", "trunk");
        File.WriteAllText(Path.Combine(folder, "README.md"), "# service\n");
        AgentGit.Host(folder, "add", "README.md");
        AgentGit.Host(folder, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "-m", "initial");
        return folder;
    }

    // ---------------------------------------------------------------- the checks

    /// <summary>
    /// The injected abort, as the caller sees it: backlog.dispatchNew passes the SqliteException on; the window's
    /// dispatcher (UiRpc) turns every constraint error (19, which RAISE(ABORT) is) into exists "that name is already
    /// taken". Every name in these tests is free, so that answer can only be the trigger's.
    /// </summary>
    private static void AssertInjected(Exception e) =>
        Assert.True(e.ToString().Contains(Injected, StringComparison.Ordinal) || e is RpcException { Code: "exists" }, e.ToString());

    private async Task<long?> TeamIdAsync(string name) =>
        (await _bus.TeamsAsync(Ct)).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))?.Id;

    /// <summary>Nothing of the team in the database or the app's folders (this database holds no other team).</summary>
    private async Task AssertNoTeamAsync(string name)
    {
        Assert.Null(await TeamIdAsync(name));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM teams;"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM members;"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM team_repos;"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM team_hire_list;"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM team_extra_repos;"));
        Assert.False(Directory.Exists(_repos.TeamRoot(name)), "the team's folder is left");
        Assert.False(Directory.Exists(_repos.ClonePathFor(name)), "a clone of the main repository is left");
        // A clone goes by the team's folder (its key), not its name: nothing at all is left where clones go.
        var clones = Path.Combine(_db.Dir, "repos");
        Assert.True(!Directory.Exists(clones) || !Directory.EnumerateFileSystemEntries(clones).Any(), "a clone is left in " + clones);
    }

    private static void AssertEmptyNoGit(string folder)
    {
        Assert.True(Directory.Exists(folder), "the picked folder itself was removed");
        Assert.False(Directory.Exists(Path.Combine(folder, ".git")), ".git is left in " + folder);
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    private async Task AssertItemReadyNotDispatchedAsync(long id)
    {
        var item = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Equal("ready", item["state"]?.GetValue<string>());
        Assert.Null(item["dispatchedTeam"]?.GetValue<string>());
    }

    private async Task AssertDispatchedAsync(long id, string name)
    {
        Assert.NotNull(await TeamIdAsync(name));
        var item = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Equal(name, item["dispatchedTeam"]?.GetValue<string>());
    }

    private static void AssertPersonsRepoIntact(string folder)
    {
        Assert.True(File.Exists(Path.Combine(folder, "README.md")), "the person's file is gone from " + folder);
        Assert.True(Directory.Exists(Path.Combine(folder, ".git")), "the person's .git is gone from " + folder);
        Assert.Contains("initial", AgentGit.Host(folder, "log", "--oneline", "-1"));
    }

    // ---------------------------------------------------------------- 1. backlog.dispatchNew, an empty folder

    [Theory]
    [InlineData("hireList")]
    [InlineData("firstMember")]
    [InlineData("laterMember")]
    public async Task DispatchNew_EmptyFolder_EachStepFailing_LeavesNothing_AndTheNameWorksAgain(string step)
    {
        if (step == "hireList") await SaveDefaultHireListAsync();
        var empty = Dir("billing");
        var id = await ReadyItemAsync("Spin out billing");
        Sql(FailAt(step));

        var e = await Assert.ThrowsAnyAsync<Exception>(() => DispatchNewAsync(id, "billing", repoPath: empty));
        AssertInjected(e);

        await AssertNoTeamAsync("billing");
        AssertEmptyNoGit(empty);
        await AssertItemReadyNotDispatchedAsync(id);

        Heal();
        await DispatchNewAsync(id, "billing", repoPath: empty);
        await AssertDispatchedAsync(id, "billing");
        Assert.True(Directory.Exists(Path.Combine(empty, ".git")));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM team_repos;"));
    }

    /// <summary>
    /// dispatchNew takes its members from the saved defaults, which carry no role (MemberDefault has none), so a role
    /// member cannot be planned there; the role-member failure is checked on teams.create below.
    /// Recording the main repository at creation is documented never to throw for the folder (TeamRepos.RecordAtCreationAsync:
    /// logged, left to the first run): a refused team_repos insert is not a failure of the new team. Pinned as it is.
    /// </summary>
    [Fact]
    public async Task DispatchNew_RecordingTheRepoRefused_IsLeftToTheFirstRun_TheTeamIsMade()
    {
        var empty = Dir("billing");
        var id = await ReadyItemAsync("Spin out billing");
        Sql(FailAt("recordRepo"));

        await DispatchNewAsync(id, "billing", repoPath: empty);

        await AssertDispatchedAsync(id, "billing");
        Assert.Equal(0, Count("SELECT COUNT(*) FROM team_repos;"));
        Assert.True(Directory.Exists(Path.Combine(empty, ".git")));
        Assert.Contains(_log, l => l.Contains("is not recorded as its repository yet", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 2. teams.create

    [Theory]
    [InlineData("hireList")]
    [InlineData("firstMember")]
    [InlineData("laterMember")]
    [InlineData("roleMember")]
    [InlineData("extraRepo")]
    public async Task TeamsCreate_EmptyFolders_EachStepFailing_LeavesNothing_AndTheNameWorksAgain(string step)
    {
        var main = Dir("payments-main");
        var extra = Dir("payments-docs");
        var roles = step == "roleMember";
        var hire = step == "hireList";
        Sql(FailAt(step));

        var e = await Assert.ThrowsAnyAsync<Exception>(() => TeamsCreateAsync("payments", Paths(main, extra), roles, hire));
        AssertInjected(e);

        await AssertNoTeamAsync("payments");
        AssertEmptyNoGit(main);
        AssertEmptyNoGit(extra);

        Heal();
        var created = (await TeamsCreateAsync("payments", Paths(main, extra), roles, hire))!;
        Assert.Equal(await TeamIdAsync("payments"), await WireId.TeamNumberAsync(_bus, created["teamId"]!.GetValue<string>()));
        Assert.Equal(3, Count("SELECT COUNT(*) FROM members;"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM team_extra_repos;"));
        Assert.True(Directory.Exists(Path.Combine(main, ".git")));
        Assert.True(Directory.Exists(Path.Combine(extra, ".git")));
        if (roles) Assert.Equal(1, Count("SELECT COUNT(*) FROM members WHERE hire_role IS NOT NULL;"));
        if (hire) Assert.Equal(1, Count("SELECT COUNT(*) FROM team_hire_list;"));
    }

    [Theory]
    [InlineData("laterMember")]
    [InlineData("extraRepo")]
    public async Task TeamsCreate_ClonesFromAddresses_FailingAfterTheTeamExists_RemovesEveryClone(string step)
    {
        var mainUrl = Origin("svc");
        var extraUrl = Origin("lib");
        // Where teams.create clones the extra: under the team's folder (named after its key, PAY, not its name), and its
        // name is the address's last part (persons-origin), not "lib".
        var extraClone = _repos.ExtraClonePathForFolder("PAY", NewTeamRepos.NameOf(new NewTeamRepo(extraUrl, null)));
        Sql(FailAt(step));

        var e = await Assert.ThrowsAnyAsync<Exception>(() => TeamsCreateAsync("payments", Urls(mainUrl, extraUrl)));
        AssertInjected(e);

        await AssertNoTeamAsync("payments");
        Assert.False(Directory.Exists(extraClone), "the extra repository's clone is left at " + extraClone);
        // The extra was cloned there before its insert failed (not a path nobody uses); a later member fails before it.
        if (step == "extraRepo") Assert.Contains(_log, l => l.Contains("cloned", StringComparison.Ordinal) && l.Contains(extraClone, StringComparison.OrdinalIgnoreCase));

        Heal();
        await TeamsCreateAsync("payments", Urls(mainUrl, extraUrl));
        Assert.NotNull(await TeamIdAsync("payments"));
        Assert.Equal(_repos.ClonePathForFolder("PAY"), _repos.ClonePathFor("payments"));
        Assert.True(File.Exists(Path.Combine(_repos.ClonePathFor("payments"), "README.md")));
        Assert.Equal(extraClone, _repos.ExtraClonePathFor("payments", NewTeamRepos.NameOf(new NewTeamRepo(extraUrl, null))));
        Assert.True(File.Exists(Path.Combine(extraClone, "README.md")));
    }

    [Fact]
    public async Task TeamsCreate_APersonsRepositories_AreNeverDeleted_WhenTheTeamFails()
    {
        var persons = PersonsRepo("mine");
        var other = PersonsRepo("mine2");
        Sql(FailAt("extraRepo"));

        await Assert.ThrowsAnyAsync<Exception>(() => TeamsCreateAsync("payments", Paths(persons, other)));

        await AssertNoTeamAsync("payments");
        AssertPersonsRepoIntact(persons);
        AssertPersonsRepoIntact(other);
    }

    // ---------------------------------------------------------------- 3. a cancel in the middle

    /// <summary>Cancelled right after the main repository is recorded (the team's row exists, its members do not).</summary>
    private CancellationToken CancelAfterTheRowExists()
    {
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _cancelOn = "uses the repository the person picked";
        return _cancel.Token;
    }

    [Fact]
    public async Task DispatchNew_CancelledInTheMiddle_LeavesNoTeam_AndTheNameWorksAgain()
    {
        var empty = Dir("billing");
        var id = await ReadyItemAsync("Spin out billing");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DispatchNewAsync(id, "billing", repoPath: empty, ct: CancelAfterTheRowExists()));
        Assert.True(_cancel!.IsCancellationRequested, "the cancel never fired: the test did not cancel in the middle");

        await AssertNoTeamAsync("billing");
        AssertEmptyNoGit(empty);
        await AssertItemReadyNotDispatchedAsync(id);

        _cancelOn = null;
        await DispatchNewAsync(id, "billing", repoPath: empty);
        await AssertDispatchedAsync(id, "billing");
    }

    [Fact]
    public async Task TeamsCreate_CancelledInTheMiddle_LeavesNoTeam_AndTheNameWorksAgain()
    {
        var main = Dir("payments-main");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TeamsCreateAsync("payments", Paths(main), ct: CancelAfterTheRowExists()));
        Assert.True(_cancel!.IsCancellationRequested, "the cancel never fired: the test did not cancel in the middle");

        await AssertNoTeamAsync("payments");
        AssertEmptyNoGit(main);

        _cancelOn = null;
        await TeamsCreateAsync("payments", Paths(main));
        Assert.NotNull(await TeamIdAsync("payments"));
    }

    // ---------------------------------------------------------------- 4. dispatchNew from an address; a folder the person had

    [Theory]
    [InlineData("hireList")]
    [InlineData("laterMember")]
    public async Task DispatchNew_FromAnAddress_FailingAfterwards_RemovesTheClone_AndTheNameWorksAgain(string step)
    {
        if (step == "hireList") await SaveDefaultHireListAsync();
        var url = Origin("svc");
        var id = await ReadyItemAsync("Spin out billing");
        Sql(FailAt(step));

        var e = await Assert.ThrowsAnyAsync<Exception>(() => DispatchNewAsync(id, "billing", repoUrl: url));
        AssertInjected(e);

        await AssertNoTeamAsync("billing");
        await AssertItemReadyNotDispatchedAsync(id);

        Heal();
        await DispatchNewAsync(id, "billing", repoUrl: url);
        await AssertDispatchedAsync(id, "billing");
        Assert.True(File.Exists(Path.Combine(_repos.ClonePathFor("billing"), "README.md")));
    }

    [Theory]
    [InlineData("hireList")]
    [InlineData("firstMember")]
    [InlineData("laterMember")]
    public async Task DispatchNew_APersonsRepository_IsNeverDeleted_WhenTheTeamFails(string step)
    {
        if (step == "hireList") await SaveDefaultHireListAsync();
        var persons = PersonsRepo("mine");
        var id = await ReadyItemAsync("Spin out billing");
        Sql(FailAt(step));

        await Assert.ThrowsAnyAsync<Exception>(() => DispatchNewAsync(id, "billing", repoPath: persons));

        await AssertNoTeamAsync("billing");
        AssertPersonsRepoIntact(persons);
        await AssertItemReadyNotDispatchedAsync(id);

        Heal();
        await DispatchNewAsync(id, "billing", repoPath: persons);
        await AssertDispatchedAsync(id, "billing");
        AssertPersonsRepoIntact(persons);
    }

    // ---------------------------------------------------------------- 5. the delete itself fails

    [Fact]
    public async Task DispatchNew_TheDeleteFailing_StillRaisesTheOriginalError_AndLogsIt()
    {
        var empty = Dir("billing");
        var id = await ReadyItemAsync("Spin out billing");
        SaveDefaultMembers(bobCli: "nosuchagent"); // the add's own refusal, told apart from the delete's
        Sql(FailAt("delete"));

        var e = await Assert.ThrowsAnyAsync<Exception>(() => DispatchNewAsync(id, "billing", repoPath: empty));
        Assert.Contains("nosuchagent", e.Message);
        Assert.DoesNotContain(DeleteRefused, e.ToString()); // the member add's error, not the delete's
        Assert.Contains(_log, l => l.Contains("could not be deleted", StringComparison.Ordinal) && l.Contains(DeleteRefused, StringComparison.Ordinal));
        await AssertItemReadyNotDispatchedAsync(id);
    }

    [Fact]
    public async Task TeamsCreate_TheDeleteFailing_StillRaisesTheOriginalError_AndLogsIt()
    {
        var main = Dir("payments-main");
        Sql(FailAt("delete"));

        var e = await Assert.ThrowsAnyAsync<Exception>(() => TeamsCreateAsync("payments", Paths(main), bobCli: "nosuchagent"));
        Assert.Contains("nosuchagent", e.Message);
        Assert.DoesNotContain(DeleteRefused, e.ToString());
        Assert.Contains(_log, l => l.Contains("could not be deleted", StringComparison.Ordinal) && l.Contains(DeleteRefused, StringComparison.Ordinal));
    }
}
