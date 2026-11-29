using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script run's heavyWork from the run's own gateway down to the app's heavy-work lease: the real runner, the real
/// calls and the real bus engine's lease; a fake launcher stands in for the Node.js process and makes the module's
/// calls. No Node.js, no sandbox, no build.
/// </summary>
public sealed class ScriptHeavyWorkTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly Launcher _launcher = new();
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptFolders _folders = null!;
    private ScriptRunner _runner = null!;
    private long _team;

    public async ValueTask InitializeAsync()
    {
        _bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        _team = await _bus.CreateTeamAsync("Ops", ct: Ct);
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        _folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = new ScriptRunner(_store, _folders, _launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"))
        {
            Calls = new ScriptCalls(new BusScriptTells(_bus), _store, null, _ => null, () => true, _ => []) { HeavyWork = new BusScriptHeavyWork(_bus) },
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<ScriptUse> Script(string name)
    {
        var key = ScriptFolders.KeyFrom(name);
        var member = await _bus.AddScriptMemberAsync(_team, name, Ct);
        await _folders.CreateAsync(key, ScriptManifest.New(name, ""), "// " + name + "\n", Ct);
        var row = ScriptTestKit.Enabled(_store, _team, key, name, "", member.Id);
        _store.Saved(row.ScriptId, await _folders.SaveAsync(key, new ScriptSaver("person", "test"), Ct));
        return _store.Use(row.Id)!;
    }

    /// <summary>One call of the module, as it makes it: the request, then call.poll until the call is done.</summary>
    private static async Task<JsonNode?> Module(LaunchRequest request, string method, JsonObject? args = null)
    {
        async Task<JsonNode> Rpc(string m, JsonObject? p)
        {
            var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = m, ["params"] = p }.ToJsonString();
            var reply = JsonNode.Parse((await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes(body), Ct)).Json!)!;
            if (reply["error"] is { } error) throw new InvalidOperationException(error["message"]!.GetValue<string>());
            return reply["result"]!;
        }
        var r = await Rpc(method, args);
        while (r["pending"] is { } pending) r = await Rpc("call.poll", new JsonObject { ["id"] = pending.GetValue<string>() });
        return r["value"];
    }

    private async Task<string[]> Holders() => [.. (await _bus.LeaseSnapshotAsync(Ct)).Holders.Select(h => $"{h.Member}: {h.What}")];

    private async Task<string[]> Queue() => [.. (await _bus.LeaseSnapshotAsync(Ct)).Queue.Select(h => h.Member)];

    [Fact]
    public async Task TheLeaseIsHeldWhileTheWorkGoes_AndGivenBackWhenItEnds_WhileTheRunGoesOn()
    {
        var script = await Script("BuildCheck");
        string[] during = [], after = [];
        _launcher.Run = async (request, _) =>
        {
            await Module(request, "heavyWork.begin", new JsonObject { ["what"] = "full build" });
            during = await Holders();
            await Module(request, "heavyWork.end");
            after = await Holders();
            return Launcher.Done(RunEnd.Completed);
        };

        var start = _runner.Start(script.Id, "person", null);
        await _runner.WhenIdleAsync();

        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(start.RunId!.Value)!.Status);
        Assert.Equal(["BuildCheck: full build"], during);
        Assert.Empty(after);
    }

    [Theory]
    [InlineData(RunEnd.Completed, ScriptRunStatus.Succeeded)]
    [InlineData(RunEnd.Failed, ScriptRunStatus.Failed)]
    [InlineData(RunEnd.Interrupted, ScriptRunStatus.Interrupted)]
    public async Task ARunThatEndsWithTheLeaseHeld_GivesItBack_HoweverItEnded(RunEnd end, string status)
    {
        var script = await Script("BuildCheck");
        string[] during = [];
        _launcher.Run = async (request, _) =>
        {
            // The work threw or the process died: no heavyWork.end comes.
            await Module(request, "heavyWork.begin");
            during = await Holders();
            return Launcher.Done(end, end == RunEnd.Completed ? 0 : 1);
        };

        var start = _runner.Start(script.Id, "person", null);
        await _runner.WhenIdleAsync();

        Assert.Equal(status, _store.Run(start.RunId!.Value)!.Status);
        Assert.Equal(["BuildCheck: the script BuildCheck"], during);
        await Wait.UntilAsync(async () => (await Holders()).Length == 0, "the lease to be given back");
    }

    [Fact]
    public async Task AStoppedRun_GivesTheLeaseBack_AndTheNextInLineGetsIt()
    {
        var build = await Script("BuildCheck");
        var report = await Script("WeeklyReport");
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportHeld = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reportMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launcher.Run = async (request, ct) =>
        {
            if (request.Member == "BuildCheck")
            {
                await Module(request, "heavyWork.begin", new JsonObject { ["what"] = "build" });
                holding.SetResult();
                await Task.Delay(Timeout.Infinite, ct); // a build that never ends
                return Launcher.Done(RunEnd.Completed);
            }
            await Module(request, "heavyWork.begin", new JsonObject { ["what"] = "charts" });
            reportHeld.SetResult(await Holders());
            await reportMayEnd.Task;
            return Launcher.Done(RunEnd.Completed);
        };

        var first = _runner.Start(build.Id, "person", null);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var second = _runner.Start(report.Id, "person", null);
        await Wait.UntilAsync(async () => (await Queue()).Length == 1, "the second run to wait for the lease");
        Assert.Equal(["BuildCheck: build"], await Holders());
        Assert.Equal(["WeeklyReport"], await Queue());
        await Wait.UntilAsync(() => _store.Run(second.RunId!.Value)!.Log.Contains("[yawble] waiting for the heavy-work lease (position 1)"), "the wait to be in the log");

        Assert.True(_runner.Stop(first.RunId!.Value));

        Assert.Equal(["WeeklyReport: charts"], await reportHeld.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct));
        Assert.Empty(await Queue());
        reportMayEnd.SetResult();
        await _runner.WhenIdleAsync();
        Assert.Equal(ScriptRunStatus.Stopped, _store.Run(first.RunId.Value)!.Status);
        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(second.RunId!.Value)!.Status);
        await Wait.UntilAsync(async () => (await Holders()).Length == 0, "the lease to be given back");
    }

    [Fact]
    public async Task ARunStoppedWhileItWaitsForTheLease_LeavesTheQueue()
    {
        var build = await Script("BuildCheck");
        var report = await Script("WeeklyReport");
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var buildMayEnd = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _launcher.Run = async (request, ct) =>
        {
            // A process that is stopped while its call waits ends there.
            try { await Module(request, "heavyWork.begin"); }
            catch (InvalidOperationException) when (ct.IsCancellationRequested) { ct.ThrowIfCancellationRequested(); }
            if (request.Member == "BuildCheck")
            {
                holding.SetResult();
                await buildMayEnd.Task;
            }
            return Launcher.Done(RunEnd.Completed);
        };
        _runner.Start(build.Id, "person", null);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        var waiting = _runner.Start(report.Id, "person", null);
        await Wait.UntilAsync(async () => (await Queue()).Length == 1, "the second run to wait for the lease");

        Assert.True(_runner.Stop(waiting.RunId!.Value));

        await Wait.UntilAsync(async () => (await Queue()).Length == 0, "the stopped run to leave the queue");
        Assert.Equal(["BuildCheck: the script BuildCheck"], await Holders());
        buildMayEnd.SetResult();
        await _runner.WhenIdleAsync();
        Assert.Equal(ScriptRunStatus.Stopped, _store.Run(waiting.RunId.Value)!.Status);
    }

    [Fact]
    public async Task ATestRun_TakesNoLease_AndDoesNotWaitForOne()
    {
        var script = await Script("BuildCheck");
        var agent = await _bus.AddScriptMemberAsync(_team, "OtherHolder", Ct);
        // The lease is taken by someone else: a live run would wait.
        await _bus.ScriptLeaseAcquireAsync(new MemberRef(agent.Id, _team, "Ops", "OtherHolder", MemberRole.Member), 9000, "someone's build", ct: Ct);
        string[] during = [], queued = ["?"];
        _launcher.Run = async (request, _) =>
        {
            await Module(request, "heavyWork.begin", new JsonObject { ["what"] = "full build" });
            (during, queued) = (await Holders(), await Queue());
            await Module(request, "heavyWork.end");
            return Launcher.Done(RunEnd.Completed);
        };

        var start = _runner.Start(script.Id, "test", null, new ScriptRunOptions(Test: true));
        await _runner.WhenIdleAsync();

        Assert.Equal(ScriptRunStatus.Succeeded, _store.Run(start.RunId!.Value)!.Status);
        Assert.Equal(["OtherHolder: someone's build"], during);
        Assert.Empty(queued);
        Assert.DoesNotContain("heavy-work lease", _store.Run(start.RunId.Value)!.Log);
    }

    private sealed class Launcher : IScriptLauncher
    {
        public Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> Run { get; set; } = (_, _) => Task.FromResult(Done(RunEnd.Completed));

        public static LaunchOutcome Done(RunEnd end, int? exit = 0) =>
            new("r-test", end, null, exit is null ? null : new SupervisedExit(end, exit, false, TimeSpan.Zero, null, false), []);

        public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct) => Run(request, ct);

        public bool Stop(string runKey) => false;
    }
}
