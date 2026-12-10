using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Credentials;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent runs on Yawble Cloud only: while this computer is not linked, or not signed in there, hiring a Yawble Agent
/// member (a new team's Manager, members.add, a Manager's hire, a member moved onto it) and starting a Yawble Agent run (the
/// agent's Terminal or Test session, a Concierge turn) are refused "unavailable" with the one sentence saying what to do,
/// before anything is kept or launched. Other agents are not affected. Temp SQLite, no CLI, no network.
/// </summary>
public sealed class YawbleAgentCloudOnlyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string NotLinked = "Connect this computer to Yawble Cloud to use yawble-agent.";
    private const string NotSignedIn = "yawble-agent is turned off by your organization.";

    /// <summary>What <c>YawbleAgentNotReady</c> answers now (as the app's model does).</summary>
    private string? _notReady = NotLinked;

    private string? NotReady() => _notReady;

    [Fact]
    public void TheSentences_AreTheModelsOwn()
    {
        Assert.Equal(NotLinked, YawbleAgentModel.NotLinked);
        Assert.Equal(NotSignedIn, YawbleAgentModel.OrgOff);
        Assert.Equal("yawble-agent is turned off for this computer in Settings › Cloud Link.", YawbleAgentModel.LocalOff);
    }

    private static void AssertRefused(BusRefusal refusal, string sentence) => Assert.Equal(("unavailable", sentence), (refusal.Code, refusal.Message));

    [Fact]
    public async Task HiringAYawbleAgentMember_IsRefusedWithTheSentence_UntilSignedIn_AndOtherAgentsAreNot()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        bus.YawbleAgentNotReady = NotReady;
        await bus.StartAsync(Ct);

        // A new team with a Yawble Agent Manager: refused, and no team is kept.
        AssertRefused(await Assert.ThrowsAsync<BusRefusal>(() => bus.CreateTeamAsync("Payments", "Manager", "yawble-agent", null, Ct)), NotLinked);
        Assert.DoesNotContain(await bus.TeamsAsync(Ct), t => t.Name == "Payments");

        var teamId = await bus.CreateTeamAsync("Payments", "Manager", "claude", null, Ct);
        _notReady = NotSignedIn;
        AssertRefused(await Assert.ThrowsAsync<BusRefusal>(() => bus.AddMemberAsync(teamId, "Developer Ada", "YAWBLE-AGENT", Ct)), NotSignedIn);
        var codex = await bus.AddMemberAsync(teamId, "Developer Bo", "codex", Ct);
        // Moving a member onto Yawble Agent is hiring it onto it.
        AssertRefused(await Assert.ThrowsAsync<BusRefusal>(() => bus.UpdateMemberAsync(codex.Id, "yawble-agent", "", "", "default", Ct)), NotSignedIn);
        Assert.Equal("codex", (await bus.UpdateMemberAsync(codex.Id, "codex", "Build it.", "", "default", Ct)).Cli);

        // Signed in: hired; and a member already on it keeps it (its job changes) after signing out again.
        _notReady = null;
        var ya = await bus.AddMemberAsync(teamId, "Developer Ada", "yawble-agent", Ct);
        Assert.Equal("yawble-agent", ya.Cli);
        _notReady = NotSignedIn;
        Assert.Equal("Test it.", (await bus.UpdateMemberAsync(ya.Id, "yawble-agent", "Test it.", "", "default", Ct)).Instructions);
    }

    [Fact]
    public async Task AManagersHireOfYawbleAgent_IsRefusedWithTheSentence_AndNothingIsHired()
    {
        using var db = new TempDb();
        var runner = new HiringRunner();
        await using var bus = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200) });
        bus.YawbleAgentNotReady = NotReady;
        await bus.StartAsync(Ct);
        _notReady = null;
        var teamId = await bus.CreateTeamAsync("Payments", "Manager", "yawble-agent", null, Ct);
        _notReady = NotSignedIn;

        await bus.PersonTellAsync("Payments", "Manager", "Hire a developer.", ct: Ct);
        var refusal = await runner.Refusal.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        // The Manager's own agent is the default: it is Yawble Agent, so the hire is refused too.
        AssertRefused(refusal.Default, NotSignedIn);
        AssertRefused(refusal.Named, NotSignedIn);
        Assert.Equal(["Manager"], (await bus.AllMemberRowsForScreenAsync(Ct)).Where(m => m.TeamId == teamId).Select(m => m.Name));
    }

    /// <summary>A Manager's run that tries to hire Yawble Agent twice (by name, and as its own default), keeping the refusals.</summary>
    private sealed class HiringRunner : IAgentRunner
    {
        public TaskCompletionSource<(BusRefusal Named, BusRefusal Default)> Refusal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RunResult> RunAsync(RunContext run, CancellationToken ct)
        {
            if (run.Member.Role != MemberRole.Manager) return RunResult.Ok;
            BusRefusal? named = null, own = null;
            try { await run.HireAsync("Developer Priya", "yawble-agent", null, ct); }
            catch (BusRefusal r) { named = r; }
            try { await run.HireAsync("Tester Ben", null, null, ct); }
            catch (BusRefusal r) { own = r; }
            if (named is not null && own is not null) Refusal.TrySetResult((named, own));
            else Refusal.TrySetException(new InvalidOperationException("a hire of Yawble Agent was not refused"));
            return RunResult.Ok;
        }
    }

    [Fact]
    public async Task AYawbleAgentTerminalOrTestSession_IsRefusedWithTheSentence_BeforeAnythingStarts()
    {
        var hub = new TerminalHub(new AppEvents());
        var tests = new AgentTestSessions(null, "no launcher", hub, new FakeCliDetector()) { YawbleAgentNotReady = NotReady };

        foreach (var (sentence, diagnostic) in new[] { (NotLinked, false), (NotSignedIn, true) })
        {
            _notReady = sentence;
            var refused = await Assert.ThrowsAsync<RpcException>(() => tests.StartAsync("yawble-agent", diagnostic, Ct));
            Assert.Equal(("unavailable", sentence), (refused.Code, refused.Message));
            Assert.Empty(tests.Sessions());
        }
        // Another CLI goes on to its own checks (not installed here), never the Yawble Cloud sentence.
        var other = await Assert.ThrowsAsync<RpcException>(() => tests.StartAsync("claude", false, Ct));
        Assert.NotEqual(NotSignedIn, other.Message);
        // Signed in: Yawble Agent goes on to the same checks.
        _notReady = null;
        Assert.Equal("not_found", (await Assert.ThrowsAsync<RpcException>(() => tests.StartAsync("yawble-agent", false, Ct))).Code);
    }

    [Fact]
    public async Task AConciergeTurnOnYawbleAgent_IsRefusedWithTheSentence_NoChatIsKept_AndNothingLaunches()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        await bus.StartAsync(Ct);
        var launched = 0;
        var defaultAgent = "yawble-agent";
        var service = new ConciergeService(new ConciergeStore(db.ConnectionString), bus,
            (_, _) =>
            {
                Interlocked.Increment(ref launched);
                return Task.FromResult(new LaunchOutcome("r-x", RunEnd.StartFailed, "fake", null, []));
            },
            new RunRegistry(), new AppEvents(), (_, _, _) => Task.FromResult<JsonNode?>(null), _ => Task.FromResult(defaultAgent), agentResolver: null)
        {
            YawbleAgentNotReady = NotReady,
        };

        // Chosen by name, or as the default agent.
        foreach (var p in new[] { new JsonObject { ["text"] = "hello", ["cli"] = "yawble-agent" }, new JsonObject { ["text"] = "hello" } })
        {
            var refused = await Assert.ThrowsAsync<RpcException>(() => service.DispatchAsync("concierge.send", p, Ct));
            Assert.Equal(("unavailable", NotLinked), (refused.Code, refused.Message));
        }
        Assert.Empty((await service.DispatchAsync("concierge.list", null, Ct))!.AsArray());
        // Generate (the default agent's one-off run) is refused the same way.
        Assert.Equal(("unavailable", NotLinked), await CodeAndMessage(() => service.GenerateNamesAsync("en-US", Ct)));

        // A chat on another agent is not refused; switching it to Yawble Agent is.
        defaultAgent = "claude";
        var id = (await service.DispatchAsync("concierge.send", new JsonObject { ["text"] = "hello" }, Ct))!["id"]!.GetValue<string>();
        await Wait.UntilAsync(() => Volatile.Read(ref launched) == 1, "the claude turn's launch");
        await Wait.UntilAsync(async () => (await service.DispatchAsync("concierge.get", new JsonObject { ["id"] = id }, Ct))!["turn"] is null, "the turn's end");
        _notReady = NotSignedIn;
        var switched = await Assert.ThrowsAsync<RpcException>(() =>
            service.DispatchAsync("concierge.send", new JsonObject { ["id"] = id, ["text"] = "again", ["cli"] = "yawble-agent" }, Ct));
        Assert.Equal(("unavailable", NotSignedIn), (switched.Code, switched.Message));
        Assert.Equal("claude", (await service.DispatchAsync("concierge.get", new JsonObject { ["id"] = id }, Ct))!["cli"]!.GetValue<string>());
        Assert.Equal(1, Volatile.Read(ref launched));
    }

    private static async Task<(string, string)> CodeAndMessage(Func<Task> call)
    {
        var e = await Assert.ThrowsAsync<RpcException>(call);
        return (e.Code, e.Message);
    }
}
