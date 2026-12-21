using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// A needs_decision left unanswered when its deliverable ended (completed, closed or expired) is an old question, not an
/// open decision: Needs you, the team's status, the overview and system_status leave it out, bus.oldDecisions lists it with
/// how and when the deliverable ended. Closing it as obsolete wakes nobody; answering it is refused until the person says
/// yes to reopening the deliverable, and then wakes the asker. A question in an open deliverable stays open until answered.
/// </summary>
public sealed class OldQuestionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);

    /// <summary>Team Alpha with Ada, who asks on her first run in a deliverable; called through the RPC dispatcher.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public long TeamId { get; private set; }
        public int AdaRuns;
        public Message? Asked;

        /// <summary>Ada's first run in a deliverable asks; with <paramref name="complete"/> it then declares it complete.</summary>
        public static async Task<Rig> StartAsync(bool complete = false)
        {
            var rig = new Rig();
            var runner = new ScriptedRunner().On("Alpha/Ada", async (run, ct) =>
            {
                Interlocked.Increment(ref rig.AdaRuns);
                if (run.Items.All(i => i.CausationSeq is null))
                {
                    rig.Asked = await run.NeedsDecisionAsync("MIT or Apache?", ct);
                    if (complete) await run.DeliverableCompleteAsync("the licence question was never answered", ct);
                }
                return RunResult.Ok;
            });
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString, rig.Clock), runner,
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var policies = new PolicyStore(rig.Db.ConnectionString);
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, policies, new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            rig.TeamId = (await rig.Engine.TeamsAsync(Ct)).Single().Id;
            return rig;
        }

        public async Task<JsonNode?> Call(string method, object? args = null) =>
            await Rpc.DispatchAsync(method, args is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(args)!.AsObject(), Ct);

        public async Task<RpcException> Refused(string method, object? args = null) =>
            await Assert.ThrowsAsync<RpcException>(() => Call(method, args));

        public Task Quiet(string what) => Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), what);

        public DateTimeOffset LastActivity(long id)
        {
            using var s = Db.OpenStore();
            return s.Deliverable(id).Where(m => m.Type is not (MessageTypes.DeliverableExpired or BusEngine.DeliverableExpiring)).Max(m => m.OccurredAt);
        }

        public bool Ended(long id) { using var s = Db.OpenStore(); return s.DeliverableEnded(id); }

        public long MaxSeq() { using var s = Db.OpenStore(); return s.MaxSeq(); }

        /// <summary>The Concierge's tools as the person's own turn in the window, onto the same dispatcher.</summary>
        public ConciergeTools Concierge() =>
            new(Engine, new ConciergeStore(Db.ConnectionString), (m, p, c) => Rpc.DispatchAsync(m, p, c), () => null, "c1", Clock, null, false,
                new ConciergeTurn("c1", byPerson: true, remote: false));

        /// <summary>A deliverable in which Ada asked and that then ended as <paramref name="how"/>; its root's seq.</summary>
        public async Task<long> AskedThenEndedAsync(string how)
        {
            var root = await Engine.PersonTellAsync("Alpha", "Ada", "add a licence", ct: Ct);
            await Quiet("Ada asked");
            Assert.NotNull(Asked);
            switch (how)
            {
                case "completed":
                    break; // Ada declared it in the same run
                case "closed":
                    await Call("bus.closeDeliverable", new { teamId = TeamId, deliverable = root.Seq });
                    break;
                case "expired":
                    var last = LastActivity(root.Seq);
                    Clock.Now = last.AddDays(3).AddMinutes(1);
                    await Engine.SweepExpiryAsync(Clock.Now, Ct); // a question waits: warned first, expired a day later
                    Clock.Now = Clock.Now.AddDays(1).AddMinutes(1);
                    Assert.Equal(1, await Engine.SweepExpiryAsync(Clock.Now, Ct));
                    break;
            }
            await Quiet("ended");
            Assert.True(Ended(root.Seq));
            return root.Seq;
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static DateTimeOffset At(JsonNode? n) => DateTimeOffset.Parse(n!.GetValue<string>(), CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("completed")]
    [InlineData("closed")]
    [InlineData("expired")]
    public async Task AQuestionInAnEndedDeliverable_IsNotOpen_ButIsAnOldQuestion_WithHowAndWhenItEnded(string how)
    {
        await using var rig = await Rig.StartAsync(complete: how == "completed");
        var root = await rig.AskedThenEndedAsync(how);
        var asked = rig.Asked!;

        // Not open anywhere: Needs you, the overview's count, bus.decisions, the asker's status line, system_status.
        Assert.Empty(await rig.Engine.OpenDecisionsAsync("Alpha", Ct));
        Assert.Empty(await rig.Engine.OpenDecisionsForScreenAsync("Alpha", Ct));
        using (var s = rig.Db.OpenStore()) Assert.False(s.OpenDecisionsByTeam().ContainsKey("Alpha"));
        var (_, byTeam) = await rig.Engine.TeamsOverviewAsync(Ct);
        Assert.False(byTeam.TryGetValue("Alpha", out var listed) && listed.Count > 0);
        Assert.Empty((await rig.Call("bus.decisions", new { teamId = rig.TeamId }))!.AsArray());
        Assert.Null((await rig.Engine.TeamStatusAsync("Alpha", Ct)).Single(m => m.Name == "Ada").DecisionId);
        var (status, error) = await rig.Concierge().CallToolAsync("system_status", [], Ct);
        Assert.False(error, status);
        Assert.Contains("Open decisions: none.", status);
        Assert.Contains("Old questions: 1 ", status);
        Assert.Contains("(0 decision(s),", status);

        // But an old question, with its deliverable's end.
        var old = Assert.Single(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
        Assert.Equal((asked.Seq, how), (old.Question.Seq, old.DeliverableState));
        var row = Assert.Single((await rig.Call("bus.oldDecisions", new { teamId = rig.TeamId }))!.AsArray())!.AsObject();
        Assert.Equal(asked.Seq, WireId.Number(row["seq"]));
        Assert.Equal("Ada", row["from"]!.GetValue<string>());
        Assert.Equal("MIT or Apache?", row["question"]!.GetValue<string>());
        Assert.Equal(root, WireId.Number(row["deliverable"]));
        Assert.Equal(asked.OccurredAt, At(row["at"]));
        Assert.Equal(how, row["deliverableState"]!.GetValue<string>());
        using (var s = rig.Db.OpenStore())
        {
            var end = s.Deliverable(root).Last(m => MessageTypes.DeliverableEnds.Contains(m.Type));
            // As the Deliverables page's endedAt: an expiry counts from the last activity before it.
            var endedAt = how == "expired" ? rig.LastActivity(root) : end.OccurredAt;
            Assert.Equal(endedAt, At(row["endedAt"]));
            Assert.Equal($"asked {OldDecision.Ago(rig.Clock.Now - asked.OccurredAt)}, deliverable {how} {OldDecision.Ago(rig.Clock.Now - endedAt)}",
                row["age"]!.GetValue<string>());
        }
    }

    [Fact]
    public void OldDecision_Age_SaysHowLongAgoItWasAsked_AndWhenTheDeliverableEnded()
    {
        var q = new Message(7, MessageTypes.NeedsDecision, "{}", "Alpha/Ada", 3, 3, 1, new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero));
        var old = new OldDecision(q, "expired", new DateTimeOffset(2026, 11, 20, 23, 0, 0, TimeSpan.Zero));
        var now = new DateTimeOffset(2026, 12, 9, 11, 0, 0, TimeSpan.Zero);
        Assert.Equal("asked 24 days ago, deliverable expired 18 days ago", old.Age(now));
        Assert.Equal("asked 6 days ago, deliverable expired 1 day ago", old.Age(old.EndedAt.AddDays(1).AddHours(1)));
        Assert.Equal("asked 3 hours ago, deliverable expired less than an hour ago", new OldDecision(q, "expired", q.OccurredAt.AddHours(2.5)).Age(q.OccurredAt.AddHours(3)));
        Assert.Equal("asked 1 hour ago, deliverable completed less than an hour ago", new OldDecision(q, "completed", q.OccurredAt.AddMinutes(30)).Age(q.OccurredAt.AddMinutes(61)));
        Assert.Equal("This deliverable ended 18 days ago. Reopen it and wake the Manager?", old.ReopenQuestion(now));
    }

    [Fact]
    public async Task CloseAsObsolete_WakesNobody_LeavesTheDeliverableEnded_AndLeavesTheOldList()
    {
        await using var rig = await Rig.StartAsync();
        var root = await rig.AskedThenEndedAsync("closed");
        var asked = rig.Asked!;
        var runs = rig.AdaRuns;

        var closed = (await rig.Call("bus.closeObsolete", new { teamId = rig.TeamId, seq = asked.Seq }))!.AsObject();
        await rig.Quiet("nothing to run");

        using (var s = rig.Db.OpenStore())
        {
            var row = s.Find(WireId.Number(closed["seq"]))!;
            Assert.Equal((MessageTypes.DecisionObsolete, MessageTypes.PersonSource, (long?)asked.Seq, root),
                (row.Type, row.Source, row.CausationSeq, row.CorrelationId));
            Assert.Empty(s.Pending()); // delivered to nobody
            Assert.True(s.DeliverableEnded(root)); // reopened nothing
        }
        Assert.Equal(runs, rig.AdaRuns); // no run
        Assert.Empty(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
        Assert.Empty((await rig.Call("bus.oldDecisions", new { teamId = rig.TeamId }))!.AsArray());
        Assert.Empty(await rig.Engine.OpenDecisionsAsync("Alpha", Ct));

        // Settled: a second close, or an answer, is refused.
        Assert.Equal("no_such_decision", (await rig.Refused("bus.closeObsolete", new { teamId = rig.TeamId, seq = asked.Seq })).Code);
        Assert.Equal("no_such_decision", (await rig.Refused("bus.answer", new { teamId = rig.TeamId, seq = asked.Seq, text = "MIT", reopen = true })).Code);
    }

    [Fact]
    public async Task AnsweringAnOldQuestion_WithoutReopen_IsRefusedAndWakesNobody_WithReopen_ReopensAndWakesTheAsker()
    {
        await using var rig = await Rig.StartAsync();
        var root = await rig.AskedThenEndedAsync("closed");
        var asked = rig.Asked!;
        var old = Assert.Single(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
        var question = $"This deliverable ended {OldDecision.Ago(rig.Clock.Now - old.EndedAt)}. Reopen it and wake the Manager?";
        var before = rig.MaxSeq();
        var runs = rig.AdaRuns;

        var refused = await rig.Refused("bus.answer", new { teamId = rig.TeamId, seq = asked.Seq, text = "MIT" });
        Assert.Equal((OldDecision.ReopenNeeded, question), (refused.Code, refused.Message));
        refused = await rig.Refused("bus.answer", new { teamId = rig.TeamId, seq = asked.Seq, text = "MIT", reopen = false });
        Assert.Equal(OldDecision.ReopenNeeded, refused.Code);
        var direct = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.PersonAnswerAsync("Alpha", "Ada", "MIT", asked.Seq, ct: Ct));
        Assert.Equal((OldDecision.ReopenNeeded, question), (direct.Code, direct.Message));
        await rig.Quiet("nothing to run");
        Assert.Equal(before, rig.MaxSeq()); // nothing sent
        Assert.Equal(runs, rig.AdaRuns);
        Assert.True(rig.Ended(root));
        Assert.Single(await rig.Engine.OldDecisionsAsync("Alpha", Ct));

        var answered = (await rig.Call("bus.answer", new { teamId = rig.TeamId, seq = asked.Seq, text = "MIT", reopen = true }))!.AsObject();
        await rig.Quiet("Ada ran after the answer");
        using (var s = rig.Db.OpenStore())
        {
            var row = s.Find(WireId.Number(answered["seq"]))!;
            Assert.Equal((MessageTypes.InstructionPrefix + "Alpha/Ada", (long?)asked.Seq, root), (row.Type, row.CausationSeq, row.CorrelationId));
        }
        Assert.Equal(runs + 1, rig.AdaRuns); // the asker is woken
        Assert.False(rig.Ended(root)); // reopened
        Assert.Empty(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
        Assert.Empty(await rig.Engine.OpenDecisionsAsync("Alpha", Ct));
    }

    [Fact]
    public async Task AQuestionInAnOpenDeliverable_StaysOpenUntilAnswered_AndNeedsNoReopen()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Engine.PersonTellAsync("Alpha", "Ada", "add a licence", ct: Ct);
        await rig.Quiet("Ada asked");
        var asked = rig.Asked!;

        Assert.Equal(asked.Seq, Assert.Single(await rig.Engine.OpenDecisionsAsync("Alpha", Ct)).Seq);
        Assert.Equal(asked.Seq, Assert.Single((await rig.Call("bus.decisions", new { teamId = rig.TeamId }))!.AsArray())!["seq"] is { } shownSeq ? WireId.Number(shownSeq) : -1);
        Assert.Empty(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
        Assert.Empty((await rig.Call("bus.oldDecisions", new { teamId = rig.TeamId }))!.AsArray());

        await rig.Call("bus.answer", new { teamId = rig.TeamId, seq = asked.Seq, text = "MIT" });
        await rig.Quiet("Ada ran after the answer");
        Assert.Equal(2, rig.AdaRuns);
        Assert.Empty(await rig.Engine.OpenDecisionsAsync("Alpha", Ct));
    }

    [Fact]
    public async Task TheConcierge_ListsOldQuestionsApart_RefusesAnAnswerWithoutReopen_AndAnswersWithIt()
    {
        await using var rig = await Rig.StartAsync();
        var root = await rig.AskedThenEndedAsync("closed");
        var asked = rig.Asked!;
        var old = Assert.Single(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
        var tools = rig.Concierge();

        var (status, statusError) = await tools.CallToolAsync("team_status", new() { ["team"] = "Alpha" }, Ct);
        Assert.False(statusError, status);
        Assert.DoesNotContain("Open decisions", status);
        Assert.Contains($"Old questions (", status);
        Assert.Contains($"- question {asked.Seq} from Alpha/Ada ({old.Age(rig.Clock.Now)}): MIT or Apache?", status);

        var before = rig.MaxSeq();
        var (said, error) = await tools.CallToolAsync("answer", new() { ["team"] = "Alpha", ["question"] = (int)asked.Seq, ["answer"] = "MIT" }, Ct);
        Assert.True(error, said);
        Assert.StartsWith($"refused ({OldDecision.ReopenNeeded}): {old.ReopenQuestion(rig.Clock.Now)}", said);
        Assert.Contains("only if they say yes, call answer again with reopen true", said);
        Assert.Equal(before, rig.MaxSeq());
        Assert.True(rig.Ended(root));

        (said, error) = await tools.CallToolAsync("answer", new() { ["team"] = "Alpha", ["question"] = (int)asked.Seq, ["answer"] = "MIT", ["reopen"] = true }, Ct);
        Assert.False(error, said);
        await rig.Quiet("Ada ran after the answer");
        Assert.False(rig.Ended(root));
        Assert.Equal(2, rig.AdaRuns);
    }

    [Fact]
    public async Task TheConcierge_ClosesAnOldQuestionAsObsolete_WakingNobody()
    {
        await using var rig = await Rig.StartAsync();
        var root = await rig.AskedThenEndedAsync("expired");
        var asked = rig.Asked!;

        var (said, error) = await rig.Concierge().CallToolAsync(ConciergeTools.CloseObsoleteTool, new() { ["team"] = "Alpha", ["question"] = asked.Seq }, Ct);
        Assert.False(error, said);
        Assert.StartsWith($"ok: closed question {asked.Seq} in Alpha as obsolete", said);
        await rig.Quiet("nothing to run");
        Assert.Equal(1, rig.AdaRuns);
        Assert.True(rig.Ended(root));
        Assert.Empty(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
    }

    [Fact]
    public async Task AnOldQuestion_IsNotInTheBellsCountOrAlerts_AndDismissingItClosesItWakingNobody()
    {
        await using var rig = await Rig.StartAsync();
        var root = await rig.AskedThenEndedAsync("closed");
        var asked = rig.Asked!;

        var overview = (await rig.Call("app.overview"))!.AsObject();
        Assert.Equal(0, overview["needsYou"]!.GetValue<int>());
        Assert.DoesNotContain(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "question");
        Assert.Single(await rig.Engine.OldDecisionsAsync("Alpha", Ct));

        var dismissed = (await rig.Call("alerts.dismiss", new { kind = "question", id = asked.Seq, fingerprint = "" }))!.AsObject();
        Assert.Equal(asked.Seq.ToString(CultureInfo.InvariantCulture), dismissed["id"]!.GetValue<string>());
        await rig.Quiet("nothing to run");
        Assert.Equal(1, rig.AdaRuns);
        Assert.True(rig.Ended(root));
        Assert.Empty(await rig.Engine.OldDecisionsAsync("Alpha", Ct));
        // Closing settles it; no kept dismissal, and a second dismissal finds nothing to close.
        Assert.Empty((await rig.Call("alerts.dismissed"))!.AsArray());
        Assert.Equal("no_such_decision", (await rig.Refused("alerts.dismiss", new { kind = "question", id = asked.Seq, fingerprint = "" })).Code);
    }

    [Fact]
    public async Task AnOpenQuestion_CarriesIdAndFingerprint_AndDismissingItLeavesTheBell()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Engine.PersonTellAsync("Alpha", "Ada", "add a licence", ct: Ct);
        await rig.Quiet("Ada asked");
        var asked = rig.Asked!;

        var alert = (await rig.Call("app.overview"))!["alerts"]!.AsArray().Single(a => a!["kind"]!.GetValue<string>() == "question")!.AsObject();
        Assert.Equal(asked.Seq.ToString(CultureInfo.InvariantCulture), alert["id"]!.GetValue<string>());
        Assert.True(alert.ContainsKey("fingerprint"));

        await rig.Call("alerts.dismiss", new { kind = "question", id = alert["id"]!.GetValue<string>(), fingerprint = alert["fingerprint"]!.GetValue<string>() });
        await rig.Quiet("nothing to run");
        var after = (await rig.Call("app.overview"))!.AsObject();
        Assert.Equal(0, after["needsYou"]!.GetValue<int>());
        Assert.Empty(after["alerts"]!.AsArray());
        Assert.Equal(1, rig.AdaRuns);
    }

    [Fact]
    public void TheNewCalls_AreRegisteredForTheCloudLink_TheAuditAndTheCompanion()
    {
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["bus.oldDecisions"]);
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["bus.closeObsolete"]);
        Assert.True(AuditLog.IsReadOnly("bus.oldDecisions", new JsonObject { ["teamId"] = 1 }));
        Assert.False(AuditLog.IsReadOnly("bus.closeObsolete", new JsonObject { ["teamId"] = 1, ["seq"] = 2 }));
        Assert.Equal(CompanionLevel.Act, CompanionTools.LevelOf(ConciergeTools.CloseObsoleteTool, []));
        Assert.Contains(ConciergeTools.CloseObsoleteTool, ConciergeTools.Acting);
        var answer = ConciergeTools.Definitions(false).OfType<JsonObject>().Single(d => d["name"]!.GetValue<string>() == "answer");
        Assert.NotNull(answer["inputSchema"]!["properties"]!["reopen"]);
    }
}
