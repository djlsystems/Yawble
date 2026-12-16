using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A run a usage limit ended is paused, not failed: the member card, the attention word, the org summary and the team's
/// overview row say so, with the reset as a UTC instant; a real failure stays failed; the team's "waiting on you" does not
/// count a limit wait alone. The run row and the failed message keep the real end reason. Fakes only.
/// </summary>
public class LimitPauseTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RunResult Limited(DateTimeOffset at) => new(false, "the model's usage limit was reached", FailureClasses.Rate,
        new Dictionary<string, object?>
        {
            [UsageLimitFields.Kind] = UsageLimitKinds.Usage,
            [UsageLimitFields.ResetKnown] = true,
            [UsageLimitFields.RetryAfter] = at.ToString("O", CultureInfo.InvariantCulture),
        });

    private static RunResult Untimed() => new(false, "the monthly usage limit was reached", FailureClasses.Rate,
        new Dictionary<string, object?>
        {
            [UsageLimitFields.Kind] = UsageLimitKinds.Monthly,
            [UsageLimitFields.ResetKnown] = false,
            [UsageLimitFields.ActionRequired] = true,
        });

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public long TeamId { get; private set; }

        public static async Task<Rig> StartAsync(ScriptedRunner runner, params string[] members)
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(rig.Db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            rig.TeamId = await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            foreach (var m in members) await rig.Engine.AddMemberAsync("Alpha", m, ct: Ct);
            await rig.Engine.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            return rig;
        }

        public async Task Tell(string member)
        {
            await Engine.PersonTellAsync("Alpha", member, "job", ct: Ct);
            await Wait.UntilAsync(async () => (await Card(member)).LastRunState is not null && (await Card(member)).State == "idle", $"{member}'s run ended");
        }

        public async Task<AgentCard> Card(string member) => (await Engine.AgentCardsAsync(TeamId, Ct)).Single(c => c.Member.Name == member);

        public async Task<JsonObject> OverviewRow() =>
            (await Rpc.DispatchAsync("app.overview", null, Ct))!["teams"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "Alpha")!.AsObject();

        public async Task<JsonObject> SummaryAgents()
        {
            var facts = await new AppOrgSummarySource(Engine, null, null, null, null, null, () => null, DateTimeOffset.UtcNow).ReadAsync(Ct);
            var s = JsonNode.Parse(OrgSummary.Build(facts, DateTimeOffset.UtcNow).ToJsonString())!.AsObject();
            return s["teams"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "Alpha")!["agents"]!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task ALimitEndedRun_IsPausedNotFailed_WithTheResetAsAnInstant_AndTheRealReasonKept()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        await using var rig = await Rig.StartAsync(new ScriptedRunner().On("Alpha/Ada", (_, _) => Task.FromResult(Limited(reset))), "Ada");
        await rig.Tell("Ada");

        var card = await rig.Card("Ada");
        Assert.True(card.PausedForLimit);
        Assert.False(card.LastRunFailed);
        Assert.True(card.LimitResetKnown);
        Assert.Equal(reset.UtcDateTime, DateTimeOffset.Parse(card.LimitResumesAt!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime);
        Assert.EndsWith("Z", card.LimitResumesAt);
        Assert.Equal("paused", Yawble.Core.Ui.Routes.MonitorRoutes.Attention(card, new HashSet<string>(), new Dictionary<string, Message>()));

        // History and audit keep the real end reason and class.
        Assert.Equal(("failed", FailureClasses.Rate, "the model's usage limit was reached"), (card.LastRunState, card.LastRunFailureClass, card.LastRunReason));
        using var store = rig.Db.OpenStore();
        var failed = store.RecentOfType(MessageTypes.Failed, 10).Single();
        var payload = JsonNode.Parse(failed.Payload)!;
        Assert.Equal("the model's usage limit was reached", payload["reason"]!.GetValue<string>());
        Assert.Equal("rate", payload["failureClass"]!.GetValue<string>());
    }

    [Fact]
    public async Task ARealFailure_StaysFailed_WithNoPauseFields()
    {
        await using var rig = await Rig.StartAsync(
            new ScriptedRunner().On("Alpha/Ada", (_, _) => Task.FromResult(new RunResult(false, "it crashed", FailureClasses.Failed))), "Ada");
        await rig.Tell("Ada");

        var card = await rig.Card("Ada");
        Assert.False(card.PausedForLimit);
        Assert.True(card.LastRunFailed);
        Assert.Null(card.LimitResumesAt);
        Assert.Equal("failed", Yawble.Core.Ui.Routes.MonitorRoutes.Attention(card, new HashSet<string>(), new Dictionary<string, Message>()));
    }

    [Fact]
    public async Task FailureCounts_ExcludeLimitPauses_AndCountThemApart()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        var runner = new ScriptedRunner()
            .On("Alpha/Ada", (_, _) => Task.FromResult(Limited(reset)))
            .On("Alpha/Bob", (_, _) => Task.FromResult(new RunResult(false, "it crashed", FailureClasses.Failed)));
        await using var rig = await Rig.StartAsync(runner, "Ada", "Bob");
        await rig.Engine.PersonTellAsync("Alpha", "Bob", "job", ct: Ct);
        await rig.Tell("Ada");

        var agents = await rig.SummaryAgents();
        Assert.Equal(1, agents["errored"]!.GetValue<int>());
        Assert.Equal(1, agents["pausedForLimit"]!.GetValue<int>());
    }

    [Fact]
    public async Task ALimitWaitAlone_IsNotWaitingOnYou_ButItIsShownAsALimitWait()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        await using var rig = await Rig.StartAsync(new ScriptedRunner().On("Alpha/Ada", (_, _) => Task.FromResult(Limited(reset))), "Ada");
        await rig.Tell("Ada");

        var row = await rig.OverviewRow();
        Assert.False(row["waitingOnYou"]!.GetValue<bool>());
        var wait = row["limitWait"]!.AsObject();
        Assert.Equal(reset.UtcDateTime, DateTimeOffset.Parse(wait["resumesAt"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).UtcDateTime);
        Assert.True(wait["resetKnown"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ALimitWait_WithAnotherNeedsYouItem_StillWaitsOnYou()
    {
        var reset = DateTimeOffset.UtcNow.AddHours(2);
        var asked = 0;
        var runner = new ScriptedRunner()
            .On("Alpha/Ada", (_, _) => Task.FromResult(Limited(reset)))
            .On("Alpha/Bob", async (run, ct) =>
            {
                if (Interlocked.Increment(ref asked) == 1) await run.NeedsDecisionAsync("which way?", ct);
                return RunResult.Ok;
            });
        await using var rig = await Rig.StartAsync(runner, "Ada", "Bob");
        await rig.Engine.PersonTellAsync("Alpha", "Bob", "job", ct: Ct);
        await rig.Tell("Ada");

        var row = await rig.OverviewRow();
        Assert.True(row["waitingOnYou"]!.GetValue<bool>());
        Assert.NotNull(row["limitWait"]);
    }

    [Fact]
    public async Task ALimitWithNoResetTime_IsNotASelfResumingWait_AndTheTeamWaitsOnYou()
    {
        await using var rig = await Rig.StartAsync(new ScriptedRunner().On("Alpha/Ada", (_, _) => Task.FromResult(Untimed())), "Ada");
        await rig.Tell("Ada");

        Assert.Null((await rig.Card("Ada")).LimitResumesAt);
        Assert.Empty(await rig.Engine.LimitWaitsAsync(Ct));
        // The sweep asks the person about an untimed hold; the team then waits on them.
        await Wait.UntilAsync(async () => (await rig.OverviewRow())["waitingOnYou"]!.GetValue<bool>(), "the person is asked");
        Assert.Null((await rig.OverviewRow())["limitWait"]);
    }
}
