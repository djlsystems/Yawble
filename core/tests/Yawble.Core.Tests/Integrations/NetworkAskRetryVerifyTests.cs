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
/// A tester's verify of the retry in place: allowing a host retries in the blocked member's open card or run (no new
/// deliverable), notices within 30 s are one note per receiver, and only with nothing open the Manager gets one new
/// deliverable whose first instruction carries retryOfCards, which the board records (board_card_retries, a "retry" trail
/// line, board.card / board.list "retries") and never makes a card of. Bypass inputs for retryOfCards: a card of another
/// team, a missing card, a non-array, ids as strings, duplicates. Fakes only: TestTemp's TempDb, a fake clock, recording tells.
/// </summary>
public sealed class NetworkAskRetryVerifyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempDb _db = new();
    private readonly FakeTimers _time = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));
    private readonly List<(string Team, string Member, string Text, long? Causation, JsonObject? Extra)> _told = [];
    private readonly NetworkAskService _asks;
    private readonly long _alpha, _beta, _priya, _bo, _wren;

    public NetworkAskRetryVerifyTests()
    {
        var layout = PolicyFixtures.Layout(TargetOs.Windows, AgentCli.Claude);
        _asks = new NetworkAskService(_db.ConnectionString,
            new StoreNetworkPolicy(new PolicyStore(_db.ConnectionString), (_, _) => Task.FromResult(layout), _ => Task.FromResult<RunLayout?>(layout)),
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

    private long Member(long team, string name, string role) =>
        Insert("INSERT INTO members (team_id, name, role, created_at) VALUES ($t, $n, $r, 't') RETURNING id;", ("$t", team), ("$n", name), ("$r", role));

    private long Card(string team, string member, long deliverable, string lane = Lanes.NeedsYou) =>
        Insert("INSERT INTO board_cards (team, member, title, status, lane, deliverable, created_at, updated_at) VALUES ($t, $m, 'Restore', 'blocked', $l, $d, '2026-12-02T11:00:00Z', '2026-12-02T11:00:00Z') RETURNING id;",
            ("$t", team), ("$m", member), ("$l", lane), ("$d", deliverable));

    private void Deliverable(long id, bool ended = false) =>
        Insert("INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr) VALUES ($d, 't', 't', 3, $d + 2, $e, $d + 1) RETURNING id;",
            ("$d", id), ("$e", ended ? id + 2 : DBNull.Value));

    private long Run(long member, long deliverable, string state = "running")
    {
        Insert("INSERT OR IGNORE INTO messages (seq, type, payload, source, correlation_id, depth, occurred_at) VALUES ($d, 'x', '{}', 'person', $d, 0, 't') RETURNING 0;", ("$d", deliverable));
        return Insert("INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES ($m, 1, $d, $d, 1, $s, 't', 't') RETURNING id;",
            ("$m", member), ("$d", deliverable), ("$s", state));
    }

    private long Insert(string sql, params (string, object)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private long Count(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static MemberRef Ref(long id, long team, string teamName, string name) => new(id, team, teamName, name, MemberRole.Member);

    private MemberRef Priya => Ref(_priya, _alpha, "Alpha", "Priya");
    private MemberRef Bo => Ref(_bo, _alpha, "Alpha", "Bo");
    private MemberRef Wren => Ref(_wren, _beta, "Beta", "Wren");

    private long Ask(MemberRef who, string host, long deliverable)
    {
        _asks.RequestFromAgent(who, host, "restore packages", deliverable, deliverable + 1);
        return _asks.Asks().Single(a => a.Member == who.Qualified && a.Host == host).Id;
    }

    private Task<JsonObject> AllowAsync(long id, string choice = NetworkAskChoices.Agent) => _asks.AnswerAsync(id, choice, null, Ct);

    private static Message Instruction(string to, string text, JsonNode? retryOfCards, long seq, long? causation = null, bool omit = false)
    {
        var extra = omit ? null : new JsonObject { [NetworkAskService.RetryOfCards] = retryOfCards };
        return new(seq, MessageTypes.InstructionPrefix + to, BatchText.InstructionPayload(text, extra), MessageTypes.PersonSource, causation ?? seq, causation,
            causation is null ? 0 : 1, DateTimeOffset.UtcNow);
    }

    // ------------------------------------------------------------------ retry in place

    [Fact]
    public async Task AllowWithTheCardOpen_TellsTheMemberInThatDeliverable_NoNewDeliverable_NoManager_NoMarker()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        _time.Advance(TimeSpan.FromSeconds(30));
        var told = Assert.Single(_told);
        Assert.Equal(("Alpha", "Priya", (long?)40, (JsonObject?)null), (told.Team, told.Member, told.Causation, told.Extra));
        Assert.DoesNotContain(_told, t => t.Member == "Manager");
    }

    [Fact]
    public async Task AllowWhileARunIsGoing_WithNoCard_TellsTheMemberInTheRunsDeliverable()
    {
        Deliverable(50);
        Run(_priya, 50);
        await AllowAsync(Ask(Priya, "registry.npmjs.org", 50));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(("Priya", (long?)50), (Assert.Single(_told).Member, _told[0].Causation));
    }

    [Fact]
    public async Task AFailedRunWithItsCardDone_IsNotOpenWork_TheManagerGetsTheRetry()
    {
        Deliverable(50, ended: true);
        Run(_priya, 50, state: "failed");
        var card = Card("Alpha", "Priya", 50, Lanes.Done);
        await AllowAsync(Ask(Priya, "registry.npmjs.org", 50));
        _time.Advance(TimeSpan.FromSeconds(30));
        var told = Assert.Single(_told);
        Assert.Equal(("Manager", (long?)null), (told.Member, told.Causation));
        Assert.Equal([card], told.Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
    }

    // ------------------------------------------------------------------ 30 s batching per receiver

    [Fact]
    public async Task Batching_IsThirtySecondsFromTheFirst_ThenANewWindow()
    {
        Deliverable(40);
        Card("Alpha", "Priya", 40);
        await AllowAsync(Ask(Priya, "a.example", 40));
        _time.Advance(TimeSpan.FromSeconds(29));
        await AllowAsync(Ask(Priya, "b.example", 40));
        Assert.Empty(_told);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.StartsWith("a.example and b.example are now allowed for Priya;", Assert.Single(_told).Text);

        await AllowAsync(Ask(Priya, "c.example", 40)); // after the first window closed: its own
        _time.Advance(TimeSpan.FromSeconds(29));
        Assert.Single(_told);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, _told.Count);
        Assert.StartsWith("c.example is now allowed for Priya;", _told[1].Text);
    }

    [Fact]
    public async Task Batching_IsPerReceiver_TwoMembersWithOpenCards_AreTwoNotes()
    {
        Deliverable(40);
        Deliverable(60);
        Card("Alpha", "Priya", 40);
        Card("Alpha", "Bo", 60);
        await AllowAsync(Ask(Priya, "a.example", 40));
        await AllowAsync(Ask(Bo, "b.example", 60));
        await AllowAsync(Ask(Priya, "c.example", 40));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(2, _told.Count);
        Assert.Contains(_told, t => t is { Member: "Priya", Causation: 40 } && t.Text.StartsWith("a.example and c.example are now allowed for Priya;", StringComparison.Ordinal));
        Assert.Contains(_told, t => t is { Member: "Bo", Causation: 60 } && t.Text.StartsWith("b.example is now allowed for Bo;", StringComparison.Ordinal));
        Assert.DoesNotContain(_told, t => t.Member == "Manager");
    }

    [Fact]
    public async Task ManagerFallback_ThreeAllowsWithin30s_AreOneNewDeliverable()
    {
        Deliverable(40, ended: true);
        var card = Card("Alpha", "Priya", 40, Lanes.Done);
        await AllowAsync(Ask(Priya, "a.example", 40));
        _time.Advance(TimeSpan.FromSeconds(10));
        await AllowAsync(Ask(Priya, "b.example", 40));
        _time.Advance(TimeSpan.FromSeconds(10));
        await AllowAsync(Ask(Priya, "c.example", 40));
        _time.Advance(TimeSpan.FromSeconds(10));
        var told = Assert.Single(_told);
        Assert.Equal(("Manager", (long?)null), (told.Member, told.Causation));
        Assert.Equal([card], told.Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
        Assert.EndsWith($"This retries card {card}.", told.Text);
        _time.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(_told);
    }

    [Fact]
    public async Task TwoTeams_NothingOpen_EachManagerGetsItsOwnRetry_NamingOnlyItsCard()
    {
        Deliverable(40, ended: true);
        Deliverable(60, ended: true);
        var alphaCard = Card("Alpha", "Priya", 40, Lanes.Done);
        var betaCard = Card("Beta", "Wren", 60, Lanes.Done);
        await AllowAsync(Ask(Priya, "a.example", 40));
        await AllowAsync(Ask(Wren, "b.example", 60));
        _time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(2, _told.Count);
        Assert.Equal([alphaCard], _told.Single(t => t.Team == "Alpha").Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
        Assert.Equal([betaCard], _told.Single(t => t.Team == "Beta").Extra![NetworkAskService.RetryOfCards]!.AsArray().Select(n => n!.GetValue<long>()));
    }

    // ------------------------------------------------------------------ the board: no card, a retry row, a trail line

    [Fact]
    public async Task TheManagersRetryInstruction_MakesNoCard_AddsARetryRowAndATrailLine()
    {
        Deliverable(40, ended: true);
        var card = Card("Alpha", "Priya", 40, Lanes.Done);
        await AllowAsync(Ask(Priya, "api.nuget.org", 40));
        _time.Advance(TimeSpan.FromSeconds(30));
        var told = Assert.Single(_told);

        var store = new BoardStore(_db.ConnectionString);
        var projector = new BoardProjector(store);
        projector.Apply(new Message(90, MessageTypes.InstructionPrefix + "Alpha/Manager", BatchText.InstructionPayload(told.Text, told.Extra),
            MessageTypes.PersonSource, 90, null, 0, DateTimeOffset.UtcNow));
        Assert.Equal([card], store.Cards("Alpha").Select(c => c.Id));
        Assert.Equal(1, Count($"SELECT COUNT(*) FROM board_card_retries WHERE card_id = {card} AND deliverable = 90"));
        Assert.Single(store.Trail(card), t => t.Kind == "retry" && t.Text.StartsWith("Retried in deliverable 90:", StringComparison.Ordinal));
    }

    [Fact]
    public void Migration0079_CascadesWithTheCard()
    {
        var store = new BoardStore(_db.ConnectionString);
        var card = Card("Alpha", "Priya", 40, Lanes.Done);
        store.AddRetry(card, 90, "t");
        store.AddRetry(card, 90, "t2"); // once per (card, deliverable)
        Assert.Equal(1, Count("SELECT COUNT(*) FROM board_card_retries"));
        store.DeleteTeam("Alpha");
        Assert.Equal(0, Count("SELECT COUNT(*) FROM board_card_retries"));
    }

    // ------------------------------------------------------------------ bypass inputs for retryOfCards

    public static TheoryData<string, string> NotARetry => new()
    {
        { "other-team", "a card of another team" },
        { "missing", "a card that does not exist" },
        { "string", "a string, not an array" },
        { "number", "a number, not an array" },
        { "object", "an object, not an array" },
        { "null", "null" },
        { "empty", "an empty array" },
        { "strings", "ids as strings" },
        { "fraction", "a fractional id" },
        { "negative", "a negative id" },
        { "nested", "a nested array" },
    };

    private JsonNode? RetryInput(string kind, long own, long other) => kind switch
    {
        "other-team" => new JsonArray(other),
        "missing" => new JsonArray(999_999L),
        "string" => JsonValue.Create(own.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        "number" => JsonValue.Create(own),
        "object" => new JsonObject { ["id"] = own },
        "null" => null,
        "empty" => new JsonArray(),
        "strings" => new JsonArray(own.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        "fraction" => new JsonArray(own + 0.5),
        "negative" => new JsonArray(-own),
        "nested" => new JsonArray(new JsonArray(own)),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    [Theory]
    [MemberData(nameof(NotARetry))]
    public void ABadRetryOfCards_IsAnOrdinaryInstruction_NoRetryRowOnAnyCard(string kind, string why)
    {
        var store = new BoardStore(_db.ConnectionString);
        var own = Card("Alpha", "Priya", 40, Lanes.Done);
        var other = Card("Beta", "Wren", 60, Lanes.Done);
        new BoardProjector(store).Apply(Instruction("Alpha/Manager", "x is now allowed", RetryInput(kind, own, other), 70));
        Assert.True(store.Cards("Alpha").Any(c => c.Title == "x is now allowed" && c.Deliverable == 70), $"{why}: the Manager's work is a card as usual");
        Assert.Equal(0, Count("SELECT COUNT(*) FROM board_card_retries"));
        Assert.DoesNotContain(store.Trail(own), t => t.Kind == "retry");
        Assert.DoesNotContain(store.Trail(other), t => t.Kind == "retry");
        Assert.Equal([other], store.Cards("Beta").Select(c => c.Id));
    }

    [Fact]
    public void Duplicates_AreOneRowAndOneTrailLine()
    {
        var store = new BoardStore(_db.ConnectionString);
        var own = Card("Alpha", "Priya", 40, Lanes.Done);
        new BoardProjector(store).Apply(Instruction("Alpha/Manager", "x is now allowed", new JsonArray(own, own, own), 70));
        Assert.Equal([own], store.Cards("Alpha").Select(c => c.Id));
        Assert.Equal([70L], store.Retries(own).Select(r => r.Deliverable));
        Assert.Single(store.Trail(own), t => t.Kind == "retry");
    }

    [Fact]
    public void AMixedList_RecordsOnlyTheTeamsOwnExistingCards()
    {
        var store = new BoardStore(_db.ConnectionString);
        var own = Card("Alpha", "Priya", 40, Lanes.Done);
        var own2 = Card("Alpha", "Bo", 41, Lanes.Done);
        var other = Card("Beta", "Wren", 60, Lanes.Done);
        new BoardProjector(store).Apply(Instruction("Alpha/Manager", "x is now allowed",
            new JsonArray(other, 999_999L, own.ToString(System.Globalization.CultureInfo.InvariantCulture), null, own2, own), 70));
        Assert.Equal([own, own2], store.Cards("Alpha").Select(c => c.Id).Order());
        Assert.Equal([70L], store.Retries(own).Select(r => r.Deliverable));
        Assert.Equal([70L], store.Retries(own2).Select(r => r.Deliverable));
        Assert.Empty(store.Retries(other));
        Assert.DoesNotContain(store.Trail(other), t => t.Kind == "retry");
    }

    [Fact]
    public void ARetryToAnotherTeamsManager_NamingOurCard_IsNotRecorded()
    {
        var store = new BoardStore(_db.ConnectionString);
        var alphaCard = Card("Alpha", "Priya", 40, Lanes.Done);
        new BoardProjector(store).Apply(Instruction("Beta/Manager", "x is now allowed", new JsonArray(alphaCard), 70));
        Assert.Empty(store.Retries(alphaCard));
        Assert.Contains(store.Cards("Beta"), c => c.Deliverable == 70);
    }

    [Fact]
    public void TheRetryKeyAbsent_IsAnOrdinaryInstruction()
    {
        var store = new BoardStore(_db.ConnectionString);
        Card("Alpha", "Priya", 40, Lanes.Done);
        new BoardProjector(store).Apply(Instruction("Alpha/Manager", "plain", null, 70, omit: true));
        Assert.Contains(store.Cards("Alpha"), c => c.Deliverable == 70);
        Assert.Equal(0, Count("SELECT COUNT(*) FROM board_card_retries"));
    }

    // ------------------------------------------------------------------ board.card / board.list "retries"

    [Fact]
    public async Task BoardCardAndBoardList_CarryRetries_OldestFirst_AndAnEmptyListOtherwise()
    {
        var store = new BoardStore(_db.ConnectionString);
        var retried = Card("Alpha", "Priya", 40, Lanes.Done);
        var plain = Card("Alpha", "Bo", 41, Lanes.Done);
        store.AddRetry(retried, 95, "2026-12-02T12:05:00Z");
        store.AddRetry(retried, 90, "2026-12-02T12:00:00Z");
        await using var bus = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        var service = new BoardService(store, bus);

        var card = (JsonObject)(await service.DispatchAsync("board.card", new JsonObject { ["id"] = retried }, Ct))!;
        Assert.Equal([90L, 95L], card["retries"]!.AsArray().Select(r => r!["deliverable"]!.GetValue<long>()));
        Assert.Equal("2026-12-02T12:00:00Z", card["retries"]![0]!["at"]!.GetValue<string>());

        var list = (JsonObject)(await service.DispatchAsync("board.list", new JsonObject { ["team"] = "Alpha" }, Ct))!;
        var cards = list["cards"]!.AsArray();
        Assert.Equal([90L, 95L], cards.Single(c => c!["id"]!.GetValue<long>() == retried)!["retries"]!.AsArray().Select(r => r!["deliverable"]!.GetValue<long>()));
        Assert.Empty(cards.Single(c => c!["id"]!.GetValue<long>() == plain)!["retries"]!.AsArray());
    }
}
