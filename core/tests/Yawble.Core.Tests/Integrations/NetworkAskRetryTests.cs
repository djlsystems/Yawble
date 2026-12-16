using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Xunit;
using MemberRef = Yawble.Core.Bus.MemberRef;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// Allowing a host retries inside the blocked member's open card or run. The note goes to the member
/// itself in that deliverable (no new deliverable, no Manager wake); notices within 30 s are one note per receiver; only
/// when nothing is open for the member is the Manager told, in a new deliverable marked as the retry of the blocked card
/// (payload retryOfCards), which the board records on that card and never makes a card of. Fakes only: a temporary
/// database (TestTemp's TempDb) with the rows the lookup reads, a fake clock and recording tells.
/// </summary>
public sealed class NetworkAskRetryTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly FakeTimers _time = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly List<(string Team, string Member, string Text, long? Causation, JsonObject? Extra)> _told = [];
    private readonly NetworkAskService _asks;
    private readonly long _alpha, _beta, _priya, _bo, _wren;

    public NetworkAskRetryTests()
    {
        var policies = new PolicyStore(_db.ConnectionString);
        var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
        _asks = new NetworkAskService(_db.ConnectionString,
            new StoreNetworkPolicy(policies, (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout)),
            (team, member, text, causation, _) =>
            {
                lock (_told) _told.Add((team, member, text, causation, null));
                return Task.CompletedTask;
            },
            _time.Clock)
        {
            NoticeDelay = _time.Delay,
            RetryTell = (team, member, text, causation, extra, _) =>
            {
                lock (_told) _told.Add((team, member, text, causation, extra));
                return Task.CompletedTask;
            },
        };
        _alpha = Insert("INSERT INTO teams (name, created_at) VALUES ('Alpha', 't') RETURNING id;");
        _beta = Insert("INSERT INTO teams (name, created_at) VALUES ('Beta', 't') RETURNING id;");
        Member(_alpha, "Manager", "manager");
        _priya = Member(_alpha, "Priya", "member");
        _bo = Member(_alpha, "Bo", "member");
        Member(_beta, "Manager", "manager");
        _wren = Member(_beta, "Wren", "member");
    }

    public void Dispose() => _db.Dispose();

    // ------------------------------------------------------------------ rows

    private long Member(long team, string name, string role) =>
        Insert("INSERT INTO members (team_id, name, role, created_at) VALUES ($t, $n, $r, 't') RETURNING id;", ("$t", team), ("$n", name), ("$r", role));

    private long Card(string team, string member, long deliverable, string lane = Lanes.NeedsYou) =>
        Insert("INSERT INTO board_cards (team, member, title, status, lane, deliverable, created_at, updated_at) VALUES ($t, $m, 'Restore', 'blocked', $l, $d, 't', 't') RETURNING id;",
            ("$t", team), ("$m", member), ("$l", lane), ("$d", deliverable));

    /// <summary>A deliverable's head: open, or ended (its newest end after its newest instruction).</summary>
    private void Deliverable(long id, bool ended = false) =>
        Insert("INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr) VALUES ($d, 't', 't', 3, $d + 2, $e, $d + 1) RETURNING id;",
            ("$d", id), ("$e", ended ? id + 2 : DBNull.Value));

    private long Run(long member, long deliverable, string state = "running")
    {
        // The run's first message (runs.causation_seq references it).
        Insert("INSERT OR IGNORE INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES ($d, 'x', '{}', 'person', $d, 0, 't') RETURNING 0;", ("$d", deliverable));
        return Insert("INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES ($m, 1, $d, $d, 1, $s, 't', 't') RETURNING id;",
            ("$m", member), ("$d", deliverable), ("$s", state));
    }

    private void Exec(string sql, params (string, object)[] args) => Insert(sql + " RETURNING 0;", args);

    private long Insert(string sql, params (string, object)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    // ------------------------------------------------------------------ asks

    private MemberRef Ref(long id, long team, string teamName, string name) => new(id, team, teamName, name, MemberRole.Member);

    /// <summary>The member's request_host in its deliverable (causation: the deliverable's second message).</summary>
    private long Ask(MemberRef who, string host, long deliverable)
    {
        _asks.RequestFromAgent(who, host, "restore packages", deliverable, deliverable + 1);
        return _asks.Asks().Single(a => a.Member == who.Qualified && a.Host == host).Id;
    }

    private Task<JsonObject> AllowAsync(long id, string choice = NetworkAskChoices.Agent, bool domain = false) =>
        _asks.AnswerAsync(id, choice, null, Ct, domain);

    private MemberRef Priya => Ref(_priya, _alpha, "Alpha", "Priya");

    // ------------------------------------------------------------------ open work: the member is told

    [Fact]
    public async Task AllowingWhileTheCardIsOpen_TellsTheMemberInItsDeliverable_NotTheManager()
    {
        Deliverable(40);
        var card = Card("Alpha", "Priya", 40);
        var result = await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        Assert.Equal(["Alpha/Priya"], result["told"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty(_told); // the window is open

        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal(("Alpha", "Priya", 40L), (told.Team, told.Member, told.Causation)); // joins the deliverable: no new one
        Assert.Null(told.Extra);
        Assert.Equal("api.nuget.org is now allowed for Priya; retry what was blocked. It applies to runs that start from now on.", told.Text);

        // The board puts it on the member's card as new work: no other card.
        var store = new BoardStore(_db.ConnectionString);
        new BoardProjector(store).Apply(Instruction("Alpha/Priya", told.Text, null, seq: 45, deliverable: 40, causation: 40));
        Assert.Equal([card], store.Cards("Alpha").Select(c => c.Id));
        Assert.Equal(("queued", Lanes.Todo), (store.Card(card)!.Status, store.Card(card)!.Lane));
        Assert.Contains(store.Trail(card), t => t.Kind == "told" && t.Text.StartsWith("api.nuget.org is now allowed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AllowingWhileARunIsGoing_TellsTheMemberInTheRunsDeliverable()
    {
        Deliverable(50);
        Run(_priya, 50);
        _asks.Refused("Alpha/Priya", "registry.npmjs.org", "CONNECT", null); // the gateway's refusal: no deliverable
        await AllowAsync(_asks.Asks().Single().Id);
        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal(("Priya", 50L), (told.Member, told.Causation));
    }

    [Fact]
    public async Task ThreeApprovalsWithin30Seconds_AreOneNote()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40);
        await AllowAsync(Ask(Priya, "crl3.digicert.com", 40));
        _time.Advance(TimeSpan.FromSeconds(10));
        await AllowAsync(Ask(Priya, "ocsp.digicert.com", 40));
        _time.Advance(TimeSpan.FromSeconds(10));
        await AllowAsync(Ask(Priya, "crl4.digicert.com", 40));
        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.Empty(_told);

        _time.Advance(TimeSpan.FromSeconds(1)); // 30 s after the first

        var told = Assert.Single(_told);
        Assert.Equal("Priya", told.Member);
        Assert.Equal("crl3.digicert.com, ocsp.digicert.com and crl4.digicert.com are now allowed for Priya; retry what was blocked. " +
                     "They apply to runs that start from now on.", told.Text);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Single(_told);
    }

    [Fact]
    public async Task AGroupedAnswer_IsOneNote()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40);
        var first = Ask(Priya, "crl3.digicert.com", 40);
        var second = Ask(Priya, "ocsp.digicert.com", 40);
        await _asks.AnswerGroupAsync(first, [first, second], NetworkAskChoices.Agent, null, false, Ct);
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.StartsWith("crl3.digicert.com and ocsp.digicert.com are now allowed for Priya;", Assert.Single(_told).Text);
    }

    [Fact]
    public async Task OneDomainAllowEverywhere_TellsEachTeamsMember_InItsOwnWork()
    {
        Deliverable(40);
        Deliverable(60);
        Card("Alpha", "Priya", 40);
        Card("Beta", "Wren", 60);
        var priya = Ask(Priya, "crl3.digicert.com", 40);
        Ask(Ref(_wren, _beta, "Beta", "Wren"), "ocsp.digicert.com", 60);
        await AllowAsync(priya, NetworkAskChoices.Everywhere, domain: true);
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(2, _told.Count);
        Assert.Contains(_told, t => t is { Team: "Alpha", Member: "Priya", Causation: 40, Extra: null } && t.Text.StartsWith("*.digicert.com is now allowed for Priya;", StringComparison.Ordinal));
        Assert.Contains(_told, t => t is { Team: "Beta", Member: "Wren", Causation: 60, Extra: null } && t.Text.StartsWith("*.digicert.com is now allowed for Wren;", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ nothing open: the Manager, in a retry deliverable

    [Fact]
    public async Task AllowingAfterTheCardClosed_MakesOneRetryDeliverable_LinkedToTheCard_AndTheBoardMakesNoCard()
    {
        Deliverable(40, ended: true);
        var card = Card("Alpha", "Priya", 40, Lanes.Done);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal(("Alpha", "Manager"), (told.Team, told.Member));
        Assert.Null(told.Causation); // a new deliverable
        Assert.Equal([card], told.Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
        Assert.Equal($"api.nuget.org is now allowed for Priya; retry what was blocked. It applies to runs that start from now on. This retries card {card}.", told.Text);

        var store = new BoardStore(_db.ConnectionString);
        new BoardProjector(store).Apply(Instruction("Alpha/Manager", told.Text, told.Extra, seq: 90, deliverable: 90, causation: null));
        Assert.Equal([card], store.Cards("Alpha").Select(c => c.Id)); // no card of its own
        Assert.Equal([90L], store.Retries(card).Select(r => r.Deliverable));
        Assert.Contains(store.Trail(card), t => t.Kind == "retry" && t.Text.StartsWith("Retried in deliverable 90:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOpenCardInAClosedDeliverable_CountsAsNotOpen()
    {
        Deliverable(40, ended: true);
        var card = Card("Alpha", "Priya", 40, Lanes.NeedsYou);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal(("Manager", (long?)null), (told.Member, told.Causation));
        Assert.Equal([card], told.Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
    }

    [Fact]
    public async Task ACardInDone_InADeliverableStillOpen_TellsTheManagerThere_WithoutANewDeliverable()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40, Lanes.Done);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal(("Manager", (long?)40), (told.Member, told.Causation));
        Assert.Null(told.Extra);
    }

    [Fact]
    public async Task TwoMembersWithNothingOpen_AreOneManagerNote_RetryingBothCards()
    {
        Deliverable(40, ended: true);
        var priyaCard = Card("Alpha", "Priya", 40, Lanes.Done);
        var boCard = Card("Alpha", "Bo", 40, Lanes.Done);
        var id = Ask(Priya, "registry.npmjs.org", 40);
        Ask(Ref(_bo, _alpha, "Alpha", "Bo"), "registry.npmjs.org", 40);
        await AllowAsync(id, NetworkAskChoices.Team);
        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal("Manager", told.Member);
        Assert.StartsWith("registry.npmjs.org is now allowed for Priya and Bo; retry what was blocked.", told.Text);
        Assert.Equal([priyaCard, boCard], told.Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
    }

    [Fact]
    public async Task ARunThatEndsInsideTheWindow_WithItsCardClosed_GoesToTheManager()
    {
        Deliverable(40);
        var card = Card("Alpha", "Priya", 40, Lanes.InProgress);
        var run = Run(_priya, 40);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        Assert.Empty(_told);

        // Inside the window: the run ends, the card is handed back to Done and the deliverable is declared complete.
        Exec("UPDATE runs SET state = 'completed' WHERE id = $r", ("$r", run));
        Exec("UPDATE board_cards SET lane = 'done', status = 'handback' WHERE id = $c", ("$c", card));
        Exec("UPDATE deliverable_heads SET last_end = 50 WHERE id = 40");
        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal(("Manager", (long?)null), (told.Member, told.Causation));
        Assert.Equal([card], told.Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
    }

    [Fact]
    public async Task ARunThatEndsInsideTheWindow_WithItsCardStillOpen_StillTellsTheMember()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40, Lanes.NeedsYou);
        var run = Run(_priya, 40);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        Exec("UPDATE runs SET state = 'completed' WHERE id = $r", ("$r", run));
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(("Priya", (long?)40), (Assert.Single(_told).Member, _told[0].Causation));
    }

    [Fact]
    public async Task AMemberRemovedInsideTheWindow_IsToldNothing_AndNoRetryIsMade()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        new BoardStore(_db.ConnectionString).Unassign("Alpha", "Priya");
        Exec("DELETE FROM members WHERE id = $m", ("$m", _priya));
        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Empty(_told);
    }

    [Fact]
    public async Task AMemberRemovedBeforeTheAllow_IsNotTold_TheOtherMemberIs()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40);
        Card("Alpha", "Bo", 40);
        var id = Ask(Priya, "registry.npmjs.org", 40);
        Ask(Ref(_bo, _alpha, "Alpha", "Bo"), "registry.npmjs.org", 40);
        // Bo leaves the team: its waiting ask closes with it (BusStore.DeleteMember).
        using (var c = new SqliteConnection(_db.ConnectionString))
        {
            c.Open();
            NetworkAskService.CloseForRemovedMember(c, null, _bo, _alpha, "Alpha/Bo", "t");
        }
        Exec("DELETE FROM members WHERE id = $m", ("$m", _bo));
        await AllowAsync(id, NetworkAskChoices.Team);
        _time.Advance(TimeSpan.FromSeconds(30));

        var told = Assert.Single(_told);
        Assert.Equal("Priya", told.Member);
        Assert.Contains("allowed for Priya;", told.Text);
    }

    [Fact]
    public void ARetryWhoseCardsAreGone_IsAnOrdinaryInstruction()
    {
        var store = new BoardStore(_db.ConnectionString);
        new BoardProjector(store).Apply(Instruction("Alpha/Manager", "x is now allowed", new JsonObject { [NetworkAskService.RetryOfCards] = new JsonArray(9999) }, 70, 70, null));
        Assert.Equal("x is now allowed", Assert.Single(store.Cards("Alpha")).Title);
    }

    private static Message Instruction(string to, string text, JsonObject? extra, long seq, long deliverable, long? causation) =>
        new(seq, MessageTypes.InstructionPrefix + to, BatchText.InstructionPayload(text, extra), MessageTypes.PersonSource, deliverable, causation, causation is null ? 0 : 1,
            DateTimeOffset.UtcNow);
}

/// <summary>
/// The retry through the real bus and board (a scripted runner, a temporary database): a member blocked on a host whose
/// deliverable the person then closed; the allow starts the Manager's retry deliverable, and the Manager's board show
/// lists no card for it, only the blocked card, "retried in deliverable N"; board.card's retries name it. And with the
/// card open, the allow puts the note on the member's card in its own deliverable.
/// </summary>
public sealed class NetworkAskRetryBoardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NetworkAskService Asks(TempDb db, BusEngine bus)
    {
        var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
        return new NetworkAskService(db.ConnectionString,
            new StoreNetworkPolicy(new PolicyStore(db.ConnectionString), (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout)),
            (team, member, text, causation, ct) => bus.PersonTellAsync(team, member, text, causation, ct))
        {
            NoticeWindow = TimeSpan.Zero,
            RetryTell = (team, member, text, causation, extra, ct) => bus.PersonTellAsync(team, member, text, causation, ct, extra),
        };
    }

    [Fact]
    public async Task AfterTheDeliverableClosed_TheRetryDeliverable_IsShownOnTheBlockedCard_NotAsACard()
    {
        using var db = new TempDb();
        var store = new BoardStore(db.ConnectionString);
        BoardService? service = null;
        NetworkAskService? asks = null;
        string? shown = null, cardShown = null;
        long? retryDeliverable = null;
        var runner = new ScriptedRunner()
            .On("payments/Ada", async (run, ct) =>
            {
                if (run.Prompt.Contains("Restore the packages", StringComparison.Ordinal))
                {
                    asks!.RequestFromAgent(run.Member, "api.nuget.org", "restore NuGet packages", run.Deliverable, run.Causation);
                    await run.BlockedAsync("api.nuget.org", ct: ct);
                }
                return RunResult.Ok;
            })
            .On("payments/Manager", async (run, ct) =>
            {
                if (run.Prompt.Contains("This retries card", StringComparison.Ordinal))
                {
                    retryDeliverable = run.Deliverable;
                    var card = store.Cards("payments").Single(c => c.Member == "Ada");
                    cardShown = await service!.BoardToolAsync(run, new JsonObject { ["action"] = "show", ["card"] = card.Id }, ct);
                    shown = await service.BoardToolAsync(run, new JsonObject { ["action"] = "show" }, ct);
                }
                return RunResult.Ok;
            });
        await using var bus = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        service = new BoardService(store, bus);
        asks = Asks(db, bus);
        await bus.CreateTeamAsync("payments", "Manager", "claude", null, Ct);
        await bus.AddMemberAsync("payments", "Ada", ct: Ct);
        await bus.StartAsync(Ct);

        var first = await bus.PersonTellAsync("payments", "Ada", "Restore the packages", ct: Ct);
        await Wait.UntilAsync(async () => asks.Asks().Count == 1 && (await bus.MessagesFromAsync(0, 200, Ct)).Any(m => m.Type == MessageTypes.Blocked), "Ada asked and was blocked");
        await bus.CloseDeliverableAsync("payments", first.CorrelationId, "closed by the person", Ct);
        await service.ProjectAsync(Ct);
        var card = Assert.Single(store.Cards("payments"));
        Assert.Equal(Lanes.Done, card.Lane);

        await asks.AnswerAsync(asks.Asks().Single().Id, NetworkAskChoices.Agent, null, Ct);
        await Wait.UntilAsync(() => shown is not null, "the Manager read the board in the retry deliverable");

        Assert.NotEqual(first.CorrelationId, retryDeliverable);
        var lines = shown!.Split('\n').Where(l => l.TrimStart().StartsWith("card ", StringComparison.Ordinal)).ToList();
        var line = Assert.Single(lines); // the blocked card only: the retry is not a card of its own
        Assert.Contains($"card {Yawble.Core.Teams.Ident.Format("PAY", Yawble.Core.Teams.IdentKind.Card, card.Id)}:", line);
        var retryShown = Yawble.Core.Teams.Ident.Format("PAY", Yawble.Core.Teams.IdentKind.Deliverable, retryDeliverable!.Value);
        Assert.Contains($"(retried in deliverable {retryShown})", line);
        Assert.Contains($"retried in deliverable {retryShown} (a host the person allowed after it was blocked)", cardShown);
        Assert.Contains("retry: Retried in deliverable", cardShown);

        var json = (JsonObject)(await service.DispatchAsync("board.card", new JsonObject { ["id"] = card.Id }, Ct))!;
        var retry = Assert.Single(json["retries"]!.AsArray());
        Assert.Equal(retryDeliverable, WireId.Number(retry!["deliverable"]));
        var payload = (await bus.MessagesFromAsync(0, 500, Ct)).Single(m => m.Seq == retryDeliverable).Payload;
        Assert.Contains($"\"retryOfCards\":[{card.Id}]", payload);
    }

    [Fact]
    public async Task WithTheCardOpen_TheNoteGoesOnTheMembersCard_InItsDeliverable()
    {
        using var db = new TempDb();
        var store = new BoardStore(db.ConnectionString);
        NetworkAskService? asks = null;
        var runs = 0;
        var runner = new ScriptedRunner().On("payments/Ada", async (run, ct) =>
        {
            if (Interlocked.Increment(ref runs) == 1)
            {
                asks!.RequestFromAgent(run.Member, "api.nuget.org", "restore NuGet packages", run.Deliverable, run.Causation);
                await run.BlockedAsync("api.nuget.org", ct: ct);
            }
            return RunResult.Ok;
        });
        await using var bus = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        var service = new BoardService(store, bus);
        asks = Asks(db, bus);
        await bus.CreateTeamAsync("payments", "Manager", "claude", null, Ct);
        await bus.AddMemberAsync("payments", "Ada", ct: Ct);
        await bus.StartAsync(Ct);

        var first = await bus.PersonTellAsync("payments", "Ada", "Restore the packages", ct: Ct);
        await Wait.UntilAsync(async () => asks.Asks().Count == 1 && (await bus.MessagesFromAsync(0, 200, Ct)).Any(m => m.Type == MessageTypes.Blocked), "Ada asked and was blocked");
        await service.ProjectAsync(Ct);
        Assert.Equal(Lanes.NeedsYou, Assert.Single(store.Cards("payments")).Lane);

        var answer = await asks.AnswerAsync(asks.Asks().Single().Id, NetworkAskChoices.Agent, null, Ct);
        Assert.Equal(["payments/Ada"], answer["told"]!.AsArray().Select(n => n!.GetValue<string>()));
        await Wait.UntilAsync(() => Volatile.Read(ref runs) >= 2, "Ada was woken to retry");

        var messages = await bus.MessagesFromAsync(0, 500, Ct);
        var note = messages.Single(m => m.Type == "agent.instruction.payments/Ada" && m.Payload.Contains("is now allowed", StringComparison.Ordinal));
        Assert.Equal(first.CorrelationId, note.CorrelationId); // inside the blocked card's deliverable
        Assert.DoesNotContain(messages, m => m.Type == "agent.instruction.payments/Manager" && m.Payload.Contains("is now allowed", StringComparison.Ordinal));
        await service.ProjectAsync(Ct);
        var card = Assert.Single(store.Cards("payments"));
        Assert.Contains(store.Trail(card.Id), t => t.Kind == "told" && t.Text.StartsWith("api.nuget.org is now allowed for Ada", StringComparison.Ordinal));
    }
}
