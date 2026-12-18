using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Ui;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>teams.importApply answers the imported team by its uid, over a package a source computer exported. Fakes only.</summary>
public class ImportApplyUidTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-importuid-").FullName;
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

    private (BusEngine Engine, TempDb Db) NewEngine(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
        _owned.Add(db);
        _owned.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return (engine, db);
    }

    [Fact]
    public async Task ImportApply_AnswersTheImportedTeamByItsUid_NotItsNumber()
    {
        var (source, _) = NewEngine("source");
        await source.StartAsync(Ct);
        var id = await source.CreateTeamAsync("Alpha", ct: Ct);
        await source.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var file = Path.Combine(_dir, "package.zip");
        await source.ExportTeamAsync(id, file, Ct);

        var (target, db) = NewEngine("target");
        await target.StartAsync(Ct);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(target, new Yawble.Core.Policy.PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, target), terminals, 16_384);
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);

        var answer = (await rpc.DispatchAsync("teams.importApply", new JsonObject { ["path"] = file }, Ct))!.AsObject();

        var imported = (await target.TeamKeysForScreenAsync(Ct)).Single();
        Assert.Equal(imported.Uid, answer["teamId"]!.GetValue<string>());
        Assert.Equal("Alpha", answer["name"]!.GetValue<string>());
        Assert.False(answer["teamId"]!.GetValueKind() == System.Text.Json.JsonValueKind.Number);
    }
}

