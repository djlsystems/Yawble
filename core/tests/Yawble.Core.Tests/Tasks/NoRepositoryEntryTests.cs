using System.Text.Json.Nodes;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// The person's own entry with "No repository": with no folder chosen it is placed in the team's documents folder, saved,
/// previewed and run there; a chosen folder or a named repository is kept as given. Fakes only: the temp checkout,
/// documents folder and stand-in task of <see cref="TaskFixture"/>.
/// </summary>
[Trait("Speed", "Slow")]
public class NoRepositoryEntryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JsonObject Params(TaskFixture f, string? repo, string? folder = null)
    {
        var def = new JsonObject
        {
            ["name"] = "tidy", ["program"] = StandInTask.ProgramName, ["args"] = new JsonArray(StandInTask.ScriptArgument, "steps.task"),
            ["workdir"] = ".", ["timeoutSeconds"] = 60, ["watch"] = new JsonArray(), ["pinMode"] = "files",
        };
        if (repo is not null) def["repo"] = repo;
        if (folder is not null) def["folder"] = folder;
        return new JsonObject { ["teamId"] = f.TeamId, ["def"] = def };
    }

    private static TaskFixture WithDocs()
    {
        var f = new TaskFixture();
        Directory.CreateDirectory(f.Docs);
        File.WriteAllText(Path.Combine(f.Docs, "steps.task"), "write made-here.txt x\nprint from the documents folder\n");
        f.Svc.TeamFoldersOf = _ => [f.Docs];
        return f;
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task NoRepositoryAndNoFolder_IsSavedInTheTeamsDocumentsFolder_AndRunsThere(string repo)
    {
        using var f = WithDocs();
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        using var _ = Actor.Use(Actor.Window);

        var preview = (await rpc.DispatchAsync("tasks.preview", Params(f, repo), Ct))!;
        Assert.Null(preview["problem"]?.GetValue<string>());
        Assert.NotNull(preview["programResolved"]?.GetValue<string>());

        await rpc.DispatchAsync("tasks.save", Params(f, repo), Ct);
        var saved = f.Svc.Store.Task(f.TeamId, "tidy")!;
        Assert.Equal("", saved.Def.Repo);
        Assert.Equal(Path.GetFullPath(f.Docs), saved.Def.Folder);

        var run = await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "tidy", Ct));
        Assert.Equal(0, run.ExitCode);
        Assert.True(File.Exists(Path.Combine(f.Docs, "made-here.txt"))); // it ran in the documents folder
        Assert.False(File.Exists(Path.Combine(f.Repo, "made-here.txt")));
    }

    [Fact]
    public async Task AChosenFolderIsKept_AndANamedOrOmittedRepositoryStaysTheRepository()
    {
        using var f = WithDocs();
        var other = Directory.CreateDirectory(Path.Combine(f.Db.Dir, "team-data")).FullName;
        File.WriteAllText(Path.Combine(other, "steps.task"), "print elsewhere\n");
        f.Svc.TeamFoldersOf = _ => [f.Docs, other];
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        using var _ = Actor.Use(Actor.Window);

        await rpc.DispatchAsync("tasks.save", Params(f, "", other), Ct);
        Assert.Equal(other, f.Svc.Store.Task(f.TeamId, "tidy")!.Def.Folder);

        await rpc.DispatchAsync("tasks.save", Params(f, "main"), Ct);
        var inRepo = f.Svc.Store.Task(f.TeamId, "tidy")!.Def;
        Assert.Equal("main", inRepo.Repo);
        Assert.Null(inRepo.Folder);

        await rpc.DispatchAsync("tasks.save", Params(f, null), Ct); // an older window that sends no repository means "main"
        Assert.Equal("main", f.Svc.Store.Task(f.TeamId, "tidy")!.Def.Repo);
    }

    [Fact]
    public void Placed_LeavesAnEntryWithARepositoryOrAFolderAsItIs()
    {
        using var f = WithDocs();
        var inRepo = f.Def();
        Assert.Same(inRepo, f.Svc.Placed(f.TeamId, inRepo));
        var inFolder = inRepo with { Repo = "", Folder = f.Docs };
        Assert.Same(inFolder, f.Svc.Placed(f.TeamId, inFolder));
    }
}
