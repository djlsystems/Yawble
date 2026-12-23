using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team file imported here: the import preview answers dependencies (what this computer lacks, from the package's
/// needs), asking the preview again checks again, the import start and apply are refused (dependencies_missing) while
/// anything is missing unless goAheadAnyway is set, and the "Ready on this computer" checklist is written after the import
/// and clears itself. The computer is a <see cref="FakeDependencyProbe"/>; nothing real is probed.
/// </summary>
public class TeamArrivalDependencyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-arrival-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var d in _owned) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new NotSupportedException();
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new NotSupportedException();
    }

    private sealed record Target(BusEngine Engine, RpcDispatcher Rpc, FakeDependencyProbe Probe);

    private async Task<(BusEngine Engine, TempDb Db)> NewEngine(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
        _owned.Add(db);
        _owned.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        await engine.StartAsync(Ct);
        return (engine, db);
    }

    /// <summary>Team Alpha (a Manager and Ada) exported on a source computer.</summary>
    private async Task<string> ExportAlpha()
    {
        var (source, _) = await NewEngine("source");
        var id = await source.CreateTeamAsync("Alpha", ct: Ct);
        await source.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var file = Path.Combine(_dir, "alpha.zip");
        await source.ExportTeamAsync(id, file, Ct);
        return file;
    }

    private async Task<Target> NewTarget()
    {
        var (engine, db) = await NewEngine("target");
        var probe = new FakeDependencyProbe();
        engine.DependencyProbe = probe;
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new Yawble.Core.Policy.PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        return new Target(engine, new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui), probe);
    }

    /// <summary>The agent CLIs the package's members use (what the fake computer lacks until a test installs them).</summary>
    private static List<string> ClisOf(string file) =>
        [.. TeamPackageImport.NeedsOfFile(file).Needs.Agents.Select(a => a.Cli).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static void InstallAndSignIn(FakeDependencyProbe probe, IEnumerable<string> clis)
    {
        foreach (var cli in clis) { probe.InstalledClis.Add(cli); probe.SignedInClis.Add(cli); }
    }

    private static async Task<JsonObject> Preview(Target t, string file) =>
        (await t.Rpc.DispatchAsync("teams.importPreview", new JsonObject { ["path"] = file }, Ct))!.AsObject();

    [Fact]
    public async Task ImportPreview_ListsWhatIsMissing_AndAskingAgainChecksAgain()
    {
        var file = await ExportAlpha();
        var clis = ClisOf(file);
        Assert.NotEmpty(clis);
        var t = await NewTarget();

        var dependencies = (await Preview(t, file))["dependencies"]!.AsObject();
        Assert.Equal(["ready", "missing"], dependencies.Select(p => p.Key));
        Assert.False(dependencies["ready"]!.GetValue<bool>());
        var missing = dependencies["missing"]!.AsArray();
        Assert.All(missing, m => Assert.Equal(["kind", "name", "fix"], m!.AsObject().Select(p => p.Key)));
        Assert.Equal(clis.Order(StringComparer.OrdinalIgnoreCase), missing.Select(m => m!["name"]!.GetValue<string>()).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(missing, m => Assert.Equal(TeamDependencyCheck.Cli, m!["kind"]!.GetValue<string>()));
        Assert.Contains("install the", missing[0]!["fix"]!.GetValue<string>());

        // Check again: the same preview asked again sees what was installed since.
        InstallAndSignIn(t.Probe, clis);
        var again = (await Preview(t, file))["dependencies"]!.AsObject();
        Assert.True(again["ready"]!.GetValue<bool>());
        Assert.Empty(again["missing"]!.AsArray());
    }

    [Fact]
    public async Task ImportPreview_AnswersLinks_AnEmptyListForANewFile_AndStartsNothing()
    {
        var file = await ExportAlpha();
        var t = await NewTarget();

        var json = await Preview(t, file);
        Assert.Empty(json["links"]!.AsArray());
        Assert.False(json["linksOld"]!.GetValue<bool>());
        Assert.All(json["dependencies"]!["missing"]!.AsArray(), m => Assert.Null(m!["linkKey"]));
    }

    [Fact]
    public async Task ImportStartAndApply_AreRefusedWhileSomethingIsMissing_AndNothingStarts()
    {
        var file = await ExportAlpha();
        var t = await NewTarget();

        foreach (var method in new[] { "teams.importStart", "teams.importApply" })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => t.Rpc.DispatchAsync(method, new JsonObject { ["path"] = file }, Ct));
            Assert.Equal("dependencies_missing", e.Code);
            Assert.StartsWith("This computer is missing what the team needs (", e.Message);
            Assert.EndsWith("Fix it and check again, or go ahead anyway.", e.Message);
            var refusedFalse = await Assert.ThrowsAsync<RpcException>(() => t.Rpc.DispatchAsync(method, new JsonObject { ["path"] = file, ["goAheadAnyway"] = false }, Ct));
            Assert.Equal("dependencies_missing", refusedFalse.Code);
        }
        Assert.Empty(t.Engine.BackgroundOps.List());
        Assert.Empty(await t.Engine.TeamsAsync(Ct));
    }

    [Fact]
    public async Task ImportApply_WithGoAheadAnyway_Imports_AndTheChecklistListsWhatIsMissing_UntilItIsDone()
    {
        var file = await ExportAlpha();
        var clis = ClisOf(file);
        var t = await NewTarget();

        await t.Rpc.DispatchAsync("teams.importApply", new JsonObject { ["path"] = file, ["goAheadAnyway"] = true }, Ct);
        var team = Assert.Single(await t.Engine.TeamsAsync(Ct));
        var items = await t.Engine.ReadyChecklistAsync(team.Id, Ct);
        Assert.Equal(clis.Order(StringComparer.OrdinalIgnoreCase), items.Select(i => i.Name).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(items, i => Assert.Equal(TeamReadyChecklist.CliMissing, i.Kind));

        // The item clears itself once the probe finds the CLI.
        foreach (var cli in clis) t.Probe.InstalledClis.Add(cli);
        Assert.Empty(await t.Engine.ReadyChecklistAsync(team.Id, Ct));
    }

    [Fact]
    public async Task ImportStart_WhenNothingIsMissing_StartsWithoutTheFlag_AndWritesAnEmptyChecklist()
    {
        var file = await ExportAlpha();
        var t = await NewTarget();
        InstallAndSignIn(t.Probe, ClisOf(file));

        var opId = (await t.Rpc.DispatchAsync("teams.importStart", new JsonObject { ["path"] = file }, Ct))!["opId"]!.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(opId));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (t.Engine.BackgroundOps.List().Single().State == "running" && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
        Assert.Equal("done", t.Engine.BackgroundOps.List().Single().State);
        var team = Assert.Single(await t.Engine.TeamsAsync(Ct));
        Assert.Empty(await t.Engine.ReadyChecklistAsync(team.Id, Ct));
        Assert.Empty(t.Engine.ReadyChecklist.Stored(team.Id));
    }

    [Fact]
    public async Task WithoutAProbe_NothingIsChecked_AndNoChecklistIsWritten()
    {
        var file = await ExportAlpha();
        var t = await NewTarget();
        t.Engine.DependencyProbe = null;

        var dependencies = (await Preview(t, file))["dependencies"]!.AsObject();
        Assert.True(dependencies["ready"]!.GetValue<bool>());
        var result = await t.Engine.ImportTeamAsync(file, null, Ct);
        Assert.Empty(t.Engine.ReadyChecklist.Stored(result.TeamId));
    }

    [Fact]
    public void ForArrival_TheTeamsOwnRepositoryIsMain_AnAddedOneByItsName_AndAFolderThatExistsHereMaps()
    {
        var probe = new FakeDependencyProbe().WithProgram("git", "/usr/bin/git");
        var here = Directory.CreateDirectory(Path.Combine(_dir, "data")).FullName;
        var gone = Path.Combine(_dir, "not-here");
        var needs = new TeamNeeds
        {
            Programs =
            [
                new TeamProgramNeed { Name = "build", Program = "git", Repo = "main" },
                new TeamProgramNeed { Name = "tools", Program = "git", Repo = "tools" },
                new TeamProgramNeed { Name = "lost", Program = "git", Repo = "docs" },
            ],
            Folders = [new TeamFolderNeed { Binding = here, SourcePath = here }, new TeamFolderNeed { Binding = gone, SourcePath = gone }],
        };
        var result = TeamDependencyCheck.ForArrival(needs, probe,
            [new PackageRepoInfo("repo", "team", null), new PackageRepoInfo("tools", "extra", null)]);
        Assert.Equal([(TeamDependencyCheck.Repo, "docs"), (TeamDependencyCheck.Binding, gone)], result.Missing.Select(m => (m.Kind, m.Name)));
    }
}
