using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Teams;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// bus.tellManager's optional deliverableId (adds to an open deliverable, refuses one that is not open, absent roots a new one)
/// and bus.openPath with the entries' path field (inside the team's folders only). Fakes only: a temp database, a recording opener.
/// </summary>
public class TellDeliverableAndOpenPathTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Rig(TempDb Db, BusEngine Engine, UiRpc Ui, RpcDispatcher Rpc, TeamRepos Repos, List<string> Opened, long TeamId);

    private static async Task<Rig> Start()
    {
        var db = new TempDb();
        var repos = new TeamRepos(Path.Combine(db.Dir, "app"), db.ConnectionString);
        var engine = new BusEngine(new BusStore(db.ConnectionString, new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2031, 3, 4, 21, 45, 0, TimeSpan.Zero))),
            new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 4, Repos = repos });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.StartAsync(Ct);
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        var opened = new List<string>();
        ui.PathOpener = (path, _) => { opened.Add(path); return Task.CompletedTask; };
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        return new Rig(db, engine, ui, rpc, repos, opened, (await engine.TeamsAsync(Ct)).Single().Id);
    }

    private static async Task<JsonObject> Call(Rig r, string method, JsonObject args) => (await r.Rpc.DispatchAsync(method, args, Ct))!.AsObject();

    // ------------------------------------------------------------------ bus.tellManager deliverableId

    [Fact]
    public async Task TellManager_WithAnOpenDeliverableId_JoinsThatDeliverable()
    {
        var r = await Start();
        using (r.Db)
        await using (r.Engine)
        {
            var root = await r.Engine.PersonTellAsync("Alpha", "Manager", "first thing", ct: Ct);
            var sent = await Call(r, "bus.tellManager", new JsonObject { ["teamId"] = r.TeamId, ["text"] = "and also this", ["deliverableId"] = root.Seq });
            Assert.Equal(root.Seq, sent["deliverable"]!.GetValue<long>());
            Assert.NotEqual(root.Seq, sent["seq"]!.GetValue<long>());
            Assert.Contains(r.Db.OpenStore().Deliverable(root.Seq), m => m.Seq == sent["seq"]!.GetValue<long>());
        }
    }

    [Fact]
    public async Task TellManager_WithADeliverableIdThatIsNotOpen_IsRefusedByName_AndSendsNothing()
    {
        var r = await Start();
        using (r.Db)
        await using (r.Engine)
        {
            var root = await r.Engine.PersonTellAsync("Alpha", "Manager", "finished thing", ct: Ct);
            await Wait.UntilAsync(() => r.Engine.IsQuiescentAsync(Ct), "quiet");
            await r.Engine.CloseDeliverableAsync("Alpha", root.Seq, "done", Ct);
            await Wait.UntilAsync(() => r.Engine.IsQuiescentAsync(Ct), "quiet");
            var count = r.Db.OpenStore().Deliverable(root.Seq).Count;

            var ended = await Assert.ThrowsAsync<RpcException>(() => Call(r, "bus.tellManager", new JsonObject { ["teamId"] = r.TeamId, ["text"] = "more", ["deliverableId"] = root.Seq }));
            Assert.Equal("deliverable_not_open", ended.Code);
            Assert.Contains(root.Seq.ToString(), ended.Message);
            Assert.Equal(count, r.Db.OpenStore().Deliverable(root.Seq).Count);

            var none = await Assert.ThrowsAsync<RpcException>(() => Call(r, "bus.tellManager", new JsonObject { ["teamId"] = r.TeamId, ["text"] = "more", ["deliverableId"] = 99999 }));
            Assert.Equal("no_such_deliverable", none.Code);
        }
    }

    [Fact]
    public async Task TellManager_WithoutADeliverableId_StillStartsANewDeliverable()
    {
        var r = await Start();
        using (r.Db)
        await using (r.Engine)
        {
            var first = await Call(r, "bus.tellManager", new JsonObject { ["teamId"] = r.TeamId, ["text"] = "one" });
            var second = await Call(r, "bus.tellManager", new JsonObject { ["teamId"] = r.TeamId, ["text"] = "two" });
            Assert.NotEqual(first["deliverable"]!.GetValue<long>(), second["deliverable"]!.GetValue<long>());
            Assert.Equal(second["seq"]!.GetValue<long>(), second["deliverable"]!.GetValue<long>());
        }
    }

    // ------------------------------------------------------------------ the path field

    [Fact]
    public void AnEntrysPath_IsTheFirstFileItNames_NotAWebLink()
    {
        Assert.Equal(@"C:\docs\diff.md", NeedsYouRules.FirstFile(["https://example.com/pr/7", @"C:\docs\diff.md", @"C:\docs\b.md"]));
        Assert.Null(NeedsYouRules.FirstFile(["https://example.com/pr/7"]));
        Assert.Null(NeedsYouRules.FirstFile([]));
    }

    // ------------------------------------------------------------------ bus.openPath

    [Fact]
    public async Task OpenPath_OpensAFileInTheTeamsDocuments_AndAFolderInItsRepo()
    {
        var r = await Start();
        using (r.Db)
        await using (r.Engine)
        {
            var docs = new TeamDocuments(r.Repos).Root("Alpha");
            var report = Path.Combine(docs, "report.md");
            await File.WriteAllTextAsync(report, "hi", Ct);
            var reply = await Call(r, "bus.openPath", new JsonObject { ["teamId"] = r.TeamId, ["path"] = report });
            Assert.True(reply["opened"]!.GetValue<bool>());
            Assert.Equal(report, Assert.Single(r.Opened));

            // A path relative to the documents folder is taken from there.
            await Call(r, "bus.openPath", new JsonObject { ["teamId"] = r.TeamId, ["path"] = "report.md" });
            Assert.Equal(report, r.Opened[1]);

            var repo = r.Repos.DefaultRepoPath("Alpha");
            Directory.CreateDirectory(Path.Combine(repo, "src"));
            await Call(r, "bus.openPath", new JsonObject { ["teamId"] = r.TeamId, ["path"] = Path.Combine(repo, "src") });
            Assert.Equal(Path.Combine(repo, "src"), r.Opened[2]);
        }
    }

    [Fact]
    public async Task OpenPath_RefusesAnythingOutsideTheTeamsFolders_Traversal_Programs_AndMissingFiles()
    {
        var r = await Start();
        using (r.Db)
        await using (r.Engine)
        {
            var docs = new TeamDocuments(r.Repos).Root("Alpha");
            var outside = Path.Combine(r.Db.Dir, "secret.txt");
            await File.WriteAllTextAsync(outside, "x", Ct);
            await File.WriteAllTextAsync(Path.Combine(docs, "run.bat"), "echo", Ct);

            async Task<string> Refused(string path)
            {
                var e = await Assert.ThrowsAsync<RpcException>(() => Call(r, "bus.openPath", new JsonObject { ["teamId"] = r.TeamId, ["path"] = path }));
                return e.Code;
            }

            Assert.Equal("bad_path", await Refused(outside));
            Assert.Equal("bad_path", await Refused(Path.Combine(docs, "..", "..", "secret.txt")));
            Assert.Equal("bad_path", await Refused("../../secret.txt"));
            Assert.Equal("bad_path", await Refused(docs)); // the folder itself is not a thing to open
            Assert.Equal("bad_path", await Refused("   "));
            Assert.Equal("bad_path", await Refused(@"\\server\share\file.txt"));
            Assert.Equal("not_found", await Refused(Path.Combine(docs, "missing.md")));
            Assert.Equal("not_allowed", await Refused(Path.Combine(docs, "run.bat")));
            Assert.Empty(r.Opened);
        }
    }

    [Fact]
    public async Task OpenPath_RefusesAPathThroughALink()
    {
        if (!OperatingSystem.IsWindows()) return;
        var r = await Start();
        using (r.Db)
        await using (r.Engine)
        {
            var docs = new TeamDocuments(r.Repos).Root("Alpha");
            var target = Path.Combine(r.Db.Dir, "elsewhere");
            Directory.CreateDirectory(target);
            await File.WriteAllTextAsync(Path.Combine(target, "a.txt"), "x", Ct);
            var link = Path.Combine(docs, "link");
            try { Directory.CreateSymbolicLink(link, target); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; } // no right to make a link here
            var ex = await Assert.ThrowsAsync<RpcException>(() => Call(r, "bus.openPath", new JsonObject { ["teamId"] = r.TeamId, ["path"] = Path.Combine(link, "a.txt") }));
            Assert.Equal("bad_path", ex.Code);
        }
    }
}
