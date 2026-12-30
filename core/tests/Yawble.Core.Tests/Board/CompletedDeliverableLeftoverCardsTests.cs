using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Board;

/// <summary>
/// A deliverable declared complete with a card left out of Done is raised once in Needs you: one entry per deliverable
/// naming its cards and lanes, never a second one for the same card and completion, never one for a card waiting on the
/// person, none when every card is in Done or the deliverable was closed or expired; it goes when the card is moved to
/// Done or worked again, and a reopen that completes again raises only the cards still out of Done. The projector is fed
/// hand-made messages shaped like BusEngine's; app.overview is read over a real engine and board service. Fakes only.
/// </summary>
public class CompletedDeliverableLeftoverCardsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private long _seq = 100;

    private Message M(string type, object payload, string source, long deliverable) =>
        new(++_seq, type, JsonSerializer.Serialize(payload), source, deliverable, null, 0, DateTimeOffset.UtcNow);

    private Message Claim(string member, long card, long deliverable) =>
        new(++_seq, "agent.instruction.payments/" + member, new JsonObject { ["text"] = "work card " + card, ["card"] = card }.ToJsonString(),
            "payments/Manager", deliverable, null, 0, DateTimeOffset.UtcNow);

    private Message Complete(long deliverable) => M(MessageTypes.DeliverableCompleted, new { delivered = "all done" }, "payments/Manager", deliverable);

    private static (TempDb Db, BoardStore Store, BoardProjector P) Board()
    {
        var db = new TempDb().WithTeams("payments");
        var store = new BoardStore(db.ConnectionString);
        var testers = new HashSet<string>(["TesterWren"], StringComparer.OrdinalIgnoreCase);
        return (db, store, new BoardProjector(store) { TestersOf = team => team == "payments" ? testers : new HashSet<string>() });
    }

    private static IReadOnlyList<TrailRow> Raises(BoardStore store, long card) =>
        [.. store.Trail(card).Where(t => t.Kind == LeftOutCards.TrailKind)];

    [Fact]
    public void CompletionWithACardInProgress_RaisesOneEntryNamingTheCardAndItsLane()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var verify = store.AddCard("payments", null, "B002", "Verify the fix", "spec", "queued", Lanes.Todo, 20);
        var fix = store.AddCard("payments", null, "B002", "Fix it", "spec", "queued", Lanes.Todo, 20);
        p.Apply(Claim("TesterWren", verify.Id, 20));
        p.Apply(M(MessageTypes.Progress, new { status = "testing" }, "payments/TesterWren", 20));
        p.Apply(Claim("DeveloperPriya", fix.Id, 20));
        p.Apply(M(MessageTypes.Handback, new { delivered = "fixed" }, "payments/DeveloperPriya", 20));

        p.Apply(Complete(20));

        Assert.Equal(Lanes.InProgress, store.Card(verify.Id)!.Lane);
        var raise = Assert.Single(Raises(store, verify.Id));
        Assert.Equal(BoardProjector.BoardSource, raise.Source);
        Assert.Equal("Raised in Needs You: deliverable 20 completed but this card is still In Progress. Move it to Done, or give it to a member to finish.", raise.Text);
        Assert.Empty(Raises(store, fix.Id));
        // The tester rule's own comment is still there, as before.
        Assert.Contains(store.Trail(verify.Id), t => t.Kind == "comment" && t.Text.StartsWith("Left out of Done", StringComparison.Ordinal));

        var entry = Assert.Single(LeftOutCards.Entries(store));
        Assert.Equal(("payments", 20L), (entry.Team, entry.Deliverable));
        Assert.Equal($"Card {verify.Id} was left In Progress when deliverable 20 completed: move it to Done or give it back to a member.", entry.Title);
        Assert.Equal(verify.Id, Assert.Single(entry.Cards).Id);
        Assert.Equal(BoardStore.Time(raise.At), entry.At);
        Assert.Equal(1, p.LeftOutRaised);
    }

    [Fact]
    public void EveryCardInDone_RaisesNothing()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var verify = store.AddCard("payments", null, null, "Verify", "spec", "queued", Lanes.Todo, 21);
        var fix = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 21);
        p.Apply(Claim("DeveloperPriya", fix.Id, 21));
        p.Apply(M(MessageTypes.Handback, new { delivered = "fixed" }, "payments/DeveloperPriya", 21));
        p.Apply(Claim("TesterWren", verify.Id, 21));
        p.Apply(M(MessageTypes.Handback, new { delivered = "12 passed" }, "payments/TesterWren", 21));

        p.Apply(Complete(21));

        Assert.All(store.CardsOfDeliverable(21), c => Assert.Equal(Lanes.Done, c.Lane));
        Assert.Empty(Raises(store, verify.Id));
        Assert.Empty(Raises(store, fix.Id));
        Assert.Empty(LeftOutCards.Entries(store));
        Assert.Equal(0, p.LeftOutRaised);
    }

    [Theory]
    [InlineData(MessageTypes.Blocked, "reason")]
    [InlineData(MessageTypes.NeedsDecision, "question")]
    public void AMembersCardWaitingOnThePerson_IsNotRaisedAgain(string type, string field)
    {
        var (db, store, p) = Board();
        using var _ = db;
        var fix = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 22);
        p.Apply(Claim("DeveloperPriya", fix.Id, 22));
        p.Apply(M(type, new Dictionary<string, string> { [field] = "which database?" }, "payments/DeveloperPriya", 22));
        Assert.Equal(Lanes.NeedsYou, store.Card(fix.Id)!.Lane);

        p.Apply(Complete(22));

        Assert.Equal(Lanes.Done, store.Card(fix.Id)!.Lane); // it ends with the deliverable, never raised
        Assert.Empty(Raises(store, fix.Id));
        Assert.Empty(LeftOutCards.Entries(store));
    }

    [Fact]
    public void WithAWaitingCardAndAnUntestedOne_TheEntryNamesOnlyTheUntestedOne()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var fix = store.AddCard("payments", null, null, "Fix", "spec", "queued", Lanes.Todo, 23);
        var verify = store.AddCard("payments", null, null, "Verify", "spec", "queued", Lanes.Todo, 23);
        p.Apply(Claim("DeveloperPriya", fix.Id, 23));
        p.Apply(M(MessageTypes.Blocked, new { reason = "no key" }, "payments/DeveloperPriya", 23));
        p.Apply(Claim("TesterWren", verify.Id, 23));

        p.Apply(Complete(23));

        var entry = Assert.Single(LeftOutCards.Entries(store));
        Assert.Equal(verify.Id, Assert.Single(entry.Cards).Id);
        Assert.Equal($"Card {verify.Id} was left To Do when deliverable 23 completed: move it to Done or give it back to a member.", entry.Title);
    }

    [Fact]
    public void ASecondCompletionSignal_DoesNotRaiseAgain()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var verify = store.AddCard("payments", null, null, "Verify", "spec", "queued", Lanes.Todo, 24);
        p.Apply(Claim("TesterWren", verify.Id, 24));
        p.Apply(M(MessageTypes.Progress, new { status = "testing" }, "payments/TesterWren", 24));

        p.Apply(Complete(24));
        p.Apply(Complete(24));

        Assert.Single(Raises(store, verify.Id));
        Assert.Single(LeftOutCards.Entries(store));
        Assert.Equal(1, p.LeftOutRaised);
    }

    [Fact]
    public void TwoCardsLeftOut_AreOneEntry_NamingEachWithItsLane()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var a = store.AddCard("payments", null, null, "Verify login", "spec", "queued", Lanes.Todo, 25);
        var b = store.AddCard("payments", null, null, "Verify logout", "spec", "queued", Lanes.Todo, 25);
        p.Apply(Claim("TesterWren", a.Id, 25));
        p.Apply(M(MessageTypes.Progress, new { status = "testing" }, "payments/TesterWren", 25));
        p.Apply(Claim("TesterWren", b.Id, 25));

        p.Apply(Complete(25));

        var entry = Assert.Single(LeftOutCards.Entries(store));
        var la = store.Card(a.Id)!.Lane;
        var lb = store.Card(b.Id)!.Lane;
        Assert.Equal($"Cards {a.Id} ({LeftOutCards.LaneLabel(la)}) and {b.Id} ({LeftOutCards.LaneLabel(lb)}) were left out of Done when deliverable 25 completed: move them to Done or give them back to a member.",
            entry.Title);
        Assert.Equal(2, p.LeftOutRaised);
    }

    [Fact]
    public void TheEntryGoes_WhenTheCardIsMovedToDone()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var verify = store.AddCard("payments", null, null, "Verify", "spec", "queued", Lanes.Todo, 26);
        p.Apply(Claim("TesterWren", verify.Id, 26));
        p.Apply(Complete(26));
        Assert.Single(LeftOutCards.Entries(store));

        store.Save(store.Card(verify.Id)! with { Status = "done", Lane = Lanes.Done, Placed = true });

        Assert.Empty(LeftOutCards.Entries(store));
    }

    [Fact]
    public void AReopenThatCompletesAgain_RaisesOnlyTheCardsStillOutOfDone()
    {
        var (db, store, p) = Board();
        using var _ = db;
        var a = store.AddCard("payments", null, null, "Verify login", "spec", "queued", Lanes.Todo, 27);
        var b = store.AddCard("payments", null, null, "Verify logout", "spec", "queued", Lanes.Todo, 27);
        p.Apply(Claim("TesterWren", a.Id, 27));
        p.Apply(Claim("TesterWren", b.Id, 27));
        p.Apply(Complete(27));
        Assert.Equal(2, LeftOutCards.Entries(store).Single().Cards.Count);

        // Reopened: both are told again, so neither stands while the work goes on.
        p.Apply(Claim("TesterWren", a.Id, 27));
        p.Apply(M(MessageTypes.Handback, new { delivered = "login: 4 passed" }, "payments/TesterWren", 27));
        p.Apply(Claim("TesterWren", b.Id, 27));
        p.Apply(M(MessageTypes.Progress, new { status = "testing logout" }, "payments/TesterWren", 27));
        Assert.Empty(LeftOutCards.Entries(store));

        p.Apply(Complete(27));

        Assert.Equal(Lanes.Done, store.Card(a.Id)!.Lane);
        Assert.Single(Raises(store, a.Id)); // only the first completion's
        Assert.Equal(2, Raises(store, b.Id).Count); // still out of Done, worked since: raised again
        var entry = Assert.Single(LeftOutCards.Entries(store));
        Assert.Equal(b.Id, Assert.Single(entry.Cards).Id);
    }

    [Theory]
    [InlineData(MessageTypes.DeliverableClosed)]
    [InlineData(MessageTypes.DeliverableExpired)]
    public void AClosedOrExpiredDeliverable_RaisesNothing(string type)
    {
        var (db, store, p) = Board();
        using var _ = db;
        var verify = store.AddCard("payments", null, null, "Verify", "spec", "queued", Lanes.Todo, 28);
        p.Apply(Claim("TesterWren", verify.Id, 28));

        p.Apply(M(type, new { reason = "not needed" }, "payments/Manager", 28));

        Assert.Empty(Raises(store, verify.Id));
        Assert.Empty(LeftOutCards.Entries(store));
    }

    // ------------------------------------------------------------------ the board service and app.overview

    [Fact]
    public async Task TheBoardService_TellsOnceWhenACardIsRaised_AndAppOverviewCountsAndListsIt()
    {
        using var db = new TempDb();
        var bus = new BusStore(db.ConnectionString);
        await using var engine = new BusEngine(bus, new ScriptedRunner(), new BusOptions { IdleOffer = false });
        await engine.CreateTeamAsync("payments", ct: Ct);
        await engine.AddMemberAsync("payments", "TesterWren", ct: Ct);
        var store = new BoardStore(db.ConnectionString);
        var board = new BoardService(store, engine);
        engine.Board = board;
        var told = 0;
        board.LeftOutChanged = () => told++;

        var verify = store.AddCard("payments", null, null, "Verify the fix", "spec", "queued", Lanes.Todo, null);
        var d = bus.Append(new NewMessage(MessageTypes.InstructionPrefix + "payments/TesterWren",
            new JsonObject { ["text"] = "work card", ["card"] = verify.Id }.ToJsonString(), "payments/Manager", null)).Seq;
        bus.Append(new NewMessage(MessageTypes.Progress, """{"status":"testing"}""", "payments/TesterWren", d));
        await board.ProjectAsync(Ct);
        Assert.Equal(0, told);

        bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done"}""", "payments/Manager", d));
        await board.ProjectAsync(Ct);
        Assert.Equal(1, told);
        bus.Append(new NewMessage(MessageTypes.DeliverableCompleted, """{"delivered":"done again"}""", "payments/Manager", d));
        await board.ProjectAsync(Ct);
        Assert.Equal(1, told); // no second raise, nothing settled

        var overview = (await OverviewAsync(engine, db))!.AsObject();
        Assert.Equal(1, overview["needsYou"]!.GetValue<int>());
        var alert = Assert.Single(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "card")!;
        Assert.Equal($"Card {verify.Id} was left In Progress when deliverable {d} completed: move it to Done or give it back to a member.", alert["title"]!.GetValue<string>());
        Assert.Equal(verify.Id, WireId.Number(alert["cardId"]));
        Assert.Equal(verify.Id, WireId.Number(overview["newest"]!["cardId"]));
        Assert.Equal("payments", alert["team"]!.GetValue<string>());

        // The person moves it to Done: the entry goes, and the screens are told on the board's next page.
        store.Save(store.Card(verify.Id)! with { Status = "done", Lane = Lanes.Done, Placed = true });
        bus.Append(new NewMessage(MessageTypes.Progress, """{"status":"idle"}""", "payments/Manager", d));
        await board.ProjectAsync(Ct);
        Assert.Equal(2, told);
        overview = (await OverviewAsync(engine, db))!.AsObject();
        Assert.Equal(0, overview["needsYou"]!.GetValue<int>());
        Assert.DoesNotContain(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "card");
    }

    [Fact]
    public async Task APersonsMove_AndTheManagersMove_TellTheScreensAtOnce_AndTheAlertNamesWhatIsLeft()
    {
        using var db = new TempDb();
        var runner = new ScriptedRunner();
        var store = new BoardStore(db.ConnectionString);
        BoardService board = null!;
        var moved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        long managerCard = 0;
        var told = 0;
        var toldByTheMove = 0;
        runner.On("payments/Manager", async (run, ct) =>
        {
            if (managerCard == 0 || moved.Task.IsCompleted) return RunResult.Ok;
            try
            {
                await board.ProjectAsync(ct);
                var before = told;
                var said = await board.BoardToolAsync(run, new JsonObject { ["action"] = "move", ["card"] = managerCard, ["lane"] = "done", ["note"] = "no test needed" }, ct);
                toldByTheMove = told - before;
                moved.TrySetResult(said);
            }
            catch (Exception e) { moved.TrySetException(e); }
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        board = new BoardService(store, engine);
        engine.Board = board;
        var teamId = await engine.CreateTeamAsync("payments", "Manager", "claude", null, Ct);
        await engine.AddMemberAsync(teamId, "TesterWren", "claude", Ct);
        board.LeftOutChanged = () => Interlocked.Increment(ref told);

        // Three cards of a completed deliverable raised as left out.
        CardRow Raised(string member, string status)
        {
            var card = store.AddCard("payments", member, null, "Verify", "spec", status, Lanes.Todo, 60);
            store.AddTrail(card.Id, "Manager", "assigned", $"Assigned to {member}: verify");
            store.AddTrail(card.Id, BoardProjector.BoardSource, LeftOutCards.TrailKind, "raised");
            return card;
        }
        var first = Raised("TesterWren", "queued");
        var second = Raised("TesterWren", "completed");
        var third = Raised("TesterWren", "queued");
        store.AddTrail(second.Id, "TesterWren", "run ended", "run ended (no hand-back, exit -1)");
        store.EndCardsOf(60, "completed", DateTimeOffset.UtcNow.ToString("O"));

        var alert = await CardAlertAsync(engine, db);
        Assert.Equal(
            [(first.Id, "Nobody started it."), (second.Id, "TesterWren's run was cut off before it finished."), (third.Id, "Nobody started it.")],
            CardsOf(alert));
        var hint = (await board.DispatchAsync("board.card", new JsonObject { ["id"] = second.Id }, Ct))!["waiting"]!["hint"]!.GetValue<string>();
        Assert.Equal("TesterWren's run was cut off before it finished. Move it to Done, or give it back to a member to work it again.", hint);

        var was = told;
        await board.DispatchAsync("board.move", new JsonObject { ["id"] = first.Id, ["lane"] = "done" }, Ct);
        Assert.True(told > was, "board.move did not tell the screens");
        alert = await CardAlertAsync(engine, db);
        Assert.Equal([second.Id, third.Id], CardsOf(alert).Select(c => c.Id));

        was = told;
        await board.DispatchAsync("board.edit", new JsonObject { ["id"] = third.Id, ["status"] = "done" }, Ct);
        Assert.True(told > was, "board.edit did not tell the screens");
        alert = await CardAlertAsync(engine, db);
        Assert.Equal([second.Id], CardsOf(alert).Select(c => c.Id));
        Assert.Equal(second.Id, WireId.Number(alert["cardId"]));

        managerCard = second.Id;
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("payments", "Manager", "close it", ct: Ct);
        Assert.StartsWith("ok:", await moved.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(1, toldByTheMove);
        Assert.Empty(board.LeftOutEntries());
    }

    private static async Task<JsonNode> CardAlertAsync(BusEngine engine, TempDb db) =>
        Assert.Single((await OverviewAsync(engine, db))!["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "card")!;

    private static List<(long Id, string Why)> CardsOf(JsonNode alert) =>
        [.. alert["cards"]!.AsArray().Select(c => (WireId.Number(c!["id"]), c!["why"]!.GetValue<string>()))];

    private static async Task<JsonNode?> OverviewAsync(BusEngine engine, TempDb db)
    {
        var terminals = new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(engine, new PolicyStore(db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, engine), terminals, 16_384);
        var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
        return await rpc.DispatchAsync("app.overview", null, Ct);
    }
}
