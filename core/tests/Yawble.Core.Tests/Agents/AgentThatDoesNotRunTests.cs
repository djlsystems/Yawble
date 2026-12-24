using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Antigravity never runs: every way a run starts is refused with its notice, before anything is written or started, as a
/// final answer (no retry, nobody woken twice), and choosing another agent lets the waiting work go. Grok (unified), which
/// is not offered either, still runs. Fakes only.
/// </summary>
public class AgentThatDoesNotRunTests
{
    private const string Notice = "Yawble does not support Antigravity.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static AgentProfileStore Profiles(TempDb db)
    {
        var store = new AgentProfileStore(db.ConnectionString, new AgentChangeLog(db.ConnectionString));
        NotOfferedAgentTests.OnTheHidden(db, store, "My Agy", "antigravity");
        NotOfferedAgentTests.OnTheHidden(db, store, "My Grok");
        return store;
    }

    private static BusEngine Engine(TempDb db, IAgentRunner runner, AgentProfileStore store) =>
        new(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromSeconds(30), IdleOffer = false }) { AgentResolver = store };

    /// <summary>An instruction that was already waiting for the member (from before its agent stopped running).</summary>
    private static void Queue(TempDb db, string qualified, string text)
    {
        using var side = db.OpenStore();
        var member = side.AllMembers().Single(m => m.Qualified == qualified);
        var sent = side.Append(new NewMessage(MessageTypes.Instruction(member), BatchText.InstructionPayload(text), MessageTypes.PersonSource));
        side.AddPending(member.Qualified, sent.Seq);
    }

    private static int Waiting(TempDb db, string qualified)
    {
        using var side = db.OpenStore();
        return side.Pending(qualified, started: false).Count;
    }

    private static async Task<List<Message>> FailedAsync(BusEngine bus, string qualified) =>
        [.. (await bus.MessagesFromAsync(0, 1000, Ct)).Where(m => m.Type == MessageTypes.Failed && m.Source == qualified)];

    [Fact]
    public void OnlyTheRowsFlagSaysWhoRuns()
    {
        using var db = new TempDb();
        var store = Profiles(db);
        Assert.Equal(Notice, AgentClis.RunRefusal(" Antigravity "));
        Assert.Equal(Notice, AgentCli.Antigravity.RunRefusal());
        Assert.Equal(Notice, store.RunRefusal("my agy"));
        Assert.Equal(Notice, ((IAgentResolver?)null).RunRefusal("antigravity"));
        foreach (var runs in new[] { "grok-unified", "My Grok", "claude", "nope", "", null }) Assert.Null(store.RunRefusal(runs));
        Assert.All(Enum.GetValues<AgentCli>().Where(c => c != AgentCli.Antigravity), c => Assert.Null(c.RunRefusal()));
        Assert.True(AgentClis.IsRunRefusal(FailureClasses.StartFailed, Notice));
        Assert.False(AgentClis.IsRunRefusal(FailureClasses.Failed, Notice));
        Assert.False(AgentClis.IsRunRefusal(FailureClasses.StartFailed, AgentClis.GrokUnifiedNotice));
        Assert.False(AgentClis.IsRunRefusal(FailureClasses.StartFailed, null));
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task AMembersWaitingWork_EndsOnceAsAFinalRefusal_TheManagerIsWokenOnce_AndTheRestGoesWhenAnotherAgentIsChosen(string cli)
    {
        using var db = new TempDb();
        var store = Profiles(db);
        var runner = new ScriptedRunner();
        await using var bus = Engine(db, runner, store);
        await bus.CreateTeamAsync("Alpha", ct: Ct);
        var ada = await bus.AddMemberAsync("Alpha", "Ada", cli, Ct);
        Queue(db, "Alpha/Ada", "first");
        await bus.StartAsync(Ct);
        await Wait.UntilAsync(async () => await bus.IsQuiescentAsync(Ct) && runner.AdmittedNames().Contains("Alpha/Manager"), "the refusal told to the Manager");

        var failed = Assert.Single(await FailedAsync(bus, "Alpha/Ada"));
        Assert.Equal(FailureClasses.StartFailed, Payload.Field(failed, "failureClass"));
        Assert.Equal(Notice, Payload.Field(failed, "reason"));
        Assert.Equal($"Ada cannot start: {Notice} Only the person can choose another agent for it. Do not give Ada a new card until they have.", BatchText.TextOf(failed));

        // What still arrives waits: no second run, no second wake.
        Queue(db, "Alpha/Ada", "second");
        for (var i = 0; i < 3; i++) await bus.PumpPassAsync(Ct);
        Assert.Single(await FailedAsync(bus, "Alpha/Ada"));
        Assert.Equal(["Alpha/Manager"], runner.AdmittedNames()); // the runner is never asked for Ada
        Assert.Equal(1, Waiting(db, "Alpha/Ada"));

        // A new tell is refused with the notice and queues nothing.
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => bus.PersonTellAsync("Alpha", "Ada", "third", ct: Ct));
        Assert.Equal(("not_offered", Notice), (refused.Code, refused.Message));
        Assert.Equal(1, Waiting(db, "Alpha/Ada"));

        // Saving its other fields keeps the agent; another agent lets the waiting work go.
        Assert.Equal(cli, (await bus.UpdateMemberAsync(ada.Id, cli, "a job", "", "default", Ct)).Cli);
        await bus.UpdateMemberAsync(ada.Id, "claude", "a job", "", "default", Ct);
        await bus.PumpPassAsync(Ct);
        await Wait.UntilAsync(async () => await bus.IsQuiescentAsync(Ct) && runner.AdmittedNames().Contains("Alpha/Ada"), "the waiting work ran");
        Assert.Equal(0, Waiting(db, "Alpha/Ada"));
        Assert.Single(await FailedAsync(bus, "Alpha/Ada"));
    }

    [Fact]
    public async Task ACustomAgentsMember_GoesOnOnceItsBaseIsChanged()
    {
        using var db = new TempDb();
        var store = Profiles(db);
        var runner = new ScriptedRunner();
        await using var bus = Engine(db, runner, store);
        await bus.CreateTeamAsync("Alpha", ct: Ct);
        await bus.AddMemberAsync("Alpha", "Ada", "My Agy", Ct);
        await bus.StartAsync(Ct);
        await Assert.ThrowsAsync<BusRefusal>(() => bus.PersonTellAsync("Alpha", "Ada", "x", ct: Ct));
        store.CliInstallFor = id => CliInstall.Missing(TargetOsExtensions.Host, Path.Combine(db.Dir, "bin"), id);
        store.ChangeBase(store.Get("My Agy")!.Id, AgentCli.Claude, null);
        await bus.PersonTellAsync("Alpha", "Ada", "x", ct: Ct);
        await Wait.UntilAsync(() => runner.AdmittedNames().Contains("Alpha/Ada"), "Ada's run");
    }

    [Fact]
    public async Task AManagerOnIt_IsRefusedOnce_AndIsNotWokenAgainByItsMembers()
    {
        using var db = new TempDb();
        var runner = new ScriptedRunner();
        await using var bus = Engine(db, runner, Profiles(db));
        await bus.CreateTeamAsync("Alpha", "Manager", "antigravity", null, Ct);
        await bus.AddMemberAsync("Alpha", "Bo", "claude", Ct);
        Queue(db, "Alpha/Manager", "plan it");
        await bus.StartAsync(Ct);
        await Wait.UntilAsync(async () => (await FailedAsync(bus, "Alpha/Manager")).Count == 1, "the Manager's refusal");
        var told = await Assert.ThrowsAsync<BusRefusal>(() => bus.PersonTellAsync("Alpha", "Manager", "go", ct: Ct));
        Assert.Equal(Notice, told.Message);

        // Bo's run ends: that wakes a Manager, and this one's work waits instead.
        await bus.PersonTellAsync("Alpha", "Bo", "build it", ct: Ct);
        await Wait.UntilAsync(() => Waiting(db, "Alpha/Manager") > 0, "Bo's ended run waits for the Manager");
        for (var i = 0; i < 3; i++) await bus.PumpPassAsync(Ct);
        Assert.Single(await FailedAsync(bus, "Alpha/Manager"));
        Assert.Equal(["Alpha/Bo"], runner.AdmittedNames());
    }

    [Fact]
    public async Task GrokUnified_IsToldAndRuns_AsBefore()
    {
        using var db = new TempDb();
        var runner = new ScriptedRunner();
        await using var bus = Engine(db, runner, Profiles(db));
        await bus.CreateTeamAsync("Alpha", ct: Ct);
        await bus.AddMemberAsync("Alpha", "Ada", "grok-unified", Ct);
        await bus.AddMemberAsync("Alpha", "Bo", "My Grok", Ct);
        await bus.StartAsync(Ct);
        await bus.PersonTellAsync("Alpha", "Ada", "x", ct: Ct);
        await bus.PersonTellAsync("Alpha", "Bo", "x", ct: Ct);
        await Wait.UntilAsync(() => runner.AdmittedNames().Contains("Alpha/Ada") && runner.AdmittedNames().Contains("Alpha/Bo"), "both runs");
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task AMembersTerminal_IsRefused_AndTakesNoSlot(string cli)
    {
        using var db = new TempDb();
        await using var bus = Engine(db, new ScriptedRunner(), Profiles(db));
        await bus.CreateTeamAsync("Alpha", ct: Ct);
        await bus.AddMemberAsync("Alpha", "Ada", cli, Ct);
        await bus.StartAsync(Ct);
        var opened = false;
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => bus.RequestSessionAsync("Alpha", "Ada", _ => { opened = true; return Task.CompletedTask; }, Ct));
        Assert.Equal(("not_offered", Notice), (refused.Code, refused.Message));
        Assert.False(opened);
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task AHireListRowThatNamesIt_IsKept_AndHiresNobody(string cli)
    {
        using var db = new TempDb();
        BusRefusal? byRow = null, byName = null;
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            byRow = await Assert.ThrowsAsync<BusRefusal>(() => run.Engine.HireAsync(run, null, null, null, ct, "Developer"));
            byName = await Assert.ThrowsAsync<BusRefusal>(() => run.Engine.HireAsync(run, null, cli, null, ct, "Tester"));
            return RunResult.Ok;
        });
        await using var bus = Engine(db, runner, Profiles(db));
        var team = await bus.CreateTeamAsync("Alpha", ct: Ct);
        await bus.SetHireListAsync(team, [new HireListRow("Developer", cli, null), new HireListRow("Tester", "claude", null)], Ct);
        await bus.StartAsync(Ct);
        await bus.PersonTellAsync("Alpha", "Manager", "hire", ct: Ct);
        await Wait.UntilAsync(() => byName is not null, "both hires refused");
        Assert.Equal(("not_offered", Notice), (byRow!.Code, byRow.Message));
        Assert.Equal(("not_offered", Notice), (byName!.Code, byName.Message));
        using var side = db.OpenStore();
        Assert.Equal(["Manager"], side.AllMembers().Select(m => m.Name));
        Assert.Equal(cli, side.HireList(team).Single(r => r.Role == "Developer").Agent);
    }

    [Fact]
    public async Task TheLauncherRefusesEveryKindOfRun_BeforeAnythingIsLookedForOrStarted()
    {
        var clis = new FakeCliDetector();
        await using var kit = await LaunchKit.StartAsync(clis: clis);
        var custom = new LaunchMember(0, "_concierge", "c-1", AgentCli.Antigravity, Agent: "My Agy", Custom: new ArgvCustomization([], ["--x"], []));
        var builtIn = new LaunchMember(0, AgentTestSessions.Team, "antigravity", AgentCli.Antigravity);
        foreach (var (subject, kind) in new[] { (custom, RunKind.Headless), (builtIn, RunKind.Interactive) })
        {
            var outcome = await kit.Launcher.RunAsync(new LaunchRequest(subject.Team, subject.Name, kind, "hi", null, PtySize.Default, Subject: subject), Ct);
            Assert.Equal((RunEnd.StartFailed, Notice), (outcome.End, outcome.Reason));
            Assert.False(Directory.Exists(Path.Combine(kit.Host.AppDataRoot, "teams", subject.Team, "members", subject.Name)));
        }
        Assert.Equal(0, clis.Calls);
        Assert.Empty(kit.Backend.Requests);
        lock (kit.Gateways.Started) Assert.Empty(kit.Gateways.Started);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("My Agy")]
    public async Task TheAgentTest_IsRefused_BeforeAnythingIsLookedFor(string? agent)
    {
        using var db = new TempDb();
        var clis = new FakeCliDetector(TestClis.Missing("antigravity"));
        var tests = new AgentTestSessions(null, "no launcher", new TerminalHub(new AppEvents()), clis, agents: Profiles(db));
        foreach (var diagnostic in new[] { false, true })
        {
            var refused = await Assert.ThrowsAsync<RpcException>(() => tests.StartAsync("antigravity", agent, diagnostic, Ct));
            Assert.Equal(("not_offered", Notice), (refused.Code, refused.Message));
        }
        Assert.Equal(0, clis.Calls);
        Assert.Empty(tests.Sessions());
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("My Agy")]
    public async Task TheConcierge_KeepsTheSavedAgent_AnswersWithNoOther_AndDoesNotTryAFollowUpAgain(string cli)
    {
        using var db = new TempDb();
        var profiles = Profiles(db);
        await using var bus = Engine(db, new ScriptedRunner(), profiles);
        await bus.StartAsync(Ct);
        await bus.CreateTeamAsync("Alpha", ct: Ct);
        var conversations = new ConciergeStore(db.ConnectionString);
        var launched = 0;
        var service = new ConciergeService(conversations, bus,
            (_, _) => { Interlocked.Increment(ref launched); return Task.FromResult(new LaunchOutcome("r-x", RunEnd.StartFailed, "fake", null, [])); },
            new RunRegistry(), new AppEvents(), (_, _, _) => Task.FromResult<JsonNode?>(null), _ => Task.FromResult("claude"), profiles, followUpAfter: TimeSpan.Zero)
        {
            AvailableAgents = _ => Task.FromResult<IReadOnlyList<AgentChoice>>([new("claude", true, "ready"), new("antigravity", true, "ready")]),
        };
        await service.DispatchAsync("concierge.setDefaults", new JsonObject { ["defaultAgent"] = cli }, Ct);
        await service.DispatchAsync("concierge.setDefaults", new JsonObject { ["notesLimit"] = ConciergeStore.NotesLimits[0] }, Ct);
        var now = await service.DispatchAsync("concierge.defaults", null, Ct);
        Assert.Equal(cli, (string?)now!["savedAgent"]);
        Assert.Null(now["effectiveAgent"]);
        Assert.Equal(Notice, (string?)now["fallbackReason"]);

        var refused = await Assert.ThrowsAsync<RpcException>(() => service.DispatchAsync("concierge.send", new JsonObject { ["text"] = "hello" }, Ct));
        Assert.Equal(("not_offered", Notice), (refused.Code, refused.Message));
        Assert.Empty(conversations.List());
        refused = await Assert.ThrowsAsync<RpcException>(() => service.GenerateNamesAsync("en-US", Ct));
        Assert.Equal(("not_offered", Notice), (refused.Code, refused.Message));

        // An older chat stays readable; a follow-up due in it is dropped at the first refusal, not tried at each tick.
        conversations.Create("c1", "Old chat", cli, null);
        conversations.AddMessage("c1", "assistant", "an old answer");
        Assert.Equal("an old answer", (string?)(await service.DispatchAsync("concierge.get", new JsonObject { ["id"] = "c1" }, Ct))!["messages"]![0]!["text"]);
        Assert.True(service.TryPostTaskUpdate(new Yawble.Core.Tasks.TaskWake(1, ConciergeService.Team + "/c1", 3, 7, "task build: exit 0 in 1s at abc"), "Alpha"));
        await service.TickAsync(Ct);

        // Another agent: no old follow-up starts by itself, and the chat goes on when the person writes.
        await service.DispatchAsync("concierge.setDefaults", new JsonObject { ["defaultAgent"] = "claude" }, Ct);
        await service.TickAsync(Ct);
        Assert.Equal("an old answer", conversations.Messages("c1")[0].Text);
        Assert.DoesNotContain(conversations.Messages("c1"), m => m.State == "streaming");
        Assert.Equal(0, Volatile.Read(ref launched));
        var named = await Assert.ThrowsAsync<RpcException>(() => service.DispatchAsync("concierge.send", new JsonObject { ["text"] = "hello", ["cli"] = cli }, Ct));
        Assert.Equal(Notice, named.Message);
        await service.DispatchAsync("concierge.send", new JsonObject { ["id"] = "c1", ["text"] = "hello" }, Ct);
        await Wait.UntilAsync(() => Volatile.Read(ref launched) == 1, "the turn on claude");
        Assert.Equal("claude", conversations.Get("c1")!.Cli);
    }
}
