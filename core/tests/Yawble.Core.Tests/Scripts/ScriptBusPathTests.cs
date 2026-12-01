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
    /// <summary>While set, a script's run does not end until it is completed.</summary>
    private TaskCompletionSource? _hold;

    public async ValueTask InitializeAsync()
    {
        ScriptRunner? runner = null;
        // As Hosting/CoreServices.cs: the bus's runner hands a script member's run to the script runner, an agent's to the launcher.
        _bus = new BusEngine(_db.OpenStore(), new ScriptDispatchRunner(new ScriptedRunner(), () => runner),
            new BusOptions { IdleOffer = false, SafetyPoll = TimeSpan.FromMilliseconds(50) });
        _store = new ScriptStore(_db.ConnectionString);
        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        var folders = new ScriptFolders(Path.Combine(_db.Dir, "scripts"), new HostGit(Path.Combine(_db.Dir, "gitconfig-empty")));
        _runner = runner = new ScriptRunner(_store, folders, new Launcher(_triggers, () => _hold?.Task ?? Task.CompletedTask), new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(_db.Dir, "exports"));
        _bus.ScriptMembers = runner;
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

    private async Task<ScriptUse> SavedScript()
    {
        var id = (await _rpc.DispatchAsync("scripts.create", new JsonObject { ["teamId"] = _team, ["name"] = "Logger" }, Ct))!["id"]!.GetValue<long>();
        await _rpc.DispatchAsync("scripts.save", new JsonObject { ["id"] = id }, Ct);
        return _store.UsesOf(id).Single();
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
        var run = _store.Run(fire.ScriptRunId!.Value)!;
        Assert.Equal((ScriptRunStatus.Succeeded, "trigger:" + trigger.Id, script.SavedCommit), (run.Status, run.StartedBy, run.Commit));
        var seen = Assert.Single(_triggers);
        Assert.Equal(("every", trigger.Id.ToString()), (seen["kind"]!.GetValue<string>(), seen["triggerId"]!.GetValue<string>()));
        Assert.Equal(messagesBefore, _db.OpenStore().AllMessages().Count); // nothing was published: no deliverable, nobody woken
    }

    [Fact]
    public async Task AScriptIsCountedAsAScript_NotAsAnAgent_InTheTeamList_TheConciergesWords_AndTheOrgSummary()
    {
        var before = Assert.Single(await _bus.TeamsAsync(Ct));
        Assert.Equal(0, before.Scripts);
        Assert.DoesNotContain("script", before.MembersText);

        var script = await SavedScript();

        var team = Assert.Single(await _bus.TeamsAsync(Ct));
        Assert.Equal((before.Members, 1), (team.Members, team.Scripts)); // the script's member is not one more agent
        Assert.Equal($"{before.Members} agent{(before.Members == 1 ? "" : "s")} and 1 script", team.MembersText);
        Assert.Contains(script.MemberId, await _bus.ScriptMemberIdsAsync(Ct));

        var now = DateTimeOffset.UtcNow;
        var facts = await new Yawble.Core.Link.AppOrgSummarySource(_bus, null, null, null, null, null, () => null, now).ReadAsync(Ct);
        var org = Assert.Single(facts.Teams);
        Assert.Equal((before.Members, 1), (org.Agents.Count, org.Scripts));
        Assert.DoesNotContain(org.Agents, a => a.Member == "Logger");
        var wire = Assert.Single(Yawble.Core.Link.OrgSummary.Build(facts, now)["teams"]!.AsArray())!;
        Assert.Equal(1, wire["scripts"]!.GetValue<int>());
        Assert.Equal(before.Members, wire["agents"]!["total"]!.GetValue<int>());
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

    [Fact]
    public async Task AScriptsRunATellStarted_HoldsARunSlot_AndIsCountedAsAScriptsRun_NotAnAgents()
    {
        var script = await SavedScript();
        Assert.Equal((0, 0), ((await _bus.RunSlotsAsync(Ct)).Running, (await _bus.RunSlotsAsync(Ct)).Scripts));
        _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await _bus.PersonTellAsync("Photos", script.Member, "Log the photos from today.", ct: Ct);
        await Wait.UntilAsync(() => { lock (_triggers) return _triggers.Count == 1; }, "the script's run to start");

        var slots = await _bus.RunSlotsAsync(Ct);
        Assert.Equal((1, 1), (slots.Running, slots.Scripts)); // the slot is held, by a script: no agent runs
        Assert.Equal(1, System.Text.Json.JsonSerializer.SerializeToNode(slots, Yawble.Core.Ipc.RpcDispatcher.Json)!["scripts"]!.GetValue<int>());

        _hold.SetResult();
        await Wait.UntilAsync(() => _store.Runs(script.Id, 5).Any(r => r.Status == ScriptRunStatus.Succeeded), "the script's run to end");
        await Wait.UntilAsync(async () => (await _bus.RunSlotsAsync(Ct)).Running == 0, "the slot to be given back");
        Assert.Equal(0, (await _bus.RunSlotsAsync(Ct)).Scripts);
    }

    /// <summary>Stands in for the sandbox: asks the run for its trigger, as the Yawble module does, and ends well.</summary>
    private sealed class Launcher(List<JsonNode> triggers, Func<Task> hold) : IScriptLauncher
    {
        public async Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
        {
            var reply = await request.Tools!.HandleAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"run.start","params":{}}"""), ct);
            lock (triggers) triggers.Add(JsonNode.Parse(reply.Json!)!["result"]!["trigger"]!.DeepClone());
            await hold().WaitAsync(ct);
            return new LaunchOutcome("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []);
        }

        public bool Stop(string runKey) => false;
    }
}
