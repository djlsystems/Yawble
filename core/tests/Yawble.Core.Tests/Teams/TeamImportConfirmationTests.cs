using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Whether an import that keeps a program's binding takes away its Connection's confirmation, through the real calls (the one that applies
/// an import and the one that starts it in the background), as the window and as a cloud viewer. Fakes only.
/// </summary>
public class TeamImportConfirmationTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-import-confirm-").FullName;
    private readonly TempDb _db = new();
    private readonly List<IAsyncDisposable> _engines = [];

    public void Dispose()
    {
        foreach (var e in _engines) e.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _db.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + repoPath);
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, "https://example.test/alpha.git");
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
        {
            Directory.CreateDirectory(destPath);
            File.WriteAllText(Path.Combine(destPath, "restored.txt"), File.ReadAllText(bundleFile));
        }
    }

    /// <summary>One computer with the team Alpha, a confirmed Connection and a program that reads it; and the team's exported file.</summary>
    private Task<(BusEngine Engine, string File, long Connection, ConnectionService Svc)> Setup()
    {
        NoNetworkReach.Answer();
        return SetupCore();
    }

    private async Task<(BusEngine Engine, string File, long Connection, ConnectionService Svc)> SetupCore()
    {
        var engine = new BusEngine(new BusStore(_db.ConnectionString) { AppDataRoot = _dir }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
        await engine.StartAsync(Ct);
        _engines.Add(engine);
        var team = await engine.CreateTeamAsync("Alpha", ct: Ct);
        var svc = new ConnectionService(new MemoryCredentialStore(), _db.ConnectionString);
        long id;
        using (Actor.Use(Actor.Window))
            id = svc.Save(null, "Twilio account", [new("token", "Auth token", true, null)], new Dictionary<string, string> { ["token"] = "value-distinct-for-the-import-1" }).Id;
        var tasks = new HostTaskStore(_db.ConnectionString, TimeProvider.System);
        using (Actor.Use(Actor.Window))
            tasks.Save(team, new HostTaskDef("build", "repo", "dotnet", ["run"], "", 60, [], [])
            {
                EnvFromConnections = [new EnvBinding("TOK", id.ToString(), "token", "Twilio account")],
            }, "person");
        Assert.True(svc.IsConfirmed(id));
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await engine.ExportTeamAsync(team, file, Ct, ExportOptions.Everything);
        return (engine, file, id, svc);
    }

    private string Binding()
    {
        using var c = Db.Open(_db.ConnectionString);
        return c.Query("SELECT env_from_connections FROM host_tasks WHERE team_id <> 1 AND name = 'build';", r => r.GetString(0)).Single();
    }

    private static async Task Finish(BusEngine engine, string opId)
    {
        for (var i = 0; i < 200 && engine.BackgroundOps.List().Any(o => o.OpId == opId && o.State == "running"); i++) await Task.Delay(50, Ct);
        Assert.Equal("done", engine.BackgroundOps.List().Single(o => o.OpId == opId).State);
    }

    [Fact]
    public async Task ImportTeamAsync_AsACloudViewer_ClearsTheConfirmation_AndKeepsTheBinding()
    {
        var (engine, file, id, svc) = await Setup();
        using (Actor.Use(Actor.CloudViewer("viewer")))
            await engine.ImportTeamAsync(file, "Alpha (2)", Ct, newKey: "ALPHA2", asCopy: true);
        Assert.False(svc.IsConfirmed(id));
        Assert.Contains($"\"connectionId\":\"{id}\"", Binding(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportTeamAsync_AsTheWindow_LeavesTheConfirmation()
    {
        var (engine, file, id, svc) = await Setup();
        using (Actor.Use(Actor.Window))
            await engine.ImportTeamAsync(file, "Alpha (2)", Ct, newKey: "ALPHA2", asCopy: true);
        Assert.True(svc.IsConfirmed(id));
        Assert.Contains($"\"connectionId\":\"{id}\"", Binding(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartImport_AsTheWindow_LeavesTheConfirmation()
    {
        var (engine, file, id, svc) = await Setup();
        string opId;
        using (Actor.Use(Actor.Window))
            opId = engine.StartImport(file, "Alpha (2)", newKey: "ALPHA2", asCopy: true);
        await Finish(engine, opId);
        Assert.True(svc.IsConfirmed(id));
        Assert.Contains($"\"connectionId\":\"{id}\"", Binding(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartImport_AsACloudViewer_ClearsTheConfirmation()
    {
        var (engine, file, id, svc) = await Setup();
        string opId;
        using (Actor.Use(Actor.CloudViewer("viewer")))
            opId = engine.StartImport(file, "Alpha (2)", newKey: "ALPHA2", asCopy: true);
        await Finish(engine, opId);
        Assert.False(svc.IsConfirmed(id));
        Assert.Contains($"\"connectionId\":\"{id}\"", Binding(), StringComparison.Ordinal);
    }
}
