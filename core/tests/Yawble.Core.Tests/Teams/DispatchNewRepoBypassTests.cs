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
/// backlog.dispatchNew's folder check (DispatchNewRepoTests) against the inputs that could slip past it: a folder holding
/// only a hidden file, a file instead of a folder, a trailing separator, an empty folder inside a repository (the app
/// makes no .git there), a team that is not made after the .git was made (removed again, folder left empty), and an
/// empty folder with no data folder (unavailable, nothing made). On the real bus and board; git runs only on temp folders.
/// </summary>
public sealed class DispatchNewRepoBypassTests : IAsyncLifetime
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

    private static async Task<long> ReadyItemAsync(BoardService board, string title)
    {
        var id = (await board.DispatchAsync("backlog.add", new JsonObject { ["title"] = title, ["type"] = "Feature" }, Ct))!["id"]!.GetValue<long>();
        await board.DispatchAsync("backlog.edit", new JsonObject { ["id"] = id, ["state"] = "ready" }, Ct);
        return id;
    }

    private static Task<JsonNode?> DispatchNewAsync(BoardService board, long id, string name, string repoPath) =>
        board.DispatchAsync("backlog.dispatchNew", new JsonObject { ["id"] = id, ["name"] = name, ["managerCli"] = "claude", ["repoPath"] = repoPath }, Ct);

    private static async Task<long?> TeamIdAsync(BusEngine bus, string name) =>
        (await bus.TeamsAsync(Ct)).FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))?.Id;

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_db.Dir, "src", name)).FullName;

    [Fact]
    public async Task AFolderWithOnlyAHiddenFile_IsNotEmpty_AndIsRefused()
    {
        var folder = Dir("hidden");
        var hidden = Path.Combine(folder, ".keep");
        File.WriteAllText(hidden, "");
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);
        var id = await ReadyItemAsync(_board, "Spin out billing");

        var e = await Assert.ThrowsAsync<RpcException>(() => DispatchNewAsync(_board, id, "billing", folder));
        Assert.Equal("repo_refused", e.Code);
        Assert.Contains("is not a git repository", e.Message);
        Assert.Null(await TeamIdAsync(_bus, "billing"));
        Assert.False(Directory.Exists(Path.Combine(folder, ".git")));
    }

    [Fact]
    public async Task AFile_IsRefusedAsNoFolder()
    {
        var file = Path.Combine(Dir("files"), "readme.txt");
        File.WriteAllText(file, "a file");
        var id = await ReadyItemAsync(_board, "Spin out billing");

        var e = await Assert.ThrowsAsync<RpcException>(() => DispatchNewAsync(_board, id, "billing", file));
        Assert.Equal("repo_refused", e.Code);
        Assert.Contains("there is no folder", e.Message);
        Assert.Null(await TeamIdAsync(_bus, "billing"));
    }

    [Fact]
    public async Task AnEmptyFolderWithATrailingSeparatorAndBlanks_BecomesARepository()
    {
        var empty = Dir("trailing");
        var id = await ReadyItemAsync(_board, "Spin out billing");

        await DispatchNewAsync(_board, id, "billing", "  " + empty + Path.DirectorySeparatorChar + "  ");
        var teamId = await TeamIdAsync(_bus, "billing");
        Assert.NotNull(teamId);
        Assert.True(Directory.Exists(Path.Combine(empty, ".git")));
        Assert.NotNull(_repos.RepoOf(teamId!.Value));
    }

    [Fact]
    public async Task AnEmptyFolderInsideARepository_IsUsedAsThatRepository_AndGetsNoGitOfItsOwn()
    {
        var repo = Dir("outer");
        AgentGit.Host(repo, "init", "-q", "-b", "main");
        AgentGit.Host(repo, "-c", "user.name=Person", "-c", "user.email=p@example.invalid", "commit", "-q", "--allow-empty", "-m", "initial");
        var sub = Directory.CreateDirectory(Path.Combine(repo, "sub")).FullName;
        var id = await ReadyItemAsync(_board, "Spin out billing");

        await DispatchNewAsync(_board, id, "billing", sub);
        Assert.NotNull(await TeamIdAsync(_bus, "billing"));
        Assert.False(Directory.Exists(Path.Combine(sub, ".git")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(sub));
        Assert.True(Directory.Exists(Path.Combine(repo, ".git")));
    }

    [Fact]
    public async Task ATeamNotMadeAfterTheGitWasMade_RemovesThatGit_AndLeavesTheFolderEmpty()
    {
        var empty = Dir("refusedname");
        var id = await ReadyItemAsync(_board, "Spin out billing");

        // A '/' in the name passes dispatchNew's own checks and is refused by the bus when the team is made, after the init.
        var e = await Assert.ThrowsAnyAsync<Exception>(() => DispatchNewAsync(_board, id, "bill/ing", empty));
        Assert.Contains("'/'", e.Message);
        Assert.Null(await TeamIdAsync(_bus, "bill/ing"));
        Assert.False(Directory.Exists(Path.Combine(empty, ".git")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(empty));
        var item = (await _board.DispatchAsync("backlog.item", new JsonObject { ["id"] = id }, Ct))!;
        Assert.Null(item["dispatchedTeam"]?.GetValue<string>());

        // The same folder can be picked again.
        await DispatchNewAsync(_board, id, "billing", empty);
        Assert.NotNull(await TeamIdAsync(_bus, "billing"));
        Assert.True(Directory.Exists(Path.Combine(empty, ".git")));
    }

    [Fact]
    public async Task AnEmptyFolderWithNoDataFolder_IsUnavailable_AndNothingIsMade()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await bus.StartAsync(Ct);
        var board = new BoardService(new BoardStore(db.ConnectionString), bus);
        var empty = Directory.CreateDirectory(Path.Combine(db.Dir, "src", "empty")).FullName;
        var id = await ReadyItemAsync(board, "Spin out billing");

        var e = await Assert.ThrowsAsync<RpcException>(() => DispatchNewAsync(board, id, "billing", empty));
        Assert.Equal("unavailable", e.Code);
        Assert.Null(await TeamIdAsync(bus, "billing"));
        Assert.False(Directory.Exists(Path.Combine(empty, ".git")));
    }
}
