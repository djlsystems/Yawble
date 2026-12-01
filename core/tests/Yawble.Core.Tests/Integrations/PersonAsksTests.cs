using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// The part the network, tool and folder asks share: who may answer, one answer at a time per ask, the tell that
/// wakes an agent (in the ask's deliverable, else a new one), the team's Manager, the ask's events, the quiet time
/// after a refusal and the text helpers. A fake tell and a fake clock; the database is a temporary file.
/// </summary>
public sealed class PersonAsksTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Noon = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly TempDb _db = new();
    private readonly FakeClock _clock = new(Noon);
    private readonly List<(string Team, string Member, string Text, long? Causation)> _told = [];
    // What the fake tell refuses: every tell, or only one that joins a deliverable.
    private bool _refuseAll, _refuseInDeliverable;

    public void Dispose() => _db.Dispose();

    private PersonAsks New(string noun = "tool request", string? events = "tool_ask_events") =>
        new(_db.ConnectionString, (team, member, text, causation, _) =>
        {
            if (_refuseAll || (_refuseInDeliverable && causation is not null)) throw new BusRefusal("gone", "the deliverable is closed");
            _told.Add((team, member, text, causation));
            return Task.CompletedTask;
        }, _clock, noun, events);

    private long Insert(string sql, params (string, object)[] args)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return (long)cmd.ExecuteScalar()!;
    }

    private long Team(string name) => Insert("INSERT INTO teams (name, created_at) VALUES ($n, '2026-11-13T00:00:00Z') RETURNING id;", ("$n", name));

    private long Member(long team, string name, string role) =>
        Insert("INSERT INTO members (team_id, name, role, created_at) VALUES ($t, $n, $r, '2026-11-13T00:00:00Z') RETURNING id;", ("$t", team), ("$n", name), ("$r", role));

    private long ToolAsk(long team) =>
        Insert("INSERT INTO tool_asks (at, team_id, tool, member, last_seen) VALUES ('2026-11-13T12:00:00Z', $t, 'nodejs-lts', 'Alpha/Priya', '2026-11-13T12:00:00Z') RETURNING id;", ("$t", team));

    // ------------------------------------------------------------------ who answers

    [Fact]
    public void ThePerson_IsTheWindow_WhenNoCallerIsSet()
    {
        var who = New().Person();
        Assert.Equal(Actor.App, who.Via);
        Assert.Equal(Actor.LocalUser, who.User);
    }

    [Fact]
    public void ThePerson_MayBeAtTheWindow_OrACloudViewer()
    {
        using (Actor.Use(Actor.Window)) Assert.Equal(Actor.App, New().Person().Via);
        using (Actor.Use(Actor.CloudViewer("person@example.com")))
        {
            var who = New().Person();
            Assert.Equal(Actor.Cloud, who.Via);
            Assert.Equal("person@example.com", who.User);
        }
    }

    [Theory]
    [InlineData(Actor.Agent)]
    [InlineData(Actor.Concierge)]
    [InlineData(Actor.Trigger)]
    [InlineData(Actor.Host)]
    [InlineData(Actor.External)]
    public void AnyoneElse_IsRefused_InTheRequestsOwnWords(string via)
    {
        using (Actor.Use(new Actor(via, "someone")))
        {
            Assert.Equal("a folder request is answered by the person, in Needs you",
                Assert.Throws<ArgumentException>(() => New("folder request").Person()).Message);
            Assert.Equal("adding a folder is done by the person",
                Assert.Throws<ArgumentException>(() => PersonAsks.RequirePerson("adding a folder is done by the person")).Message);
        }
    }

    // ------------------------------------------------------------------ one answer at a time

    [Fact]
    public void AnAskBeingAnswered_RefusesASecondAnswer_UntilTheFirstIsDone()
    {
        var asks = New("network request");
        var first = asks.Answering(7);
        Assert.Equal("network request 7 is being answered already", Assert.Throws<ArgumentException>(() => asks.Answering(7)).Message);
        // Another ask is answered meanwhile, and the refused answer released nothing.
        using (asks.Answering(8)) { }
        Assert.Throws<ArgumentException>(() => asks.Answering(7));
        first.Dispose();
        using (asks.Answering(7)) { }
        using (asks.Answering(7)) { }
    }

    [Fact]
    public void AnAnswerThatThrows_ReleasesItsClaim()
    {
        var asks = New();
        Action answer = () =>
        {
            using (asks.Answering(3)) throw new InvalidOperationException("the policy refused");
        };
        Assert.Throws<InvalidOperationException>(answer);
        using (asks.Answering(3)) { }
    }

    [Fact]
    public void NotWaiting_NamesTheRequest()
    {
        Assert.Equal("tool request 12 is not waiting", New().NotWaiting(12).Message);
        Assert.Equal("network request 4 is not waiting", New("network request", null).NotWaiting(4).Message);
    }

    // ------------------------------------------------------------------ waking the agent

    [Fact]
    public async Task ATell_JoinsTheAsksDeliverable()
    {
        Assert.True(await New().TellAsync("Alpha", "Priya", "it is allowed", 41, Ct));
        Assert.Equal([("Alpha", "Priya", "it is allowed", (long?)41)], _told);
    }

    [Fact]
    public async Task ATell_RefusedInTheDeliverable_IsToldInANewOne()
    {
        _refuseInDeliverable = true;
        Assert.True(await New().TellAsync("Alpha", "Priya", "it is allowed", 41, Ct));
        Assert.Equal([("Alpha", "Priya", "it is allowed", (long?)null)], _told);
    }

    [Fact]
    public async Task ATell_RefusedEverywhere_IsFalse_AndThrowsNothing()
    {
        _refuseAll = true;
        Assert.False(await New().TellAsync("Alpha", "Priya", "it is allowed", 41, Ct));
        Assert.False(await New().TellAsync("Alpha", "Priya", "it is allowed", null, Ct));
        Assert.Empty(_told);
    }

    [Fact]
    public async Task ATell_ThatFailsAnotherWay_Throws()
    {
        var asks = new PersonAsks(_db.ConnectionString, (_, _, _, _, _) => throw new InvalidOperationException("the bus is down"), _clock, "tool request");
        await Assert.ThrowsAsync<InvalidOperationException>(() => asks.TellAsync("Alpha", "Priya", "it is allowed", 41, Ct));
    }

    [Fact]
    public void TheManager_IsTheTeamsOwn_OrNull()
    {
        var alpha = Team("Alpha");
        var beta = Team("Beta");
        Member(alpha, "Priya", "member");
        Member(alpha, "Morgan", "manager");
        Member(beta, "Wren", "member");
        Assert.Equal("Morgan", New().ManagerOf(alpha));
        Assert.Null(New().ManagerOf(beta));
        Assert.Null(New().ManagerOf(999));
    }

    // ------------------------------------------------------------------ the ask's events

    [Fact]
    public void Events_AreKeptInOrder_AtTheClocksTime_WithALongDetailCut()
    {
        var asks = New();
        var ask = ToolAsk(Team("Alpha"));
        var other = ToolAsk(Team("Beta"));
        using (var c = asks.Open())
        using (var tx = c.BeginTransaction())
        {
            asks.Event(c, tx, ask, "asked", null, Actor.Agent, "Alpha/Priya: build the site");
            _clock.Advance(TimeSpan.FromMinutes(5));
            asks.Event(c, tx, ask, "not now", "dana", Actor.App, null);
            asks.Event(c, tx, other, "failed", null, null, new string('x', 1200));
            tx.Commit();
        }
        (string, string, string?, string?, string?)[] expected =
        [
            ("asked", "2026-11-13T12:00:00.0000000+00:00", null, Actor.Agent, "Alpha/Priya: build the site"),
            ("not now", "2026-11-13T12:05:00.0000000+00:00", "dana", Actor.App, null),
        ];
        Assert.Equal(expected, asks.Events(ask));
        var cut = Assert.Single(asks.Events(other)).Detail!;
        Assert.Equal(1000, cut.Length);
        Assert.EndsWith("x…", cut);
    }

    [Fact]
    public void AnEvent_NotCommitted_IsNotKept()
    {
        var asks = New();
        var ask = ToolAsk(Team("Alpha"));
        using (var c = asks.Open())
        using (var tx = c.BeginTransaction())
            asks.Event(c, tx, ask, "asked", null, Actor.Agent, "Alpha/Priya: build the site");
        Assert.Empty(asks.Events(ask));
    }

    [Fact]
    public void AnAskWithoutAnEventsTable_KeepsNoEvents()
    {
        var asks = New("network request", null);
        Assert.Throws<InvalidOperationException>(() => asks.Events(1));
        using var c = asks.Open();
        using var tx = c.BeginTransaction();
        Assert.Throws<InvalidOperationException>(() => asks.Event(c, tx, 1, "asked", null, null, null));
    }

    [Fact]
    public void Scalar_ReadsOneValue_WithItsArguments()
    {
        var alpha = Team("Alpha");
        Member(alpha, "Priya", "member");
        Assert.Equal(1L, New().Scalar("SELECT count(*) FROM members WHERE team_id = $t;", ("$t", alpha)));
        Assert.Null(New().Scalar("SELECT name FROM members WHERE team_id = $t;", ("$t", alpha + 1)));
    }

    // ------------------------------------------------------------------ text and arguments

    [Fact]
    public void ARefusal_KeepsQuiet_UntilItsTimeIsOver()
    {
        var day = TimeSpan.FromHours(24);
        var refused = PersonAsks.Stamp(Noon);
        Assert.Equal(Noon + day, PersonAsks.QuietUntil(refused, Noon, day));
        Assert.Equal(Noon + day, PersonAsks.QuietUntil(refused, Noon + day - TimeSpan.FromSeconds(1), day));
        Assert.Null(PersonAsks.QuietUntil(refused, Noon + day, day));
        Assert.Null(PersonAsks.QuietUntil(refused, Noon + day + day, day));
    }

    [Fact]
    public void NoRefusal_OrATimeThatDoesNotParse_KeepsNothingQuiet()
    {
        var day = TimeSpan.FromHours(24);
        Assert.Null(PersonAsks.QuietUntil(null, Noon, day));
        Assert.Null(PersonAsks.QuietUntil(DBNull.Value, Noon, day));
        Assert.Null(PersonAsks.QuietUntil(5L, Noon, day));
        Assert.Null(PersonAsks.QuietUntil("yesterday", Noon, day));
    }

    [Fact]
    public void AStamp_IsUtc_AndReadsBackAsTheSameTime()
    {
        var local = new DateTimeOffset(2026, 11, 13, 14, 30, 0, TimeSpan.FromHours(2));
        Assert.Equal("2026-11-13T12:30:00.0000000+00:00", PersonAsks.Stamp(local));
        Assert.Equal(local + TimeSpan.FromHours(1), PersonAsks.QuietUntil(PersonAsks.Stamp(local), local, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Clip_CutsOnlyALongerText_ToExactlyTheLimit()
    {
        Assert.Equal("abcde", PersonAsks.Clip("abcde", 5));
        Assert.Equal("abcd…", PersonAsks.Clip("abcdef", 5));
        Assert.Equal("", PersonAsks.Clip("", 5));
    }

    [Fact]
    public void ANote_IsTrimmed_CutTo500_AndNullWhenBlank()
    {
        Assert.Null(PersonAsks.CleanNote(null));
        Assert.Null(PersonAsks.CleanNote("  \t "));
        Assert.Equal("not this week", PersonAsks.CleanNote("  not this week \n"));
        Assert.Equal(500, PersonAsks.CleanNote(new string('n', 600))!.Length);
    }

    [Fact]
    public void ANumberArgument_IsReadFromANumberOrText()
    {
        // As a call's arguments arrive: read from JSON text.
        var p = JsonNode.Parse("""{ "id": 7, "text": "12", "word": "seven", "flag": true, "none": null }""")!.AsObject();
        Assert.Equal(7, PersonAsks.OptLong(p, "id"));
        Assert.Equal(12, PersonAsks.OptLong(p, "text"));
        Assert.Null(PersonAsks.OptLong(p, "word"));
        Assert.Null(PersonAsks.OptLong(p, "flag"));
        Assert.Null(PersonAsks.OptLong(p, "none"));
        Assert.Null(PersonAsks.OptLong(p, "absent"));
        Assert.Null(PersonAsks.OptLong(null, "id"));
    }

    [Fact]
    public void ATextArgument_IsTrimmed_AndNullWhenBlankOrNotText()
    {
        var p = new JsonObject { ["note"] = "  later  ", ["blank"] = "   ", ["id"] = 7 };
        Assert.Equal("later", PersonAsks.OptStr(p, "note"));
        Assert.Null(PersonAsks.OptStr(p, "blank"));
        Assert.Null(PersonAsks.OptStr(p, "id"));
        Assert.Null(PersonAsks.OptStr(p, "absent"));
        Assert.Null(PersonAsks.OptStr(null, "note"));
    }
}
