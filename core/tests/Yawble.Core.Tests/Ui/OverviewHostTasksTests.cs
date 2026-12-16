using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Scripts;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Scripts;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// app.overview's hostTasks: the host task runs running now, oldest first, each with its task, team, run, start and the
/// script whose run waits on it. The runs are rows the store writes as the service does; no program starts.
/// </summary>
public class OverviewHostTasksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public Clock Clock { get; } = new(new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero));
        public BusEngine Engine { get; private set; } = null!;
        public HostTaskService? Tasks { get; private set; }
        public UiRpc Ui { get; private set; } = null!;
        public long TeamId { get; private set; }
        public int RunsChanged;

        /// <param name="hostTasks">Whether this computer has host tasks (a core with no repositories has none).</param>
        /// <param name="taskDb">The database the host task store reads; null: the rig's own.</param>
        public static async Task<Rig> CreateAsync(bool hostTasks = true, string? taskDb = null)
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(rig.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
            rig.TeamId = await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            if (hostTasks)
            {
                rig.Tasks = new HostTaskService(taskDb ?? rig.Db.ConnectionString, new HostGit(Path.Combine(rig.Db.Dir, "empty.gitconfig")),
                    (_, _) => null, _ => rig.Db.Dir, _ => Task.CompletedTask, clock: rig.Clock);
                rig.Tasks.Store.RunsChanged = () => Interlocked.Increment(ref rig.RunsChanged);
                rig.Engine.Integrations = new IntegrationService(rig.Db.ConnectionString, rig.Engine) { HostTasks = new HostTaskRpc(rig.Tasks, _ => ["main"]) };
            }
            var terminals = new TerminalHub(new AppEvents());
            rig.Ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(rig.Db.Dir, rig.Db.Dir, rig.Db.Dir), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            return rig;
        }

        /// <summary>Starts a run of the team's task as the service records one (the task is made the first time).</summary>
        public long Start(string task, string requestedBy = "Beta/Manager")
        {
            var store = Tasks!.Store;
            var t = store.Task(TeamId, task) ?? store.Save(TeamId, HostTaskDef.Make(task, "stand-in"), "person");
            return store.InsertRun(t, Db.Dir, null, requestedBy, "abc123", "dh", "fh", "stand-in", null, null);
        }

        public void End(long runId) => Tasks!.Store.FinishRun(runId, "done", 0, false, null, 0, false, null, null, null, null);

        public async Task<JsonArray> HostTasksAsync()
        {
            var overview = (await Ui.DispatchAsync("app.overview", null, Ct))!;
            return overview["hostTasks"]!.AsArray();
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task ARunningHostTask_IsListed_WithItsTaskTeamRunAndStart_AndGoesWhenItEnds()
    {
        await using var rig = await Rig.CreateAsync();
        Assert.Empty(await rig.HostTasksAsync());

        var run = rig.Start("release-mac");
        Assert.Equal(1, rig.RunsChanged); // overview.changed: the window reads again

        var listed = Assert.Single(await rig.HostTasksAsync())!;
        Assert.Equal("release-mac", listed["task"]!.GetValue<string>());
        Assert.Equal("Beta", listed["team"]!.GetValue<string>());
        Assert.Equal((await rig.Engine.TeamKeysAsync(Ct)).Single(k => k.TeamId == rig.TeamId).Uid, listed["teamId"]!.GetValue<string>());
        Assert.Equal(run, WireId.Number(listed["runId"]));
        Assert.Equal("2026-12-05T09:00:00.0000000Z", listed["startedAt"]!.GetValue<string>());
        Assert.Null(listed["script"]);
        Assert.Equal(["task", "team", "teamId", "runId", "startedAt", "script", "state", "values", "requestedBy", "member", "deliverable", "waitsFor", "coveredBy", "coverNote"],
            listed.AsObject().Select(p => p.Key).ToArray());
        Assert.Equal("running", listed["state"]!.GetValue<string>());
        Assert.Equal("Beta/Manager", listed["requestedBy"]!.GetValue<string>());
        Assert.Equal("Manager", listed["member"]!.GetValue<string>());
        Assert.Null(listed["coveredBy"]); // an ordinary run: nothing covers it
        Assert.Null(listed["coverNote"]);

        rig.End(run);
        Assert.Equal(2, rig.RunsChanged);
        Assert.Empty(await rig.HostTasksAsync());
    }

    [Fact]
    public async Task TwoRunning_AreListedOldestFirst()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Clock.Now = rig.Clock.Now.AddMinutes(5);
        var later = rig.Start("release-linux");
        rig.Clock.Now = rig.Clock.Now.AddMinutes(-10); // a run recorded later that started earlier still comes first
        var earlier = rig.Start("release-mac");

        var listed = await rig.HostTasksAsync();
        Assert.Equal([earlier, later], listed.Select(n => WireId.Number(n!["runId"])).ToArray());
        Assert.Equal(["release-mac", "release-linux"], listed.Select(n => n!["task"]!.GetValue<string>()).ToArray());
    }

    [Fact]
    public async Task RunsMarkedCutOffAtStart_LeaveTheList_AndSayItChanged()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Start("release-mac");
        rig.RunsChanged = 0;

        Assert.Equal(1, rig.Tasks!.Store.MarkInterrupted());
        Assert.Equal(1, rig.RunsChanged);
        Assert.Empty(await rig.HostTasksAsync());

        Assert.Equal(0, rig.Tasks.Store.MarkInterrupted());
        Assert.Equal(1, rig.RunsChanged); // nothing was running: no event
    }

    [Fact]
    public async Task NoHostTaskService_ListsNone()
    {
        await using var rig = await Rig.CreateAsync(hostTasks: false);
        Assert.Empty(await rig.HostTasksAsync());
    }

    [Fact]
    public async Task ADatabaseThatCannotBeRead_SendsHostTasksNull_NotNone_AndTheOverviewStillAnswers()
    {
        await using var rig = await Rig.CreateAsync(taskDb: $"Data Source={Path.Combine(TestTemp.Root, $"no-tables-{Guid.NewGuid():N}.db")};Pooling=False");
        var overview = (await rig.Ui.DispatchAsync("app.overview", null, Ct))!.AsObject();
        Assert.True(overview.ContainsKey("hostTasks")); // unknown, not "none running"
        Assert.Null(overview["hostTasks"]);
        Assert.Contains("\"hostTasks\":null", overview.ToJsonString());
        Assert.Single(overview["teams"]!.AsArray());
    }

    [Fact]
    public async Task ARunAScriptAskedFor_NamesTheScript_WhileTheScriptRunWaits()
    {
        await using var rig = await Rig.CreateAsync();
        var scripts = new ScriptStore(rig.Db.ConnectionString);
        var script = scripts.Add("release-watcher", "Release watcher", "watches releases");
        var use = scripts.Enable(script.Id, rig.TeamId, ScriptTestKit.Member(rig.Db, rig.TeamId, "Watcher"));
        var scriptRun = scripts.StartRun(use.Id, "person", null, null, test: false, working: false);

        var byScript = rig.Start("release-mac", HostTaskScriptRuns.Requester(use));
        var byAgent = rig.Start("release-linux", "Beta/Manager");

        var listed = await rig.HostTasksAsync();
        Assert.Equal("Release watcher", listed.Single(n => WireId.Number(n!["runId"]) == byScript)!["script"]!.GetValue<string>());
        Assert.Null(listed.Single(n => WireId.Number(n!["runId"]) == byAgent)!["script"]);

        // The script run ended (stopped): nothing waits on the task run any more, which runs on to its end.
        scripts.EndRun(scriptRun, ScriptRunStatus.Stopped, null, "stopped by the person");
        listed = await rig.HostTasksAsync();
        Assert.Equal(2, listed.Count);
        Assert.All(listed, n => Assert.Null(n!["script"]));
    }
}
