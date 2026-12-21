using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The Needs you entries for stalled and blocked deliverables: a stalled entry's title, reason, expiry and actions; a
/// Manager or member blocked on the person raised once with its ask, its links and a reply that tells the Manager; the
/// waitingOnYou flag on the deliverable and the team row. Fakes only: a temp database, a fake clock, a scripted runner.
/// </summary>
public class NeedsYouEntriesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    private static async Task<(TempDb Db, DeliverableExpiryTests.ManualClock Clock, BusEngine Engine)> Start(ScriptedRunner runner)
    {
        var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(T0);
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 4 });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, clock, engine);
    }

    private static async Task Quiet(BusEngine engine) => await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

    private static IReadOnlyList<Message> ThreadOf(TempDb db, long id)
    {
        using var s = db.OpenStore();
        return s.Deliverable(id);
    }

    private static async Task<JsonObject> Call(BusEngine engine, TempDb db, string method, JsonObject? args = null)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        return (await rpc.DispatchAsync(method, args, Ct))!.AsObject();
    }

    // ------------------------------------------------------------------ the pure parts

    [Fact]
    public void LinksIn_FindsFilesAndWebLinks_InOrder_WithoutTrailingPunctuationOrRepeats()
    {
        var links = NeedsYouRules.LinksIn(@"Review C:\Users\pat\docs\diff.md, then https://example.com/pr/7. Again C:\Users\pat\docs\diff.md");
        Assert.Equal([@"C:\Users\pat\docs\diff.md", "https://example.com/pr/7"], links);
        Assert.Empty(NeedsYouRules.LinksIn("needs your approval, nothing to open"));
    }

    private static Message M(long seq, string type, string source, string payload) =>
        new(seq, type, payload, source, 1, seq == 1 ? null : seq - 1, 0, T0.AddMinutes(seq));

    [Fact]
    public void ABlockedReport_IsAnEntry_UntilThePersonSpeaks_OrAQuestionIsOpen()
    {
        var root = M(1, "agent.instruction.Alpha/Manager", MessageTypes.PersonSource, BatchText.InstructionPayload("build the release"));
        var blocked = M(2, MessageTypes.Blocked, "Alpha/Manager", """{"reason":"waiting for you to review C:\\docs\\diff.md"}""");
        var entry = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked])!;
        Assert.Equal(("Alpha", 1L, "build the release", "Manager"), (entry.Team, entry.Deliverable, entry.DeliverableTitle, entry.Member));
        Assert.Equal(@"waiting for you to review C:\docs\diff.md", entry.Ask);
        Assert.Equal([@"C:\docs\diff.md"], entry.Links);
        Assert.Equal(blocked.OccurredAt, entry.At);

        // Any word from the person settles it.
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked, M(3, "agent.instruction.Alpha/Manager", MessageTypes.PersonSource, BatchText.InstructionPayload("approved"))]));
        // No blocked report: no entry.
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root]));
    }

    private static Message MemberBlock(out Message root, out Message blocked)
    {
        root = M(1, "agent.instruction.Alpha/Manager", MessageTypes.PersonSource, BatchText.InstructionPayload("build the release"));
        blocked = M(2, MessageTypes.Blocked, "Alpha/Dev", """{"reason":"which database should the migration use?"}""");
        return blocked;
    }

    [Fact]
    public void AMembersBlock_IsNotAnEntry_WhileItsManagerHasHadLessThan15Minutes()
    {
        var b = MemberBlock(out var root, out var blocked);
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", b.OccurredAt));
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", b.OccurredAt.AddMinutes(14)));
    }

    [Fact]
    public void AMembersBlock_TheManagerAnswers_ClearsWithNoBellAtAnyPoint()
    {
        MemberBlock(out var root, out var blocked);
        var tell = M(3, "agent.instruction.Alpha/Dev", "Alpha/Manager", BatchText.InstructionPayload("use the shared one"));
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked, tell], "Manager", blocked.OccurredAt.AddMinutes(5)));
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked, tell], "Manager", blocked.OccurredAt.AddMinutes(60)));
    }

    [Fact]
    public void AMembersBlock_TheManagerLeavesFor15Minutes_RingsAndNamesTheQuestion()
    {
        MemberBlock(out var root, out var blocked);
        var progress = M(3, MessageTypes.Progress, "Alpha/Manager", """{"status":"thinking"}""");
        var entry = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked, progress], "Manager", blocked.OccurredAt.AddMinutes(15))!;
        Assert.Equal("Dev", entry.Member);
        Assert.Contains("which database should the migration use?", entry.Ask);
        Assert.Contains("Manager", entry.Ask);
        Assert.Contains("has not answered", entry.Ask);
    }

    [Fact]
    public void AManagersOwnBlock_RingsAtOnce()
    {
        var root = M(1, "agent.instruction.Alpha/Manager", MessageTypes.PersonSource, BatchText.InstructionPayload("build"));
        var blocked = M(2, MessageTypes.Blocked, "Alpha/Manager", """{"reason":"pick the vendor"}""");
        var entry = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", blocked.OccurredAt)!;
        Assert.Equal("pick the vendor", entry.Ask);
    }

    private static (Message Root, Message Blocked) ManagerBlock() =>
        (M(1, "agent.instruction.Alpha/Manager", MessageTypes.PersonSource, BatchText.InstructionPayload("build")),
         M(2, MessageTypes.Blocked, "Alpha/Manager", """{"reason":"pick the vendor"}"""));

    [Fact]
    public void AManagersOwnBlock_WaitsTheGrace_WhileTheDeliverableHasAMemberRunningQueuedOrACard()
    {
        var (root, blocked) = ManagerBlock();
        foreach (var minutes in new[] { 0, 14, 15, 600 })
            Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", blocked.OccurredAt.AddMinutes(minutes), null, () => true));
    }

    [Fact]
    public void AManagersOwnBlock_WithNothingInMotion_RingsOnlyOnceItHasStoodTheGrace()
    {
        var (root, blocked) = ManagerBlock();
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", blocked.OccurredAt.AddMinutes(14), null, () => false));
        var entry = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", blocked.OccurredAt.AddMinutes(15), null, () => false)!;
        Assert.Equal("pick the vendor", entry.Ask);
    }

    [Fact]
    public void AManagersOwnBlock_RingsAfterTheGrace_OnlyWhenTheActivityHasEnded()
    {
        var (root, blocked) = ManagerBlock();
        var active = true;
        var at = blocked.OccurredAt.AddMinutes(20);
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", at, null, () => active));
        active = false;
        Assert.NotNull(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, blocked], "Manager", at, null, () => active));
    }

    [Fact]
    public void AManagersBlockNamingRequests_RingsAtOnce_EvenWhileTheDeliverableIsInMotion()
    {
        var blocked = Block(2, "Alpha/Manager", "approve the hosts", """["host:97"]""");
        var entry = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), blocked], "Manager", blocked.OccurredAt, id => id == "host:97", () => true);
        Assert.NotNull(entry);
        Assert.Equal(["host:97"], entry!.RequestIds);
    }

    private static Message Block(long seq, string source, string reason, string? requests = null) =>
        M(seq, MessageTypes.Blocked, source, requests is null ? $$"""{"reason":"{{reason}}"}""" : $$"""{"reason":"{{reason}}","requests":{{requests}}}""");

    private static Message Root() => M(1, "agent.instruction.Alpha/Manager", MessageTypes.PersonSource, BatchText.InstructionPayload("build the release"));

    [Fact]
    public void ABlock_EndsWhenTheBlockedAgentMovesOn_ButNotWhenItsRunEnds()
    {
        var blocked = Block(2, "Alpha/Manager", "waiting for you");
        var ended = M(3, MessageTypes.Completed, "Alpha/Manager", "{}");
        Assert.NotNull(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), blocked, ended], "Manager", T0));
        foreach (var type in new[] { MessageTypes.Progress, MessageTypes.Handback, MessageTypes.DeliverableCompleted })
        {
            var later = M(4, type, "Alpha/Manager", """{"status":"x","delivered":"x"}""");
            Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), blocked, ended, later], "Manager", T0));
        }
        // Another member's progress is no word from the blocked one.
        var other = M(4, MessageTypes.Progress, "Alpha/Dev", """{"status":"x"}""");
        Assert.NotNull(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), blocked, other], "Manager", T0));
    }

    [Fact]
    public void ANewerBlockFromTheSameSource_ReplacesTheOlderOne()
    {
        var entry = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), Block(2, "Alpha/Manager", "old ask"), Block(3, "Alpha/Manager", "new ask")], "Manager", T0)!;
        Assert.Equal("new ask", entry.Ask);
    }

    [Fact]
    public void ABlockNamingRequests_StandsWhileOneIsPending_AndLinksToThem_AndClearsWhenNoneIs()
    {
        var blocked = Block(2, "Alpha/Manager", "approve the hosts", """["host:97","host:98"]""");
        var entry = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), blocked], "Manager", T0, id => id == "host:98")!;
        Assert.Equal(["host:98"], entry.RequestIds);
        Assert.Contains("host:98", entry.Hint);
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), blocked], "Manager", T0, _ => false));
        // An id the app does not know (no lookup at all) counts as gone.
        Assert.Null(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), blocked], "Manager", T0));
        // A block naming none is unchanged.
        Assert.Empty(NeedsYouRules.BlockedEntry(7, "Alpha", 1, [Root(), Block(2, "Alpha/Manager", "review")], "Manager", T0)!.RequestIds ?? []);
    }

    [Fact]
    public async Task ABlockNamingRequests_ThroughTheEngine_ClearsWhenTheRequestsAreGone()
    {
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            await run.BlockedAsync("approve the hosts", null, null, ["host:97", "tool:5"], ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "go", ct: Ct);
            await Quiet(engine);
            Assert.Contains("host:97", ThreadOf(db, root.Seq).Single(m => m.Type == MessageTypes.Blocked).Payload);
            // Nothing in the fake app knows these ids: the entry never stands.
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
        }
    }

    [Fact]
    public async Task AMembersBlock_ThroughTheEngine_IsNotInTheBellUntilTheFallback()
    {
        var runner = new ScriptedRunner();
        runner.On("Alpha/Dev", async (run, ct) =>
        {
            await run.BlockedAsync("which database?", ct: ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "build the release", ct: Ct);
            await Quiet(engine);
            await engine.PersonTellAsync("Alpha", "Dev", "build it", root.Seq, Ct);
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
            clock.Advance(TimeSpan.FromMinutes(16));
            await engine.CheckStallsAsync(clock.Now, Ct);
            var entry = Assert.Single(engine.BlockedOnPersonNow());
            Assert.Contains("which database?", entry.Ask);
        }
    }

    [Fact]
    public void RoleTexts_PinTheBlockRule()
    {
        var asm = typeof(NeedsYouRules).Assembly;
        string Read(string name)
        {
            using var s = asm.GetManifestResourceStream("Yawble.Core.Roles." + name)!;
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
        Assert.Contains("A block is a question for", Read("member.md").Replace("\r", "").Replace("\n  ", " "));
        var manager = Read("manager.md").Replace("\r", "").Replace("\n", " ");
        Assert.Contains("answer it yourself if the brief or the code answers it", manager);
        Assert.Contains("only a decision for the person", manager);
    }

    // ------------------------------------------------------------------ the stalled entry

    [Fact]
    public async Task AStalledEntry_CarriesTheDeliverablesTitle_WhyItStalled_WhenItExpires_AndTheActions()
    {
        var (db, clock, engine) = await Start(new ScriptedRunner());
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "Team page members: tiles toggle\nmore text", ct: Ct);
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            clock.Advance(Grace);
            await engine.CheckStallsAsync(clock.Now, Ct); // nudge
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct); // raise

            var entries = (await Call(engine, db, "app.needsYou"))["entries"]!.AsArray();
            var e = Assert.Single(entries)!.AsObject();
            Assert.Equal(("stalled", "Alpha", root.Seq), (e["kind"]!.GetValue<string>(), e["team"]!.GetValue<string>(), WireId.Number(e["deliverable"])));
            Assert.Equal("Team page members: tiles toggle", e["deliverableTitle"]!.GetValue<string>());
            var why = e["why"]!.GetValue<string>();
            Assert.Contains("Nobody is working it", why);
            // The sentence names no time: nudgedAt and stalledSince are the instants, shown in the viewer's zone.
            Assert.Contains("; the Manager was nudged and did not act.", why);
            Assert.DoesNotContain("UTC", why);
            Assert.NotNull(e["stalledSince"]);
            var last = ThreadOf(db, root.Seq).Where(m => m.Type != DeliverableStallRules.StalledType).Max(m => m.OccurredAt);
            Assert.Equal(last.AddDays(3), DateTimeOffset.Parse(e["expiresAt"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
            Assert.NotNull(e["nudgedAt"]);
            Assert.Equal(["nudge", "extend", "close", "open"], e["actions"]!.AsArray().Select(a => a!.GetValue<string>()));
            Assert.DoesNotContain("Team Alpha", e["deliverableTitle"]!.GetValue<string>()); // the team's name shows once, in team
        }
    }

    // ------------------------------------------------------------------ blocked on the person

    [Fact]
    public async Task AManagerBlockedOnThePerson_IsRaisedOnce_WithItsAsk_AndTheReplyTellsTheManager()
    {
        var runner = new ScriptedRunner();
        var runs = 0;
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
                await run.BlockedAsync(@"the release is waiting for you to review C:\docs\browser-approval.diff", ct: ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var raised = new List<BlockedOnPerson>();
            engine.BlockedRaised = raised.Add;
            var root = await engine.PersonTellAsync("Alpha", "Manager", "Finish the release", ct: Ct);
            await Quiet(engine);

            clock.Advance(NeedsYouRules.ManagerAnswerGrace);
            await engine.CheckStallsAsync(clock.Now, Ct);
            await engine.CheckStallsAsync(clock.Now, Ct); // told once, not at every check
            var b = Assert.Single(raised);
            Assert.Equal((root.Seq, "Manager", "Finish the release"), (b.Deliverable, b.Member, b.DeliverableTitle));
            Assert.Equal([@"C:\docs\browser-approval.diff"], b.Links);

            // app.overview counts it, lists it in the bell, flags the team and the deliverable.
            var overview = await Call(engine, db, "app.overview");
            Assert.Equal(1, overview["needsYou"]!.GetValue<int>());
            var alert = Assert.Single(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "blocked")!;
            Assert.Equal("Alpha", alert["team"]!.GetValue<string>());
            Assert.True(Assert.Single(overview["teams"]!.AsArray())!["waitingOnYou"]!.GetValue<bool>());
            var entry = Assert.Single(overview["blocked"]!.AsArray())!.AsObject();
            Assert.Equal(["reply", "open"], entry["actions"]!.AsArray().Select(a => a!.GetValue<string>()));
            Assert.Equal(@"the release is waiting for you to review C:\docs\browser-approval.diff", entry["ask"]!.GetValue<string>());
            var summary = (await engine.DeliverablesAsync("Alpha", ct: Ct)).Single(d => d.Id == root.Seq);
            Assert.True(summary.WaitingOnYou);

            // The reply is told to the Manager in the deliverable, wakes it, and settles the entry.
            var teamId = (await engine.TeamsAsync(Ct)).Single().Id;
            var sent = await Call(engine, db, "bus.replyBlocked", new JsonObject { ["teamId"] = teamId, ["deliverable"] = root.Seq, ["text"] = "approved" });
            Assert.EndsWith(root.Seq.ToString(), sent["deliverable"]!.GetValue<string>()); // an identifier, never an integer
            Assert.IsType<string>(sent["seq"]!.GetValue<string>());
            await Quiet(engine);
            Assert.Equal(2, runs);
            var told = ThreadOf(db, root.Seq).Single(m => m.Source == MessageTypes.PersonSource && m.Payload.Contains("approved"));
            Assert.Equal("agent.instruction.Alpha/Manager", told.Type);
            Assert.Contains("blocked report", told.Payload);
            Assert.Empty(engine.BlockedOnPersonNow());
            Assert.False((await engine.DeliverablesAsync("Alpha", ct: Ct)).Single(d => d.Id == root.Seq).WaitingOnYou);
            Assert.False((await Call(engine, db, "app.overview"))["teams"]![0]!["waitingOnYou"]!.GetValue<bool>());
        }
    }

    [Fact]
    public async Task AMembersBlockedReport_IsAnEntry_NamingTheMember_AndReplyIsRefusedWhenNothingWaits()
    {
        var runner = new ScriptedRunner();
        runner.On("Alpha/Dev", async (run, ct) =>
        {
            await run.BlockedAsync("need the signing password", ct: ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "plan", ct: Ct);
            await Quiet(engine);
            await engine.PersonTellAsync("Alpha", "Dev", "sign the build", root.Seq, Ct);
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
            clock.Advance(TimeSpan.FromMinutes(16));
            await engine.CheckStallsAsync(clock.Now, Ct);
            var b = Assert.Single(engine.BlockedOnPersonNow());
            Assert.Equal(("Dev", root.Seq), (b.Member, b.Deliverable));
            Assert.Contains("need the signing password", b.Ask);

            var ex = await Assert.ThrowsAsync<BusRefusal>(() => engine.ReplyToBlockedAsync("Alpha", root.Seq, "   ", Ct));
            Assert.Equal("empty_reply", ex.Code);
            await engine.ReplyToBlockedAsync("Alpha", root.Seq, "use the vault one", Ct);
            await Quiet(engine);
            var again = await Assert.ThrowsAsync<BusRefusal>(() => engine.ReplyToBlockedAsync("Alpha", root.Seq, "twice", Ct));
            Assert.Equal("not_blocked", again.Code);
        }
    }

    [Fact]
    public async Task TheConciergesSystemStatus_ListsABlockedDeliverable_AndCountsIt()
    {
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            await run.BlockedAsync("waiting for you to review the coordination note", ct: ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "coordinate the six items", ct: Ct);
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow()); // the Manager's own block waits the grace
            clock.Advance(NeedsYouRules.ManagerAnswerGrace);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Single(engine.BlockedOnPersonNow());

            var tools = new Yawble.Core.Concierge.ConciergeReadTools(engine, (_, _, _) => throw new RpcException("unknown_method", "none"), db.ConnectionString, remote: true);
            var text = await tools.CallAsync("system_status", [], Ct);
            Assert.Contains("Deliverables blocked on the person (1;", text);
            Assert.Contains($"- Alpha: deliverable {root.Seq} \"coordinate the six items\", Manager since ", text);
            Assert.Contains("asks: waiting for you to review the coordination note", text);
            Assert.Contains("Stalled deliverables: none.", text);
            Assert.Contains("Needs the person: 1 item(s)", text);
            Assert.Contains("1 blocked deliverable(s), 0 stalled deliverable(s))", text);
        }
    }

    [Fact]
    public async Task AQuestion_IsItsOwnEntry_NotAlsoABlockedOne()
    {
        var runner = new ScriptedRunner();
        runner.On("Alpha/Manager", async (run, ct) =>
        {
            await run.BlockedAsync("waiting for you", ct: ct);
            await run.NeedsDecisionAsync("Ship or fix?", ct);
            return RunResult.Ok;
        });
        var (db, clock, engine) = await Start(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Manager", "go", ct: Ct);
            await Quiet(engine);
            await engine.CheckStallsAsync(clock.Now, Ct);
            Assert.Empty(engine.BlockedOnPersonNow());
            Assert.Equal(1, (await Call(engine, db, "app.overview"))["needsYou"]!.GetValue<int>());
        }
    }
}
