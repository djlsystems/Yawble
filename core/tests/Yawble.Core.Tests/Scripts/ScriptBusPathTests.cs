using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Triggers;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script through the real bus, wired as the app wires it: a trigger aimed at the script's member starts a run with
/// the fire as its trigger and makes no deliverable; a tell to the member runs the script with the tell's text. A
/// temporary database, a scripted agent runner and a fake launcher: no Node.js, no sandbox.
/// </summary>
public sealed class ScriptBusPathTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly TempDb _db = new();
    private readonly List<JsonNode> _triggers = [];
    private BusEngine _bus = null!;
    private ScriptStore _store = null!;
    private ScriptRunner _runner = null!;
    private ScriptsRpc _rpc = null!;
    private long _team;

    public async ValueTask InitializeAsync()
    {
        ScriptRunner? runner = null;
        // As Program.cs: the bus's runner hands a script member's run to the script runner, an agent's to the launcher.
        _bus = new BusEngine(_db.OpenStore(), new WorkflowDispatchRunner(new ScriptedRunner(), () => new MemberRuns(() => null, () => runner)),
            new BusOptions { IdleOffer = false, SafetyPoll = TimeSpan.FromMilliseconds(50) });
        _store = new ScriptStore(_db.ConnectionString);
        var folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = runner = new ScriptRunner(_store, folders, new Launcher(_triggers), new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _bus.WorkflowMembers = new MemberHosts(() => null, () => runner);
        _rpc = new ScriptsRpc(_bus, _store, folders, _runner, null, (_, _) => true);
        await _bus.StartAsync();
        _team = await _bus.CreateTeamAsync("Photos", ct: Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _runner.StopAsync();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private async Task<ScriptRow> SavedScript()
    {
        var id = (await _rpc.DispatchAsync("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = "Logger" }, Ct))!["id"]!.GetValue<long>();
        await _rpc.DispatchAsync("scripts.save", new JsonObject { ["id"] = id }, Ct);
        return _store.Get(id)!;
    }

    [Fact]
    public async Task ATriggerAimedAtAScriptsMember_StartsARunWithTheFire_AndMakesNoDeliverable()
    {
        var script = await SavedScript();
        var messagesBefore = _db.OpenStore().AllMessages().Count;
        var trigger = await _bus.SaveTriggerAsync(new TriggerDraft(null, script.MemberId, "poll", new TriggerSchedule(TriggerKinds.Every, 60, null, null, null), "", true, true), Ct);

        var fire = await _bus.RunTriggerNowAsync(trigger.Id, Ct);
        await _runner.WhenIdleAsync();

        Assert.Equal("fired", fire.Outcome);
        var run = _store.Run(fire.WorkflowRunId!.Value)!;
        Assert.Equal((ScriptRunStatus.Succeeded, "trigger:" + trigger.Id, script.SavedCommit), (run.Status, run.StartedBy, run.Commit));
        var seen = Assert.Single(_triggers);
        Assert.Equal(("every", trigger.Id.ToString()), (seen["kind"]!.GetValue<string>(), seen["triggerId"]!.GetValue<string>()));
        Assert.Equal(messagesBefore, _db.OpenStore().AllMessages().Count); // nothing was published: no deliverable, nobody woken
    }

    [Fact]
    public async Task ATellToAScriptsMember_RunsTheScriptWithTheTellsText()
    {
        var script = await SavedScript();
        await _bus.PersonTellAsync("Photos", script.Member, "Log the photos from today.", ct: Ct);
        await Wait.UntilAsync(() => _store.Runs(script.Id, 5).Any(r => r.Status == ScriptRunStatus.Succeeded), "the script's run to end");

        var run = _store.Runs(script.Id, 5).Single();
        Assert.Equal("tell", run.StartedBy);
        var seen = Assert.Single(_triggers);
        Assert.Equal("tell", seen["kind"]!.GetValue<string>());
        Assert.Contains("Log the photos from today.", seen["text"]!.GetValue<string>());
    }

    /// <summary>Stands in for the sandbox: asks the run for its trigger, as the Yawble module does, and ends well.</summary>
    private sealed class Launcher(List<JsonNode> triggers) : IScriptLauncher
    {
        public async Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
        {
            var reply = await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"run.start","params":{}}"""), ct);
            lock (triggers) triggers.Add(JsonNode.Parse(reply.Json!)!["result"]!["trigger"]!.DeepClone());
            return new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []);
        }

        public bool Stop(string runKey) => false;
    }
}
