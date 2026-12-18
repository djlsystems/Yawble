using System.Diagnostics;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team made from a repository's address or a picked folder knows its main repository at once, before any run: a
/// script-only team that never runs an agent can bring its checkout up to date (the Concierge's git_checkout_update and
/// yawble-companion's), and team_git, the tidy plan and team_repos show the main repository. The first run later finds
/// the same row and makes the member's clone as before. A team with no repository gets none until its first run.
/// Through the window's dispatcher (teams.create) on the real bus; git runs only on temp repositories. The fetch of
/// origin is a seam that fetches a bundle of the bare origin (git's local transport cannot run in an agent's sandbox);
/// the address case clones over file://, so it is skipped where that transport cannot run.
/// </summary>
public sealed class MainRepoAtCreationTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-mrc-").FullName;
    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private TeamRepos _repos = null!;
    private RpcDispatcher _rpc = null!;
    private string TestGitConfig => Path.Combine(_root, "test.gitconfig");
    private string AppRoot => Path.Combine(_root, "app");
    private string Origin => Path.Combine(_root, "origin.git");
    private string Upstream => Path.Combine(_root, "upstream");

    public async ValueTask InitializeAsync()
    {
        File.WriteAllText(TestGitConfig, "");
        Directory.CreateDirectory(AppRoot);
        _repos = new TeamRepos(AppRoot, _db.ConnectionString)
        {
            Pusher = new PersonGitPush(globalConfig: TestGitConfig),
            FetchOriginSeam = (path, _) => Task.FromResult(FetchOriginFromBundle(path)),
        };
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false, Repos = _repos });
        await _bus.StartAsync(Ct);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var ui = new UiRpc(_bus, new PolicyStore(_db.ConnectionString), new MemberLayouts(Path.Combine(AppRoot, "data"), _db.Dir, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, _bus), terminals, 16_384);
        _rpc = new RpcDispatcher(new Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);

        // The bare origin, with main from an upstream working repository (through a bundle: no local transport).
        Run(_root, "init", "-q", "--bare", "-b", "main", Origin);
        Run(_root, "init", "-q", "-b", "main", Upstream);
        Config(Upstream);
        Commit(Upstream, "README.md", "first");
        LandInOrigin();
    }

    public async ValueTask DisposeAsync()
    {
        await _bus.DisposeAsync();
        _db.Dispose();
        try { TestFiles.DeleteTree(_root); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private Task<JsonNode?> Route(string method, JsonObject? p, CancellationToken ct) => WireId.WithTeamNumberAsync(_bus, method, _rpc.DispatchAsync(method, p, ct));

    private async Task<long> CreateTeamAsync(string name, string? repoPath = null, string? repoUrl = null)
    {
        var p = new JsonObject { ["name"] = name, ["managerCli"] = "claude", ["members"] = new JsonArray(), ["repoPath"] = repoPath, ["repoUrl"] = repoUrl };
        return (await Route("teams.create", p, Ct))!["teamId"]!.GetValue<long>();
    }

    // ---------------------------------------------------------------- git helpers (temp repositories only, hermetic)

    private GitResult RunRaw(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList()) psi.Environment.Remove(key);
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = TestGitConfig;
        foreach (var a in TestTemp.GitOptions) psi.ArgumentList.Add(a);
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;
        var o = proc.StandardOutput.ReadToEnd();
        var e = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        return new GitResult(proc.ExitCode, o.Trim(), e.Trim());
    }

    private string Run(string dir, params string[] args)
    {
        var r = RunRaw(dir, args);
        if (r.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {r.Stderr}");
        return r.Stdout;
    }

    private void Config(string dir) { Run(dir, "config", "user.name", "T"); Run(dir, "config", "user.email", "t@example.test"); Run(dir, "config", "commit.gpgsign", "false"); }

    private string Commit(string dir, string file, string text)
    {
        File.WriteAllText(Path.Combine(dir, file), text);
        Run(dir, "add", "-A");
        Run(dir, "commit", "-q", "-m", text);
        return Run(dir, "rev-parse", "HEAD");
    }

    /// <summary>What a push of upstream's main to origin does, through a bundle.</summary>
    private void LandInOrigin()
    {
        var bundle = Path.Combine(_root, $"land-{Guid.NewGuid():N}.bundle");
        Run(Upstream, "bundle", "create", "-q", bundle, "refs/heads/main");
        Run(Origin, "fetch", "-q", bundle, "+refs/heads/main:refs/heads/main");
        File.Delete(bundle);
    }

    /// <summary>A new commit on origin's main (made upstream, pushed). Returns its sha.</summary>
    private string NewCommitInOrigin(string text)
    {
        var sha = Commit(Upstream, text.Replace(' ', '-') + ".txt", text);
        LandInOrigin();
        return sha;
    }

    /// <summary>The fetch seam: "git fetch origin" for <paramref name="repo"/>, from a bundle of the bare origin's branches.</summary>
    private GitResult FetchOriginFromBundle(string repo)
    {
        var bundle = Path.Combine(_root, $"fetch-{Guid.NewGuid():N}.bundle");
        var made = RunRaw(Origin, "bundle", "create", "-q", bundle, "--branches");
        if (made.ExitCode != 0) return made;
        try { return RunRaw(repo, "fetch", "-q", "--prune", bundle, "+refs/heads/*:refs/remotes/origin/*"); }
        finally { File.Delete(bundle); }
    }

    /// <summary>The person's checkout as their own clone of origin would be (made through a bundle), at <paramref name="dest"/>.</summary>
    private string PersonsCheckout(string dest)
    {
        var bundle = Path.Combine(_root, $"clone-{Guid.NewGuid():N}.bundle");
        Run(Origin, "bundle", "create", "-q", bundle, "--branches");
        Run(_root, "clone", "-q", "-b", "main", bundle, dest);
        Run(dest, "remote", "set-url", "origin", Origin);
        File.Delete(bundle);
        Config(dest);
        return dest;
    }

    private string Sha(string repo, string reference) => Run(repo, "rev-parse", reference);

    // ---------------------------------------------------------------- tests

    [Fact]
    public async Task ATeamMadeFromAnAddress_KnowsItsMainRepository_BeforeAnyRun()
    {
        SandboxGit.RequireLocalTransport(); // the clone of the file:// address
        var teamId = await CreateTeamAsync("web", repoUrl: new Uri(Origin).AbsoluteUri);
        await KnowsItsMainRepositoryAsync(teamId, "web", _repos.ClonePathFor("web"));
        await FirstRunMakesTheCloneAsync(teamId, "web", _repos.ClonePathFor("web"));
    }

    [Fact]
    public async Task ATeamMadeFromAPickedFolder_KnowsItsMainRepository_BeforeAnyRun()
    {
        var picked = PersonsCheckout(Path.Combine(_root, "work"));
        var teamId = await CreateTeamAsync("web", repoPath: picked);
        await KnowsItsMainRepositoryAsync(teamId, "web", picked);
    }

    [Fact]
    public async Task ATeamMadeFromAPickedFolder_ItsLaterFirstRun_MakesTheMembersCloneFromTheSameRow()
    {
        SandboxGit.RequireLocalTransport();
        var picked = PersonsCheckout(Path.Combine(_root, "work"));
        var teamId = await CreateTeamAsync("web", repoPath: picked);
        await KnowsItsMainRepositoryAsync(teamId, "web", picked);
        await FirstRunMakesTheCloneAsync(teamId, "web", picked);
    }

    /// <summary>Every check for a team that was given a repository and never ran.</summary>
    private async Task KnowsItsMainRepositoryAsync(long teamId, string team, string path)
    {
        // The row the first run would have written: the same folder, not managed, the clone's own branch as the base.
        var row = _repos.RepoOf(teamId);
        Assert.NotNull(row);
        Assert.Equal(new TeamRepo(teamId, path, false, "main"), row);

        // git_checkout_update through the Concierge's actions (as the app wires them) fetches and fast-forwards.
        var concierge = ConciergeActions.ForApp(_bus, _repos, Route, Route).ForTurn(new ConciergeTurn("c1", byPerson: true, remote: false), new ConfirmationBook());
        var old = Sha(path, "main");
        var next = NewCommitInOrigin("second");
        var done = await concierge.TryCallAsync("git_checkout_update", new JsonObject { ["team"] = team }, Ct);
        Assert.Equal($"ok: {team}/main: Checkout {path}: {old[..12]} -> {next[..12]}.", done);
        Assert.Equal(next, Sha(path, "main"));

        // ... and through yawble-companion (the Concierge's actions for its turn, approved in the window).
        var clock = new ManualClock(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero));
        var clients = new CompanionClientStore(_db.ConnectionString, clock);
        await using var companion = new CompanionService(_bus, new ConciergeStore(_db.ConnectionString), Route,
            (turn, book) => ConciergeActions.ForApp(_bus, _repos, Route, Route).ForTurn(turn, book), clients, new AuditLog(_db.ConnectionString, clock), new AppEvents(), clock);
        var cc = clients.Add("cc", CompanionLevel.Destructive, "tester", out _);
        var third = NewCommitInOrigin("third");
        var asked = await companion.CallAsync(cc, "git_checkout_update", new JsonObject { ["team"] = team }, Ct);
        Assert.False(asked.IsError, asked.Text);
        Assert.NotNull(asked.RequestId);
        ActionStatus status;
        using (Actor.Use(Actor.Window)) status = await companion.DecideActionAsync(asked.RequestId!, true, Ct);
        if (status.State == ActionState.Running && companion.RunOf(asked.RequestId!) is { } run) status = await run.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(ActionState.Done, status.State);
        Assert.Equal($"ok: {team}/main: Checkout {path}: {next[..12]} -> {third[..12]}.", status.Result);
        Assert.Equal(third, Sha(path, "main"));

        // team_git lists main; the tidy plan lists it; team_repos shows it.
        var read = new ConciergeReadTools(_bus, Route, _db.ConnectionString, git: _repos.Git, remote: false);
        Assert.Contains($"== {team}: main ({path}); base branch main", await read.CallAsync("team_git", new JsonObject { ["team"] = team }, Ct));
        Assert.Equal(["main"], (await _repos.GitTidyPlanAsync(teamId, team, Ct)).Repos.Select(r => r.Repo));
        var tools = new ConciergeTools(_bus, new ConciergeStore(_db.ConnectionString), Route, () => null, "c1", null, null, remote: false);
        var (repos, isError) = await tools.CallToolAsync("team_repos", new JsonObject { ["team"] = team }, Ct);
        Assert.False(isError, repos);
        Assert.StartsWith($"main: {path} (base branch main;", repos);

        // A later first run starts from the same row.
        Assert.Equal(row, await _repos.EnsureTeamRepoAsync(teamId, team, Ct));
        Assert.Equal(row, _repos.RepoOf(teamId));
    }

    /// <summary>A later first run of a member: the same row, and the member's clone made from it (the shared view and the
    /// clone use git's local transport).</summary>
    private async Task FirstRunMakesTheCloneAsync(long teamId, string team, string path)
    {
        SandboxGit.RequireLocalTransport();
        var row = _repos.RepoOf(teamId);
        var ada = await _bus.AddMemberAsync(teamId, "Ada", "claude", Ct);
        Assert.Equal(row, await _repos.EnsureTeamRepoAsync(teamId, team, Ct));
        var checkout = await _repos.PrepareAsync(new MemberRef(ada.Id, teamId, team, ada.Name, MemberRole.Member), Ct);
        Assert.Equal(path, checkout.TeamRepoPath);
        Assert.Equal(TeamRepos.BranchFor(team, "Ada"), checkout.Branch);
        Assert.True(File.Exists(Path.Combine(checkout.ClonePath, "third.txt")));
        Assert.Equal(row, _repos.RepoOf(teamId));
    }

    [Fact]
    public async Task ATeamWithNoRepository_GetsNoRow_UntilItsFirstRunMakesTheManagedOne()
    {
        var p = new JsonObject { ["name"] = "web", ["managerCli"] = "claude", ["members"] = new JsonArray(), ["noRepo"] = true };
        var teamId = (await Route("teams.create", p, Ct))!["teamId"]!.GetValue<long>();
        Assert.Null(_repos.RepoOf(teamId));
        var made = await _repos.EnsureTeamRepoAsync(teamId, "web", Ct);
        Assert.True(made.Managed);
        Assert.Equal(_repos.DefaultRepoPath("web"), made.Path);
    }

    /// <summary>
    /// teams.create refuses a picked folder that is neither a repository nor empty (NewTeamReposTests) and makes an empty
    /// one a repository, so an empty main folder's row is recorded at creation; backlog.dispatchNew (and the Concierge's
    /// backlog_dispatch with new_team) checks its folder the same way (DispatchNewRepoTests). The bus itself
    /// (BusEngine.CreateTeamAsync) does not check: a team it is given a folder that is not a repository for is still made,
    /// gets no row, and its first run says why.
    /// </summary>
    [Fact]
    public async Task AnEmptyPickedFolderGetsItsRow_ATeamTheBusMakesOnAFolderThatIsNotARepository_HearsWhyAtItsFirstRun()
    {
        var empty = Directory.CreateDirectory(Path.Combine(_root, "empty")).FullName;
        var withRow = await CreateTeamAsync("web", repoPath: empty);
        Assert.True(Directory.Exists(Path.Combine(empty, ".git")));
        var row = _repos.RepoOf(withRow);
        Assert.NotNull(row);
        Assert.Equal(empty, row!.Path);
        Assert.False(row.Managed);
        Assert.Equal("main", row.BaseBranch);

        var plain = Directory.CreateDirectory(Path.Combine(_root, "plain")).FullName;
        File.WriteAllText(Path.Combine(plain, "notes.txt"), "not a repository");
        var teamId = await _bus.CreateTeamAsync("api", "Manager", "claude", plain, Ct);
        Assert.Null(_repos.RepoOf(teamId));
        var e = await Assert.ThrowsAsync<ArgumentException>(() => _repos.EnsureTeamRepoAsync(teamId, "api", Ct));
        Assert.Contains("is not a git repository", e.Message);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
